using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string MemberReceiverStopsMigration = "20261216001154_AddMemberReceiverStops";
    private const string ReceiverGuard = "MemberReceiverStopMonotone";
    private const string ReceiverState = "MemberReceiverStopState";

    private static Task<int> InsertReceiverPlanAsync(KoratDbContext db, string handle, Guid receiver,
        DateTimeOffset? started = null, DateTimeOffset? blocked = null, DateTimeOffset? drained = null) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberReceiverStops" ("Handle", "ReceiverId", "StartedAt", "BlockedAt", "DrainedAt")
            VALUES ({handle}, {receiver}, {started}, {blocked}, {drained})
            """);

    private static async Task InsertPlanWithoutOpeningAsync(KoratDbContext db, string handle, Guid receiver,
        DateTimeOffset? started = null, DateTimeOffset? blocked = null, DateTimeOffset? drained = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await InsertReceiverPlanAsync(db, handle, receiver, started, blocked, drained);
        await transaction.CommitAsync();
    }

    private static async Task InsertReceiverOpeningAsync(KoratDbContext db, ApprovedOpening opening, string handle)
    {
        var active = await db.Set<MemberActivation>().SingleAsync(a => a.Id == opening.Pin.ActivationId);
        db.Add(new MemberHandleIntent
        {
            Handle = handle, ActivationId = active.Id, ActivationVersion = active.Version,
            ConsumerId = opening.Consumer.Value, GrantId = active.GrantId, Stamp = opening.Pin.Stamp,
            CreatedAt = opening.Clock.GetUtcNow()
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public Task ReceiverMigrationMissingTableOnACurrentDatabaseIsNotLegacyHistory() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            var handle = MintIntentHandle();
            await ReserveReceiverAsync(opening, handle, ct);
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            Assert.Contains(MemberReceiverStopsMigration, await db.Database.GetAppliedMigrationsAsync(ct));
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MemberReceiverStops" RENAME TO "MissingReceiverFixture" """, ct);
            try
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => ReceiverSnapshotAsync(opening, ct));
                Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
                var seal = await Assert.ThrowsAsync<PostgresException>(() => SealOpeningEvidenceAsync(opening, ct: ct));
                Assert.Equal(PostgresErrorCodes.UndefinedTable, seal.SqlState);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync(
                    """ALTER TABLE "MissingReceiverFixture" RENAME TO "MemberReceiverStops" """, ct);
            }
            Assert.Equal(Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory.Planned,
                (await ReceiverSnapshotAsync(opening, ct))[handle]);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ReceiverMigrationPreservesUnknownOpeningsAcrossRollback() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberResponseWritesMigration);
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            var prior = db.Set<MemberHandleIntent>().AsNoTracking().Select(h => new
            {
                h.Handle, h.CreatedAt, h.ConsumerId, h.ActivationId, h.ActivationVersion, h.GrantId, h.Stamp
            });
            var before = await prior.SingleAsync();

            async Task UpgradeAsync()
            {
                await migrator.MigrateAsync(MemberReceiverStopsMigration);
                Assert.Equal(before, await prior.SingleAsync());
                Assert.Equal(0L, await db.Set<MemberResponseCoverage>().Select(c => c.AttemptCount).SingleAsync());
                await AssertResponseConstraintAsync(ReceiverGuard, () => InsertPlanWithoutOpeningAsync(db, handle, Guid.NewGuid()));
                Assert.Empty(await db.Set<MemberReceiverStop>().ToListAsync());
            }

            await UpgradeAsync();
            await migrator.MigrateAsync(MemberResponseWritesMigration);
            Assert.DoesNotContain(MemberReceiverStopsMigration, await db.Database.GetAppliedMigrationsAsync());
            await UpgradeAsync();

            // An older writer may still create an opening without receiver evidence.
            Assert.True(await opening.HandleAsync(MintIntentHandle()));
            Assert.Empty(await db.Set<MemberReceiverStop>().ToListAsync());
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    [InlineData(true, IsolationLevel.RepeatableRead)]
    [InlineData(true, IsolationLevel.Serializable)]
    [InlineData(false, IsolationLevel.ReadCommitted)]
    [InlineData(false, IsolationLevel.RepeatableRead)]
    [InlineData(false, IsolationLevel.Serializable)]
    public Task ReceiverMigrationRollbackPreservesAnOpeningCommittedAfterTheSnapshot(
        bool receiver, IsolationLevel isolation) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            if (!receiver) await migrator.MigrateAsync(MemberResponseWritesMigration);
            var current = receiver ? MemberReceiverStopsMigration : MemberResponseWritesMigration;
            var previous = receiver ? MemberResponseWritesMigration : MemberHttpExecutionsMigration;
            var rollback = migrator.GenerateScript(current, previous, MigrationsSqlGenerationOptions.NoTransactions);
            var handle = MintIntentHandle();
            await using (var tx = await db.Database.BeginTransactionAsync(isolation))
            {
                // Read migration history without locking the new data tables.
                // A separate writer then commits before the exclusive lock.
                Assert.Contains(current, await db.Database.GetAppliedMigrationsAsync());
                if (receiver) await ReserveReceiverAsync(opening, handle, default);
                else Assert.True(await opening.HandleAsync(handle));
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(rollback));
                Assert.Contains(isolation == IsolationLevel.ReadCommitted
                    ? receiver ? "Preserve receiver history" : "Preserve response write history"
                    : "rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync();
            }
            Assert.Contains(current, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(handle, (await db.Set<MemberResponseCoverage>().SingleAsync()).Handle);
            if (receiver) Assert.Equal(handle, (await db.Set<MemberReceiverStop>().SingleAsync()).Handle);
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.Serializable)]
    public Task ReceiverMigrationCannotAttachAPlanToAConcurrentLegacyOpening(
        IsolationLevel planIsolation, IsolationLevel legacyIsolation) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            await using var legacy = await opening.Databases.CreateDbContextAsync();
            var handle = MintIntentHandle();
            await using (var writer = await legacy.Database.BeginTransactionAsync(legacyIsolation))
            await using (var plan = await db.Database.BeginTransactionAsync(planIsolation))
            {
                await InsertReceiverOpeningAsync(legacy, opening, handle);
                if (planIsolation == IsolationLevel.ReadCommitted)
                {
                    await using var coverage = await opening.Databases.CreateDbContextAsync();
                    await AssertResponseConstraintAsync("MemberResponseCoverageIsolation", () =>
                        coverage.Database.ExecuteSqlAsync($"""
                            INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({handle}, 0)
                            """));
                    // Before the guard, a plan with no opening of its own could commit
                    // after the legacy writer became visible to the deferred FK.
                    await AssertResponseConstraintAsync("MemberReceiverStopIsolation", () =>
                        InsertReceiverPlanAsync(db, handle, Guid.NewGuid()));
                    await writer.CommitAsync();
                }
                else
                {
                    Assert.Equal(1, await InsertReceiverPlanAsync(db, handle, Guid.NewGuid()));
                    await writer.CommitAsync();
                    var error = await Assert.ThrowsAsync<PostgresException>(() => plan.CommitAsync());
                    Assert.True(error.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.SerializationFailure);
                }
            }
            Assert.Equal(handle, (await db.Set<MemberHandleIntent>().SingleAsync()).Handle);
            Assert.Empty(await db.Set<MemberReceiverStop>().ToListAsync());
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReceiverMigrationProtectsTheOriginalRegistration(bool block) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            var stops = db.Set<MemberReceiverStop>().AsNoTracking();
            var handle = MintIntentHandle();
            var id = Guid.NewGuid();
            // PostgreSQL stores whole microseconds. Exercise both sub-microsecond
            // remainders observed on Linux even on clocks with coarser resolution.
            var now = opening.Clock.GetUtcNow();
            var created = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            opening.Clock.Now = created.AddTicks(block ? 1 : 5);
            var early = created.AddSeconds(-1);
            var later = created.AddSeconds(1);
            var last = created.AddSeconds(2);

            await AssertResponseConstraintAsync(ReceiverState, () => InsertPlanWithoutOpeningAsync(db, handle, Guid.Empty));
            await AssertResponseConstraintAsync(ReceiverGuard, () => InsertPlanWithoutOpeningAsync(db, handle, id, started: created));
            await AssertResponseConstraintAsync(ReceiverGuard, () => InsertPlanWithoutOpeningAsync(db, handle, id, blocked: created));
            await AssertResponseConstraintAsync(ReceiverGuard, () => InsertPlanWithoutOpeningAsync(db, handle, id, drained: created));
            var orphan = await Assert.ThrowsAsync<PostgresException>(() => InsertPlanWithoutOpeningAsync(db, handle, id));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);

            // Write directly to exercise the storage contract independently of the runtime transition predicates.
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                Assert.Equal(1, await InsertReceiverPlanAsync(db, handle, id));
                await InsertReceiverOpeningAsync(db, opening, handle);
                await transaction.CommitAsync();
            }
            Assert.Equal(created, await db.Set<MemberHandleIntent>().AsNoTracking()
                .Where(h => h.Handle == handle).Select(h => h.CreatedAt).SingleAsync());

            async Task AssertPreservedAsync(DateTimeOffset? started, DateTimeOffset? blocked, DateTimeOffset? drained)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(MemberResponseWritesMigration));
                Assert.Contains("Preserve receiver history before rollback", error.MessageText);
                Assert.Contains(MemberReceiverStopsMigration, await db.Database.GetAppliedMigrationsAsync());
                var row = await stops.SingleAsync();
                Assert.Equal((handle, id, started, blocked, drained),
                    (row.Handle, row.ReceiverId, row.StartedAt, row.BlockedAt, row.DrainedAt));
            }

            Task<int> TransitionAsync(DateTimeOffset? started = null, DateTimeOffset? blocked = null,
                DateTimeOffset? drained = null) =>
                stops.ExecuteUpdateAsync(s => s.SetProperty(r => r.StartedAt, started)
                    .SetProperty(r => r.BlockedAt, blocked).SetProperty(r => r.DrainedAt, drained));

            Task RejectAsync(string constraint, DateTimeOffset? started = null, DateTimeOffset? blocked = null,
                DateTimeOffset? drained = null) =>
                AssertResponseConstraintAsync(constraint, () => TransitionAsync(started, blocked, drained));

            var other = MintIntentHandle();
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertPlanWithoutOpeningAsync(db, other, id));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.Equal("IX_MemberReceiverStops_ReceiverId", duplicate.ConstraintName);
            await AssertResponseConstraintAsync(ReceiverGuard, () => stops.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(ReceiverGuard, () =>
                db.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "MemberReceiverStops" """));
            await AssertResponseConstraintAsync(ReceiverGuard, () => stops.ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.ReceiverId, Guid.NewGuid()).SetProperty(r => r.StartedAt, created)));
            await AssertResponseConstraintAsync(ReceiverGuard, () => stops.ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.Handle, other).SetProperty(r => r.BlockedAt, created)));
            await RejectAsync(ReceiverGuard);
            await RejectAsync(ReceiverGuard, started: early);
            await RejectAsync(ReceiverGuard, blocked: early);
            await RejectAsync(ReceiverGuard, drained: later);
            await RejectAsync(ReceiverGuard, started: created, drained: later);
            await RejectAsync(ReceiverState, started: created, blocked: created);
            await RejectAsync(ReceiverState, started: DateTimeOffset.MaxValue);
            await RejectAsync(ReceiverState, blocked: DateTimeOffset.MaxValue);
            await AssertPreservedAsync(null, null, null);

            if (block)
            {
                Assert.Equal(1, await TransitionAsync(blocked: opening.Clock.Now));
                await RejectAsync(ReceiverGuard);
                await RejectAsync(ReceiverGuard, started: later);
                await RejectAsync(ReceiverGuard, blocked: later);
                await AssertPreservedAsync(null, created, null);
                return;
            }

            Assert.Equal(1, await TransitionAsync(started: opening.Clock.Now.AddSeconds(1)));
            await RejectAsync(ReceiverGuard);
            await RejectAsync(ReceiverGuard, blocked: last);
            await RejectAsync(ReceiverGuard, started: created, drained: last);
            await RejectAsync(ReceiverState, started: later, drained: created);
            await RejectAsync(ReceiverState, started: later, drained: DateTimeOffset.MaxValue);
            await AssertPreservedAsync(later, null, null);
            Assert.Equal(1, await TransitionAsync(started: later, drained: opening.Clock.Now.AddSeconds(1)));
            await RejectAsync(ReceiverGuard, started: later, drained: last);
            await RejectAsync(ReceiverGuard, started: later);
            await AssertPreservedAsync(later, null, later);
        }, initialMigration: TransferMigration);
}
