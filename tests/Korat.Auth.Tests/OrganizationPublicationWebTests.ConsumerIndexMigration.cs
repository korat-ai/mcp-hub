using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string ConsumerIndexMigration = "20261216011859_AddMemberConsumerRegistrations";
    private const string ConsumerIndexGuard = "MemberConsumerRegistrationMonotone";

    private static Task<int> InsertConsumerIndexAsync(KoratDbContext db, string handle, string consumer,
        Guid receiver, bool closed = false) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberConsumerRegistrations" ("Handle", "ConsumerId", "ReceiverId", "Closed")
            VALUES ({handle}, {consumer}, {receiver}, {closed})
            """);

    // Exercise the schema without going through the registration writer.
    private static async Task WriteConsumerIndexOpeningAsync(ApprovedOpening opening, string handle,
        Guid receiver, bool legacy = false)
    {
        await using var db = await opening.Databases.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await InsertReceiverPlanAsync(db, handle, receiver);
        if (!legacy) await InsertConsumerIndexAsync(db, handle, opening.Consumer.Value, receiver);
        await InsertReceiverOpeningAsync(db, opening, handle);
        await tx.CommitAsync();
    }

    [Fact]
    public Task ConsumerIndexMigrationNeverInfersARegistrationForAnExistingReceiver() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberReceiverStopsMigration);
            var handle = MintIntentHandle();
            var receiver = Guid.NewGuid();
            await WriteConsumerIndexOpeningAsync(opening, handle, receiver, legacy: true);

            async Task UpgradeAsync()
            {
                await migrator.MigrateAsync(ConsumerIndexMigration);
                Assert.Empty(await db.Set<MemberConsumerRegistration>().ToListAsync());
                Assert.Equal(receiver, await db.Set<MemberReceiverStop>().Select(r => r.ReceiverId).SingleAsync());
                Assert.Equal(opening.Consumer.Value,
                    await db.Set<MemberHandleIntent>().Select(h => h.ConsumerId).SingleAsync());
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                    InsertConsumerIndexAsync(db, handle, opening.Consumer.Value, receiver));
            }

            await UpgradeAsync();
            await migrator.MigrateAsync(MemberReceiverStopsMigration);
            Assert.DoesNotContain(ConsumerIndexMigration, await db.Database.GetAppliedMigrationsAsync());
            await UpgradeAsync();

            // An old writer can still commit without inventing lookup history.
            await WriteConsumerIndexOpeningAsync(opening, MintIntentHandle(), Guid.NewGuid(), legacy: true);
            Assert.Empty(await db.Set<MemberConsumerRegistration>().ToListAsync());
            var indexes = await db.Database.SqlQueryRaw<string>("""
                SELECT indexdef FROM pg_indexes
                WHERE schemaname = current_schema() AND tablename = 'MemberConsumerRegistrations'
                """).ToListAsync();
            Assert.Contains(indexes, sql => sql.Contains("""("ConsumerId", "Handle") WHERE (NOT "Closed")"""));
            Assert.Contains(indexes, sql => sql.Contains("UNIQUE INDEX") && sql.Contains("""("ReceiverId")"""));
        }, initialMigration: TransferMigration);

    [Fact]
    public Task ConsumerIndexMigrationRequiresItsOwnPlanAndMatchingOpening() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var handle = MintIntentHandle();
            var id = Guid.NewGuid();
            var consumer = opening.Consumer.Value;
            await AssertResponseConstraintAsync("MemberConsumerRegistrationIsolation", () =>
                InsertConsumerIndexAsync(db, handle, consumer, id));

            async Task RejectAsync(string target, Guid receiver, bool closed = false, bool plan = true)
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                if (plan) await InsertReceiverPlanAsync(db, handle, id);
                await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                    InsertConsumerIndexAsync(db, target, consumer, receiver, closed));
            }

            await RejectAsync(handle, id, plan: false);
            await RejectAsync(handle, Guid.NewGuid());
            await RejectAsync(MintIntentHandle(), id);
            await RejectAsync(handle, id, closed: true);

            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                await InsertReceiverPlanAsync(db, handle, id);
                await InsertConsumerIndexAsync(db, handle, "other-consumer", id);
                await InsertReceiverOpeningAsync(db, opening, handle);
                await AssertResponseConstraintAsync("MemberConsumerRegistrationOpening", () => tx.CommitAsync());
            }
            Assert.Empty(await db.Set<MemberConsumerRegistration>().ToListAsync());
            Assert.Empty(await db.Set<MemberReceiverStop>().ToListAsync());
            Assert.Empty(await db.Set<MemberHandleIntent>().ToListAsync());
        });

    [Fact]
    public Task ConsumerIndexMigrationAllowsOnlyClosingTheOriginalRegistration() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var receiver = Guid.NewGuid();
            await WriteConsumerIndexOpeningAsync(opening, handle, receiver);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var rows = db.Set<MemberConsumerRegistration>().AsNoTracking();
            var other = MintIntentHandle();
            var otherId = Guid.NewGuid();

            async Task PreserveAsync(bool closed)
            {
                await AssertResponseConstraintAsync(ConsumerIndexGuard, () => rows.ExecuteDeleteAsync());
                await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                    db.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "MemberConsumerRegistrations" """));
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    db.GetService<IMigrator>().MigrateAsync(MemberReceiverStopsMigration));
                Assert.Contains("Preserve consumer registration history", error.MessageText);
                Assert.Contains(ConsumerIndexMigration, await db.Database.GetAppliedMigrationsAsync());
                var row = await rows.SingleAsync();
                Assert.Equal((handle, opening.Consumer.Value, receiver, closed),
                    (row.Handle, row.ConsumerId, row.ReceiverId, row.Closed));
            }

            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, false)));
            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, true).SetProperty(r => r.Handle, other)));
            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, true).SetProperty(r => r.ReceiverId, otherId)));
            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, true).SetProperty(r => r.ConsumerId, "other")));
            await PreserveAsync(false);

            Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, true)));
            Assert.Null((await db.Set<MemberReceiverStop>().SingleAsync()).BlockedAt);
            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, false)));
            await AssertResponseConstraintAsync(ConsumerIndexGuard, () =>
                rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Closed, true)));
            await PreserveAsync(true);
        }, initialMigration: TransferMigration);

    [Fact]
    public Task ConsumerIndexMigrationRollbackWaitsForAnUncommittedRegistrationBeforeCheckingHistory() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            await using var writer = await opening.Databases.CreateDbContextAsync(ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var handle = MintIntentHandle();
            var receiver = Guid.NewGuid();
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await InsertReceiverPlanAsync(writer, handle, receiver);
            await InsertConsumerIndexAsync(writer, handle, opening.Consumer.Value, receiver);
            await InsertReceiverOpeningAsync(writer, opening, handle);

            // Without LOCK before the emptiness check, DROP TABLE itself would
            // wait here, then silently discard the registration after commit.
            var rollback = db.GetService<IMigrator>().MigrateAsync(MemberReceiverStopsMigration, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, rollback);
                var writerPid = ((NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID;
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, writerPid, ct));
                await tx.CommitAsync(ct);
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => rollback.WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            var error = await Assert.ThrowsAsync<PostgresException>(() => rollback);
            Assert.Contains("Preserve consumer registration history", error.MessageText);
            Assert.Contains(ConsumerIndexMigration, await observer.Database.GetAppliedMigrationsAsync(ct));
            Assert.Equal(handle, (await observer.Set<MemberConsumerRegistration>().SingleAsync(ct)).Handle);
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public Task ConsumerIndexMigrationRollbackPreservesARegistrationCommittedAfterTheSnapshot(IsolationLevel isolation) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var rollback = db.GetService<IMigrator>().GenerateScript(ConsumerIndexMigration,
                MemberReceiverStopsMigration, MigrationsSqlGenerationOptions.NoTransactions);
            var handle = MintIntentHandle();
            await using (var tx = await db.Database.BeginTransactionAsync(isolation))
            {
                Assert.Contains(ConsumerIndexMigration, await db.Database.GetAppliedMigrationsAsync());
                await WriteConsumerIndexOpeningAsync(opening, handle, Guid.NewGuid());
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(rollback));
                Assert.Contains(isolation == IsolationLevel.ReadCommitted
                    ? "Preserve consumer registration history"
                    : "rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync();
            }
            Assert.Contains(ConsumerIndexMigration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(handle, (await db.Set<MemberConsumerRegistration>().SingleAsync()).Handle);
        });
}
