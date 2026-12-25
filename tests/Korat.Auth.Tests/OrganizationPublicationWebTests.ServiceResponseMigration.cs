using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string MemberResponseWritesMigration = "20261215231604_AddMemberResponseWrites";

    // Only on pre-response schemas. Use an approved, freshly resolved target and
    // reproduce the previous opening row, without relying on the new writer.
    private static async Task<string> InsertPreResponseHandleAsync(ApprovedOpening opening)
    {
        await using var db = await opening.Databases.CreateDbContextAsync();
        Assert.DoesNotContain(MemberResponseWritesMigration, await db.Database.GetAppliedMigrationsAsync());
        var pin = opening.Pin;
        var target = Assert.IsType<MemberServiceTarget>(await opening.Policy.ResolveAsync(pin, opening.Consumer,
            new(pin.SpaceId), new(pin.ServerId), default));
        Assert.Equal(opening.Consumer, target.Grant.ConsumerId);
        var active = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a =>
            a.Id == pin.ActivationId && a.GrantId == pin.GrantId && a.RevokedAt == null);
        var handle = MintIntentHandle();
        db.Add(new MemberHandleIntent
        {
            Handle = handle, ActivationId = active.Id, GrantId = active.GrantId, ConsumerId = opening.Consumer.Value,
            Stamp = pin.Stamp, ActivationVersion = active.Version, CreatedAt = opening.Clock.GetUtcNow()
        });
        await db.SaveChangesAsync();
        return handle;
    }

    [Fact]
    public Task ServiceResponseMigrationCanRecoverAnOldOpeningBeforeTheSchemaUpdate() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);
            var handle = await InsertPreResponseHandleAsync(opening);
            await opening.Withdraw();

            // A recovery-only node can start before the migration job. It can
            // still retire the old handle, but it cannot infer a zero history.
            async Task CheckAsync()
            {
                var page = await SealOpeningEvidenceAsync(opening);
                var item = Assert.Single(page.Items);
                Assert.True(item.Handle == handle);
                Assert.Equal(MemberOpeningRecovery.ResponseHistory.Unknown, item.ResponseWrites);
                Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Unknown, item.Receiver);
                Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Unknown, item.Registration);
                Assert.Null(item.Backend);
                await AssertRestartStillPendingAsync(opening);
            }
            await CheckAsync();
            await migrator.MigrateAsync(MemberResponseWritesMigration);
            await CheckAsync();
            await migrator.MigrateAsync(MemberReceiverStopsMigration);
            await CheckAsync();
            await migrator.MigrateAsync(ConsumerIndexMigration);
            await CheckAsync();
        }, initialMigration: TransferMigration);

    [Fact]
    public Task ServiceResponseMigrationPreservesUnknownOpeningsAcrossRollback() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);
            var handle = await InsertPreResponseHandleAsync(opening);
            var original = db.Set<MemberHandleIntent>().AsNoTracking()
                .Select(h => new { h.Handle, h.ActivationId, h.ActivationVersion, h.ConsumerId, h.GrantId, h.Stamp, h.CreatedAt });
            var before = await original.SingleAsync();
            Assert.Equal(handle, before.Handle);

            async Task UpgradeAsync()
            {
                await migrator.MigrateAsync(MemberResponseWritesMigration);
                Assert.Equal(before, await original.SingleAsync());
                Assert.Empty(await db.Set<MemberResponseCoverage>().ToListAsync());
                Assert.Empty(await db.Set<MemberResponseWrite>().ToListAsync());
                await AssertResponseConstraintAsync("MemberResponseCoverageMonotone", () =>
                    db.Database.ExecuteSqlAsync($"""
                        INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({handle}, 0)
                        """));
                Assert.False(await opening.HandleAsync(handle));
                Assert.Empty(await db.Set<MemberResponseCoverage>().ToListAsync());
            }

            await UpgradeAsync();
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);
            Assert.DoesNotContain(MemberResponseWritesMigration, await db.Database.GetAppliedMigrationsAsync());
            await UpgradeAsync();

            await opening.Withdraw();
            var org = await db.Set<MemberInvalidationProgress>().Where(p => p.ActivationId == before.ActivationId)
                .Select(p => p.OrganizationId).SingleAsync();
            var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
                .ReadAsync(org, before.ActivationId, before.GrantId));
            var item = Assert.Single(page.Items);
            Assert.Equal(handle, item.Handle);
            Assert.Null(item.Backend);
            Assert.Equal(MemberOpeningRecovery.ResponseHistory.Unknown, item.ResponseWrites);
        }, initialMigration: TransferMigration);

    [Fact]
    public Task ServiceResponseMigrationGuardsZeroPendingAndConfirmedHistories() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            var h = await db.Set<MemberHandleIntent>().SingleAsync();
            var attempt = Guid.NewGuid();
            var count = db.Set<MemberResponseCoverage>().Select(c => c.AttemptCount);
            var writes = db.Set<MemberResponseWrite>().AsNoTracking();

            async Task AssertPreservedAsync(long expected, DateTimeOffset? confirmed)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(MemberHttpExecutionsMigration));
                Assert.Contains("Preserve response write history and coverage before rollback", error.MessageText);
                Assert.Contains(MemberResponseWritesMigration, await db.Database.GetAppliedMigrationsAsync());
                Assert.Equal(expected, await count.SingleAsync());
                Assert.Equal(expected, await writes.LongCountAsync());
                if (expected == 0) return;
                var retained = await writes.SingleAsync();
                Assert.Equal((handle, attempt, h.CreatedAt, confirmed),
                    (retained.Handle, retained.AttemptId, retained.ReservedAt, retained.ConfirmedAt));
            }

            await AssertPreservedAsync(0, null);
            Assert.Equal(1, await InsertResponseAttemptAsync(db, h, attempt));
            await AssertPreservedAsync(1, null);
            var returned = h.CreatedAt.AddSeconds(1);
            Assert.Equal(1, await writes.ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, returned)));
            await AssertPreservedAsync(1, returned);
        }, initialMigration: TransferMigration);

    [Fact]
    public Task ServiceResponseMigrationEnforcesOriginalWriteAndCount() =>
        WithApprovedOpeningAsync(async opening =>
        {
            const string coverageGuard = "MemberResponseCoverageMonotone";
            const string writeGuard = "MemberResponseWriteMonotone";
            await using var db = await opening.Databases.CreateDbContextAsync();
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            var h = await db.Set<MemberHandleIntent>().SingleAsync();
            var coverage = db.Set<MemberResponseCoverage>().AsNoTracking();
            var writes = db.Set<MemberResponseWrite>().AsNoTracking();
            var attempt = Guid.NewGuid();
            var early = h.CreatedAt.AddSeconds(-1);
            var first = h.CreatedAt.AddSeconds(1);
            var missing = MintIntentHandle();
            await AssertResponseConstraintAsync(coverageGuard, () => db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({missing}, 1)
                """));
            Task<int> InsertMissingAsync() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({missing}, 0)
                """);
            await AssertResponseConstraintAsync("MemberResponseCoverageIsolation", InsertMissingAsync);
            await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
            {
                Assert.Equal(1, await InsertMissingAsync());
                var orphan = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
                Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);
            }
            await AssertResponseConstraintAsync(coverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.AttemptCount, 1L)));
            await AssertResponseConstraintAsync(writeGuard, () =>
                InsertResponseAttemptAsync(db, h, attempt, version: Guid.NewGuid()));
            await AssertResponseConstraintAsync(writeGuard, () =>
                InsertResponseAttemptAsync(db, h, attempt, reserved: early));
            await AssertResponseConstraintAsync(writeGuard, () =>
                InsertResponseAttemptAsync(db, h, attempt, confirmed: first));
            Assert.Equal(0L, (await coverage.SingleAsync()).AttemptCount);
            Assert.Empty(await writes.ToListAsync());

            Assert.Equal(1, await InsertResponseAttemptAsync(db, h, attempt));
            Assert.Equal(0, await InsertResponseAttemptAsync(db, h, attempt));
            Assert.Equal(1L, (await coverage.SingleAsync()).AttemptCount);
            await AssertResponseConstraintAsync(coverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.AttemptCount, 0L)));
            await AssertResponseConstraintAsync(coverageGuard, () => coverage.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(coverageGuard, () => db.Database.ExecuteSqlRawAsync(
                """TRUNCATE TABLE "MemberResponseCoverages", "MemberResponseWrites" """));
            await AssertResponseConstraintAsync(writeGuard, () => writes.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(writeGuard, () => db.Database.ExecuteSqlRawAsync(
                """TRUNCATE TABLE "MemberResponseWrites" """));
            await AssertResponseConstraintAsync("MemberResponseWriteIdentity", () =>
                writes.ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, early)));
            await AssertResponseConstraintAsync(writeGuard, () => writes.ExecuteUpdateAsync(s =>
                s.SetProperty(w => w.ConfirmedAt, first).SetProperty(w => w.ReservedAt, first)));
            Assert.Null((await writes.SingleAsync()).ConfirmedAt);

            await opening.Withdraw();
            Assert.Equal(1, await writes.ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, first)));
            await AssertResponseConstraintAsync(writeGuard, () =>
                writes.ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, first.AddSeconds(1))));
            await AssertResponseConstraintAsync(writeGuard, () =>
                writes.ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, (DateTimeOffset?)null)));
            var final = await writes.SingleAsync();
            Assert.Equal((attempt, h.CreatedAt, (DateTimeOffset?)first), (final.AttemptId, final.ReservedAt, final.ConfirmedAt));
            Assert.Equal(1L, (await coverage.SingleAsync()).AttemptCount);
        });

    private static Task<int> InsertResponseAttemptAsync(KoratDbContext db, MemberHandleIntent h, Guid attempt,
        Guid? version = null, DateTimeOffset? reserved = null, DateTimeOffset? confirmed = null) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberResponseWrites"
                ("Handle", "AttemptId", "ActivationId", "ActivationVersion", "GrantId", "ConsumerId", "Stamp", "ReservedAt", "ConfirmedAt")
            VALUES ({h.Handle}, {attempt}, {h.ActivationId}, {version ?? h.ActivationVersion}, {h.GrantId},
                {h.ConsumerId}, {h.Stamp}, {reserved ?? h.CreatedAt}, {confirmed})
            ON CONFLICT DO NOTHING
            """);

    private static async Task AssertResponseConstraintAsync(string name, Func<Task> operation)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(operation);
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(name, error.ConstraintName);
    }
}
