using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public async Task OlderAndNewerRecoveryWritesOverlap()
    {
        RequireProcessFixture();
        PreviousRecoveryWorker();
        var sample = new RecoveryCase("pending", false);
        var (ready, before) = await CheckProcessExitAsync<RecoveryReady, VersionedWithdrawalStart>(
            sample.ReadyFile, ["recovery-exit", sample.Name],
            (item, db, factory, ct) => ReadVersionedWithdrawalAsync(item, sample, db, factory,
                candidate: true, resumed: false, ct));

        var current = $"current-{Guid.NewGuid():N}";
        var address = new NpgsqlConnectionStringBuilder(RequireProcessFixture())
        {
            Database = ready.Database, Pooling = false, ApplicationName = current
        };
        await using var host = new ServiceCollection()
            .AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(address.ConnectionString))
            .BuildServiceProvider();
        var factory = host.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        var queue = new MemberInvalidationQueue(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;

        // Use the current worker's own successful claim. Never copy a claim
        // from the other worker or simulate expiry by editing a timestamp.
        var prior = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
        Assert.Equal((before.Start.History.Organization, before.Start.History.Activation),
            (prior.OrganizationId, prior.ActivationId));
        Assert.NotNull(prior.ClaimId);
        Assert.True(await queue.SaveAsync(prior, TimeSpan.Zero, ct));

        await using var gate = await factory.CreateDbContextAsync(ct);
        await using var transaction = await gate.Database.BeginTransactionAsync(ct);
        await gate.Database.ExecuteSqlRawAsync(
            """LOCK TABLE "MemberInvalidationObservations" IN SHARE MODE""", ct);
        var gatePid = ((NpgsqlConnection)gate.Database.GetDbConnection()).ProcessID;

        await WithTestChildAsync(["recovery-resume", sample.Name], async (child, exit) =>
        {
            Assert.NotEqual(ready.Pid, child.Id);
            await using var observer = await factory.CreateDbContextAsync(ct);
            // Pause the previous build after it locks the schedule and progress,
            // but before it records "confirmation". Then contend for that same
            // checkpoint with a late decision from the current build.
            var writer = await WaitForRecoveryTransactionAsync(observer, gatePid, current,
                prior, exit, null, ct);
            var late = queue.SaveAsync(prior, TimeSpan.Zero, ct, MemberInvalidationDecision.Timeout);
            try
            {
                Assert.Equal(writer, await WaitForRecoveryTransactionAsync(observer, gatePid, current,
                    prior, exit, late, ct));
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
                Assert.False(await late);
            }
            await exit.WaitAsync(ct);
            Assert.Equal(0, child.ExitCode);
            // All three row versions must still belong to the transaction
            // we saw waiting, even if a late update would restore equal values.
            Assert.True(await observer.Database.SqlQuery<bool>($"""
                SELECT (clock_timestamp() < {prior.DueAt} AND p.xmin::text = {writer}
                    AND o.xmin::text = {writer} AND s.xmin::text = {writer}) AS "Value"
                FROM "MemberInvalidationProgress" p
                JOIN "MemberInvalidationObservations" o USING ("OrganizationId", "ActivationId")
                JOIN "MemberInvalidationSchedules" s USING ("OrganizationId")
                WHERE p."OrganizationId" = {prior.OrganizationId} AND p."ActivationId" = {prior.ActivationId}
                """).SingleAsync(ct));
            return child.ExitCode;
        }, previousVersion: true);

        var after = await ReadExitSnapshotAsync(ready,
            (item, db, databases, token) => ReadVersionedWithdrawalAsync(item, sample, db, databases,
                candidate: true, resumed: true, token, before.AuditCount));
        Assert.Equal(before with { PendingSnapshotHash = null }, after);
        Signal("recovery-overlap.pending", "late-write-rejected");
    }

    private static async Task<string> WaitForRecoveryTransactionAsync(KoratDbContext observer, int gatePid,
        string current, MemberInvalidationProgress prior, Task exit, Task? late, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        while (true)
        {
            Assert.False(exit.IsCompleted);
            if (late is not null) Assert.False(late.IsCompleted);
            var writer = await observer.Database.SqlQuery<string>($"""
                SELECT a.backend_xid::text AS "Value"
                FROM pg_catalog.pg_locks w
                JOIN pg_catalog.pg_stat_activity a ON a.pid = w.pid
                WHERE a.datname = current_database() AND a.application_name <> {current}
                  AND a.backend_xid IS NOT NULL
                  AND w.locktype = 'relation' AND w.mode = 'RowExclusiveLock' AND NOT w.granted
                  AND w.relation = 'public."MemberInvalidationObservations"'::regclass
                  AND {gatePid} = ANY(pg_catalog.pg_blocking_pids(w.pid))
                  AND EXISTS (SELECT 1 FROM "MemberInvalidationProgress"
                      WHERE "OrganizationId" = {prior.OrganizationId} AND "ActivationId" = {prior.ActivationId}
                        AND "ClaimId" <> {prior.ClaimId} AND "DueAt" > clock_timestamp())
                  AND (NOT {late is not null} OR EXISTS (
                      SELECT 1 FROM pg_catalog.pg_stat_activity contender
                      WHERE contender.datname = current_database() AND contender.application_name = {current}
                        AND w.pid = ANY(pg_catalog.pg_blocking_pids(contender.pid))))
                """).SingleOrDefaultAsync(token);
            if (writer is not null) return writer;
            await Task.Delay(10, token);
        }
    }
}
