using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record RecoveryCase(string State, bool Held, bool ByOwner = false)
    {
        public string Name => ByOwner ? $"owner-{State}" : Held ? $"held-{State}" : State;
        public string ReadyFile => $"recovery-exit.{Name}.ready";
    }

    // Keep the old worker's protocol limited to the original four cases.
    private static readonly RecoveryCase[] ProcessRecoveryCases =
        [new("pending", false), new("skipped", false), new("pending", true), new("skipped", true)];

    private static readonly RecoveryCase[] RecoveryCases =
        [.. ProcessRecoveryCases, new("pending", false, ByOwner: true), new("skipped", false, ByOwner: true)];

    private sealed record RecoveryLease(Guid Claim, DateTimeOffset Due);
    private sealed record RecoveryReady(int Pid, string Database, Guid Attempt, RecoveryLease? Lease) : IExitCheckpoint;

    private static async Task CheckRecoveryExitAsync()
    {
        foreach (var sample in ProcessRecoveryCases)
        {
            var (ready, before) = await CheckProcessExitAsync<RecoveryReady, WithdrawalStart>(
                sample.ReadyFile, ["recovery-exit", sample.Name],
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, sample, db, resumed: false, ct));

            await ResumeRecoveryAsync(ready, sample);
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, sample, db, resumed: true, ct));
            Assert.Equal(before, after);
            SignalRecoveryResult(sample);
        }
    }

    private static async Task ResumeRecoveryAsync(RecoveryReady ready, RecoveryCase sample,
        bool previousVersion = false, bool restored = false)
    {
        // No recovery host exists until the original process has exited.
        string[] arguments = restored && sample.Held
            ? ["recovery-resume", sample.Name, "restored"]
            : ["recovery-resume", sample.Name];
        await WithTestChildAsync(arguments, async (child, exit) =>
        {
            Assert.NotEqual(ready.Pid, child.Id);
            await exit.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, child.ExitCode);
            return child.ExitCode;
        }, previousVersion);
    }

    private static void SignalRecoveryResult(RecoveryCase sample)
    {
        var result = sample.State == "pending" ? "confirmation-required" : "completed-once";
        Signal($"recovery-exit.{sample.Name}", sample.Held ? "expired-" + result : result);
    }

    [Fact]
    public Task OlderStartNewerRecovery() => CheckVersionRecoveryAsync(upgrade: true);

    [Fact]
    public Task NewerStartOlderRecovery() => CheckVersionRecoveryAsync(upgrade: false);

    private static string PreviousRecoveryWorker()
    {
        const string previousRevision = "+45ceec5e29b020c868af1285edc4b509d73baad7";
        var current = typeof(OrganizationPublicationWebTests).Assembly.Location;
        var previousRoot = Path.Combine(Path.GetDirectoryName(current)!, "previous-worker");
        var previous = Path.Combine(previousRoot, "Korat.Auth.Tests.dll");

        static string ProductVersion(string path)
        {
            Assert.True(File.Exists(path), "Missing recovery worker artifact.");
            var version = FileVersionInfo.GetVersionInfo(path).ProductVersion;
            Assert.NotNull(version);
            return version;
        }

        var previousVersion = ProductVersion(previous);
        var currentVersion = ProductVersion(current);
        Assert.True(previousVersion.EndsWith(previousRevision, StringComparison.Ordinal));
        Assert.Matches(@"\+[0-9a-f]{40}\z", currentVersion);
        Assert.False(currentVersion.EndsWith(previousRevision, StringComparison.Ordinal));
        foreach (var dependency in new[] { typeof(KoratDbContext).Assembly, typeof(AuditVerifier).Assembly })
        {
            Assert.Equal(previousVersion, ProductVersion(Path.Combine(previousRoot, Path.GetFileName(dependency.Location))));
            Assert.Equal(currentVersion, ProductVersion(dependency.Location));
        }
        return previous;
    }

    private const string EarlierRecoveryMigration = "20261227134743_AddEncryptedConnections";
    private const string CapacityRecoveryMigration = "20261229184422_AddMemberActionStartCapacity";

    private static string[] RecoveryMigrations(KoratDbContext db, bool candidate)
    {
        var migrations = db.Database.GetMigrations().ToArray();
        var earlierIndex = Array.IndexOf(migrations, EarlierRecoveryMigration);
        Assert.True(earlierIndex >= 0);
        return candidate ? migrations : migrations[..(earlierIndex + 1)];
    }

    private sealed record VersionedWithdrawalStart(WithdrawalStart Start, int AuditCount, string AuditPrefixHash,
        string? PendingSnapshotHash)
    {
        public override string ToString() => nameof(VersionedWithdrawalStart);
    }

    private static async Task<VersionedWithdrawalStart> ReadVersionedWithdrawalAsync(RecoveryReady ready,
        RecoveryCase sample, KoratDbContext db, IDbContextFactory<KoratDbContext> factory,
        bool candidate, bool resumed, CancellationToken ct, int? originalAuditCount = null)
    {
        var start = await ReadWithdrawalStartAsync(ready, sample, db, resumed, ct);
        var migrations = RecoveryMigrations(db, candidate);
        Assert.Equal(migrations, (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray());
        var capacityExpected = migrations.Contains(CapacityRecoveryMigration);
        Assert.Equal(capacityExpected, await db.Database.SqlQueryRaw<bool>(
            """SELECT to_regclass('"MemberActionStartCapacity"') IS NOT NULL AS "Value" """).SingleAsync(ct));
        if (capacityExpected)
        {
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT ("OrganizationId" = {start.History.Organization} AND "RecordedStarts" = 1
                    AND "MaximumStarts" IS NULL) AS "Value" FROM "MemberActionStartCapacity"
                """).SingleAsync(ct));
        }
        var audit = await db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq).ToArrayAsync(ct);
        Assert.NotEmpty(audit);
        var auditCount = originalAuditCount ?? audit.Length;
        Assert.Equal(auditCount + (resumed && sample.State == "skipped" ? 1 : 0), audit.Length);
        var verified = await new AuditVerifier(factory).VerifyAsync(ct: ct);
        Assert.True(verified.Ok);
        Assert.Equal((long)audit.Length, verified.CheckedCount);
        // Preserve the entire original prefix without exposing event contents in assertions.
        var prefix = JsonSerializer.SerializeToUtf8Bytes(audit.Take(auditCount).ToArray());
        // The pre-resume snapshot includes queue cursors, lease and schedule,
        // even for unclaimed work. Recovery itself may legitimately advance them.
        var pending = resumed ? null : JsonSerializer.SerializeToUtf8Bytes(await ReadPendingCompletionAsync(db, ct));
        return new(start, auditCount, Convert.ToHexString(SHA256.HashData(prefix)),
            pending is null ? null : Convert.ToHexString(SHA256.HashData(pending)));
    }

    private static async Task MigrateRecoveryDatabaseAsync(RecoveryReady ready, bool upgrade)
    {
        Assert.Matches("^korat_orleans_[0-9a-f]{32}$", ready.Database);
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture()) { Database = ready.Database, Pooling = false };
        await using var db = new KoratDbContext(new DbContextOptionsBuilder<KoratDbContext>()
            .UseNpgsql(address.ConnectionString).Options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var prior = RecoveryMigrations(db, candidate: !upgrade);
        var target = RecoveryMigrations(db, candidate: true);
        Assert.Equal(prior, (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray());
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        Assert.Equal(target.Skip(prior.Length).ToArray(), pending);
        if (upgrade && pending.Length != 0) await db.Database.MigrateAsync(ct);
        // A program rollback must preserve the candidate's schema.
        Assert.Equal(target, (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
    }

    private static async Task CheckVersionRecoveryAsync(bool upgrade)
    {
        RequireProcessFixture();
        PreviousRecoveryWorker();
        foreach (var sample in ProcessRecoveryCases)
        {
            var (ready, before) = await CheckProcessExitAsync<RecoveryReady, VersionedWithdrawalStart>(
                sample.ReadyFile, ["recovery-exit", sample.Name],
                (item, db, factory, ct) => ReadVersionedWithdrawalAsync(item, sample, db, factory, candidate: !upgrade,
                    resumed: false, ct), previousVersion: upgrade);

            await MigrateRecoveryDatabaseAsync(ready, upgrade);
            var migrated = await ReadExitSnapshotAsync(ready,
                (item, db, factory, ct) => ReadVersionedWithdrawalAsync(item, sample, db, factory, candidate: true,
                    resumed: false, ct, before.AuditCount));
            Assert.Equal(before, migrated);

            await ResumeRecoveryAsync(ready, sample, previousVersion: !upgrade);
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, factory, ct) => ReadVersionedWithdrawalAsync(item, sample, db, factory, candidate: true,
                    resumed: true, ct, before.AuditCount));
            Assert.Equal(before with { PendingSnapshotHash = null }, after);
            SignalRecoveryResult(sample);
        }
    }

    private sealed record WithdrawalStart(StartHistory History, DateTimeOffset Revoked)
    {
        public override string ToString() => nameof(WithdrawalStart);
    }

    private static async Task<WithdrawalStart> ReadWithdrawalStartAsync(RecoveryReady ready, RecoveryCase sample,
        KoratDbContext db, bool resumed, CancellationToken ct)
    {
        Assert.Equal(sample.Held, ready.Lease is not null);
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(ready.Attempt, start.AttemptId);
        Assert.NotEqual(Guid.Empty, start.ReservationId);
        Assert.Equal(sample.State, start.State);
        Assert.Equal(sample.State == "skipped", start.FinishedAt.HasValue);
        Assert.False(await db.Set<MemberActionOutput>().AnyAsync(ct));
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
        Assert.Equal((start.ActivationId, start.GrantId), (activation.Id, activation.GrantId));
        Assert.NotNull(activation.RevokedAt);
        var observation = await db.Set<MemberInvalidationObservation>().AsNoTracking().SingleOrDefaultAsync(ct);

        if (resumed && sample.State == "skipped")
        {
            await AssertInvalidationCompletionAsync(db, activation.Id, ct);
            Assert.Null(observation);
        }
        else
        {
            await ReadPendingCompletionAsync(db, ct);
            var task = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((start.OrganizationId, activation.Id), (task.OrganizationId, task.ActivationId));
            if (!resumed && ready.Lease is { } lease)
            {
                Assert.NotEqual(Guid.Empty, lease.Claim);
                Assert.Equal(lease.Claim, task.ClaimId);
                Assert.Equal(lease.Due, task.DueAt);
            }
            else Assert.Null(task.ClaimId);
            if (resumed || sample.Held)
            {
                var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
                Assert.Equal((task.OrganizationId, task.DueAt), (schedule.OrganizationId, schedule.DueAt));
            }
            if (resumed)
            {
                Assert.NotNull(observation);
                Assert.Equal((task.OrganizationId, task.ActivationId, "confirmation", false),
                    (observation.OrganizationId, observation.ActivationId, observation.Reason, observation.HistoryIncomplete));
                Assert.InRange(task.DueAt - observation.CheckedAt, TimeSpan.FromHours(1), TimeSpan.FromMinutes(61));
            }
            else Assert.Null(observation);
        }

        return new(ReadStartHistory(start), activation.RevokedAt.Value);
    }
}
