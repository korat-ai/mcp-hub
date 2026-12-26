using System.Data;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string TransferMigration = "20261216083716_AddMemberTransferAttempts";
    private const string TransferGuard = "MemberTransferAttemptMonotone";
    private const string TransferCoverageGuard = "MemberTransferCoverageMonotone";
    private const string TransferState = "MemberTransferAttemptState";

    private static Task<int> InsertTransferCoverageAsync(KoratDbContext db, string handle, Guid receiver, long count = 0) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberTransferCoverages" ("Handle", "ReceiverId", "AttemptCount")
            VALUES ({handle}, {receiver}, {count})
            """);

    // Exercise the migration independently of the runtime registration and reservation predicates.
    private sealed record TransferTarget(string Handle, Guid Receiver, string Session)
    {
        public Task<int> ReserveAsync(KoratDbContext db, Guid attempt, bool claimed = false, CancellationToken ct = default) =>
            db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt", "ClaimedAt")
                VALUES ({attempt}, {Handle}, {Receiver}, {Session}, statement_timestamp(),
                        CASE WHEN {claimed} THEN statement_timestamp() END)
                ON CONFLICT DO NOTHING
                """, ct);
    }

    private static async Task<TransferTarget> CreateTransferTargetAsync(ApprovedOpening opening, bool start = true)
    {
        var handle = MintIntentHandle();
        var receiver = Guid.NewGuid();
        await using var db = await opening.Databases.CreateDbContextAsync();
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            await InsertReceiverPlanAsync(db, handle, receiver);
            await InsertConsumerIndexAsync(db, handle, opening.Consumer.Value, receiver);
            await InsertTransferCoverageAsync(db, handle, receiver);
            await InsertReceiverOpeningAsync(db, opening, handle);
            await tx.CommitAsync();
        }
        if (start)
            Assert.Equal(1, await db.Set<MemberReceiverStop>().Where(s => s.Handle == handle)
                .ExecuteUpdateAsync(q => q.SetProperty(s => s.StartedAt, opening.Clock.Now)));
        var session = SessionId.New();
        Assert.True(await opening.BackendAsync(handle, session));
        return new(handle, receiver, session.Value);
    }

    [Fact]
    public Task TransferMigrationNeverInfersCoverageForAnExistingReceiver() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ConsumerIndexMigration);
            var handle = MintIntentHandle();
            var receiver = Guid.NewGuid();
            await WriteConsumerIndexOpeningAsync(opening, handle, receiver);

            async Task UpgradeAsync()
            {
                await migrator.MigrateAsync(TransferMigration);
                Assert.Empty(await db.Set<MemberTransferCoverage>().ToListAsync());
                // This test stops at the first transfer schema, before action columns exist.
                Assert.False(await db.Set<MemberTransferAttempt>().AnyAsync());
                Assert.Equal(receiver, await db.Set<MemberConsumerRegistration>().Select(i => i.ReceiverId).SingleAsync());
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                await AssertResponseConstraintAsync(TransferCoverageGuard, () =>
                    InsertTransferCoverageAsync(db, handle, receiver));
            }

            await UpgradeAsync();
            await migrator.MigrateAsync(ConsumerIndexMigration);
            Assert.DoesNotContain(TransferMigration, await db.Database.GetAppliedMigrationsAsync());
            await UpgradeAsync();
            var indexes = await db.Database.SqlQueryRaw<string>("""
                SELECT indexdef FROM pg_indexes
                WHERE schemaname = current_schema() AND tablename = 'MemberTransferAttempts'
                """).ToListAsync();
            Assert.Contains(indexes, sql => sql.Contains("""("Handle")"""));
            await AssertResponseConstraintAsync("MemberTransferCoverageIsolation", () =>
                InsertTransferCoverageAsync(db, MintIntentHandle(), receiver));

            async Task RejectAsync(bool register, bool wrongReceiver, long count)
            {
                var fresh = MintIntentHandle();
                var id = Guid.NewGuid();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                await InsertReceiverPlanAsync(db, fresh, id);
                if (register) await InsertConsumerIndexAsync(db, fresh, opening.Consumer.Value, id);
                await AssertResponseConstraintAsync(TransferCoverageGuard, () =>
                    InsertTransferCoverageAsync(db, fresh, wrongReceiver ? receiver : id, count));
            }
            await RejectAsync(false, false, 0);
            await RejectAsync(true, true, 0);
            await RejectAsync(true, false, 1);
            Assert.Empty(await db.Set<MemberTransferCoverage>().ToListAsync());
        }, initialMigration: TransferMigration);

    [Fact]
    public Task TransferMigrationRequiresTheOriginalReceiverAndBackendAndCountsOnlyInsertedRows() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var original = await CreateTransferTargetAsync(opening);
            var peer = await CreateTransferTargetAsync(opening);
            var planned = await CreateTransferTargetAsync(opening, start: false);
            var id = Guid.NewGuid();
            var coverage = db.Set<MemberTransferCoverage>().AsNoTracking();
            var attempts = db.Set<MemberTransferAttempt>().AsNoTracking();
            Assert.Empty(await db.Sessions.ToListAsync());
            await AssertResponseConstraintAsync(TransferGuard, () => planned.ReserveAsync(db, id));
            await AssertResponseConstraintAsync(TransferGuard, () =>
                (original with { Receiver = peer.Receiver }).ReserveAsync(db, id));
            await AssertResponseConstraintAsync(TransferGuard, () =>
                (original with { Session = peer.Session }).ReserveAsync(db, id));
            await AssertResponseConstraintAsync(TransferGuard, () => original.ReserveAsync(db, id, claimed: true));
            await AssertResponseConstraintAsync(TransferState, () => original.ReserveAsync(db, Guid.Empty));
            await AssertResponseConstraintAsync(TransferCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(q => q.SetProperty(c => c.AttemptCount, 1L)));
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, await original.ReserveAsync(db, id));
                await tx.RollbackAsync();
            }
            Assert.Empty(await attempts.ToListAsync());
            Assert.All(await coverage.ToListAsync(), c => Assert.Equal(0L, c.AttemptCount));
            Assert.Equal(1, await original.ReserveAsync(db, id));
            Assert.Equal(0, await original.ReserveAsync(db, id));
            Assert.Equal(0, await peer.ReserveAsync(db, id));
            await AssertResponseConstraintAsync(TransferCoverageGuard, () => coverage.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(TransferCoverageGuard, () => db.Database.ExecuteSqlRawAsync(
                """TRUNCATE "MemberTransferCoverages", "MemberTransferAttempts" """));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(TransferGuard, () => db.Database.ExecuteSqlRawAsync(
                """TRUNCATE "MemberTransferAttempts" """));
            var row = await attempts.SingleAsync();
            Assert.Equal((id, original.Handle, original.Receiver, original.Session),
                (row.AttemptId, row.Handle, row.ReceiverId, row.SessionId));
            Assert.All(await coverage.ToListAsync(), c => Assert.Equal(c.Handle == original.Handle ? 1L : 0L, c.AttemptCount));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferMigrationPreservesZeroReservedClaimedAndFinishedHistory(bool withheld) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var target = await CreateTransferTargetAsync(opening);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var attempts = db.Set<MemberTransferAttempt>().AsNoTracking();
            var id = Guid.NewGuid();
            async Task PreserveAsync(long count)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    db.GetService<IMigrator>().MigrateAsync(ConsumerIndexMigration));
                Assert.Contains("Preserve transfer history and coverage", error.MessageText);
                Assert.Contains(TransferMigration, await db.Database.GetAppliedMigrationsAsync());
                Assert.Equal(count, await db.Set<MemberTransferCoverage>().Select(c => c.AttemptCount).SingleAsync());
                Assert.Equal(count, await attempts.LongCountAsync());
            }

            await PreserveAsync(0);
            Assert.Equal(1, await target.ReserveAsync(db, id));
            await PreserveAsync(1);
            // This test stays on the original transfer schema. Read only
            // fields that existed before restricted replies were introduced.
            var time = await attempts.Select(t => t.ReservedAt).SingleAsync();
            var claim = time.AddSeconds(1);
            var finish = time.AddSeconds(2);
            await AssertResponseConstraintAsync(TransferState, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, time.AddSeconds(-1))));
            await AssertResponseConstraintAsync(TransferState, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.Withheld, true)));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, claim).SetProperty(a => a.FinishedAt, finish)));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, claim).SetProperty(a => a.ReceiverId, Guid.NewGuid())));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, claim).SetProperty(a => a.SessionId, SessionId.New().Value)));

            Assert.Equal(1, await db.Set<MemberConsumerRegistration>().ExecuteUpdateAsync(q => q.SetProperty(i => i.Closed, true)));
            Assert.Equal(1, await attempts.ExecuteUpdateAsync(q => q.SetProperty(a => a.ClaimedAt, claim)));
            await PreserveAsync(1);
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, finish)));
            await AssertResponseConstraintAsync(TransferState, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.FinishedAt, time)));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.ClaimedAt, time).SetProperty(a => a.FinishedAt, finish)));

            Assert.Equal(1, await attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.FinishedAt, finish).SetProperty(a => a.Withheld, withheld)));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.Withheld, !withheld)));
            await AssertResponseConstraintAsync(TransferGuard, () => attempts.ExecuteUpdateAsync(q =>
                q.SetProperty(a => a.FinishedAt, finish.AddSeconds(1))));
            await PreserveAsync(1);
            var row = await attempts.Select(t => new
            {
                t.AttemptId, t.ReservedAt, t.ClaimedAt, t.FinishedAt, t.Withheld
            }).SingleAsync();
            Assert.Equal((id, time, claim, finish, withheld),
                (row.AttemptId, row.ReservedAt, row.ClaimedAt, row.FinishedAt, row.Withheld));
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task TransferMigrationOrdersEachReservationAgainstCloseAndDrain(bool drain, bool reserveFirst) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var target = await CreateTransferTargetAsync(opening);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var first = await opening.Databases.CreateDbContextAsync(ct);
            await using var second = await opening.Databases.CreateDbContextAsync(ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            await using var tx = await first.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            Task<int> CloseAsync(KoratDbContext db) => drain
                ? db.Set<MemberReceiverStop>().ExecuteUpdateAsync(q => q.SetProperty(s => s.DrainedAt, opening.Clock.Now), ct)
                : db.Set<MemberConsumerRegistration>().ExecuteUpdateAsync(q => q.SetProperty(i => i.Closed, true), ct);

            var id = Guid.NewGuid();
            Assert.Equal(1, await (reserveFirst ? target.ReserveAsync(first, id, ct: ct) : CloseAsync(first)));
            var waiting = reserveFirst ? CloseAsync(second) : target.ReserveAsync(second, id, ct: ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, waiting);
                var pid = ((NpgsqlConnection)first.Database.GetDbConnection()).ProcessID;
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, pid, ct));
                await tx.CommitAsync(ct);
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }
            if (reserveFirst) Assert.Equal(1, await waiting);
            else await AssertResponseConstraintAsync(TransferGuard, () => waiting);
            await AssertResponseConstraintAsync(TransferGuard, () => target.ReserveAsync(second, Guid.NewGuid(), ct: ct));
            var expected = reserveFirst ? 1L : 0L;
            Assert.Equal(expected, await observer.Set<MemberTransferAttempt>().LongCountAsync(ct));
            Assert.Equal(expected, await observer.Set<MemberTransferCoverage>().Select(c => c.AttemptCount).SingleAsync(ct));
        });

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public Task TransferMigrationRollbackPreservesCoverageCommittedAfterTheSnapshot(IsolationLevel isolation) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var rollback = db.GetService<IMigrator>().GenerateScript(TransferMigration,
                ConsumerIndexMigration, MigrationsSqlGenerationOptions.NoTransactions);
            await using (var tx = await db.Database.BeginTransactionAsync(isolation))
            {
                Assert.Contains(TransferMigration, await db.Database.GetAppliedMigrationsAsync());
                await CreateTransferTargetAsync(opening);
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(rollback));
                Assert.Contains(isolation == IsolationLevel.ReadCommitted
                    ? "Preserve transfer history and coverage"
                    : "rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync();
            }
            Assert.Contains(TransferMigration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(0L, await db.Set<MemberTransferCoverage>().Select(c => c.AttemptCount).SingleAsync());
        });
}
