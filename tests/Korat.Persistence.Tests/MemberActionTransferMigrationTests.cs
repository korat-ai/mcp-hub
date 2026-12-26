using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ActionTransferMigration = "20261226115818_AddMemberActionTransfers";
    private const string TransferTransition = "MemberActionTransferTransition";
    private const string ReceiverTransfer = "MemberActionReceiverTransfer";

    // Exercise the storage boundary independently of the runtime predicates.
    private sealed record ActionTransfer(MemberActionStart Start, string Handle, Guid Receiver,
        Guid Transfer, Guid Publication)
    {
        public static async Task<ActionTransfer> CreateAsync(KoratDbContext db, char digit)
        {
            var receiver = Guid.NewGuid();
            var (execution, policy) = await AddActionExecutionAsync(db, "route-" + digit, digit, receiver);
            return new(await AddOutputStartAsync(db, execution, policy, 1), execution.Handle,
                receiver, Guid.NewGuid(), Guid.NewGuid());
        }

        public string Output(string stage, char digest = 'A') => $"""
            INSERT INTO "MemberActionOutputs"
                ("AttemptId", "ReservationId", "ActivationId", "GrantId", "Digest", "ReservedAt", "State", "Stage")
            VALUES ('{Start.AttemptId}', '{(stage == "publication" ? Publication : Guid.NewGuid())}',
                '{Start.ActivationId}', '{Start.GrantId}', repeat('{digest}', 64), '{Now:O}', 'pending', '{stage}')
            """;

        public string Reserve(Guid? source = null, Guid? publication = null, char digest = 'A', string? session = null) => $"""
            INSERT INTO "MemberTransferAttempts"
                ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt",
                    "ActionId", "SourceReservationId", "PublicationId", "ReplyDigest")
            VALUES ('{Transfer}', '{Handle}', '{Receiver}', '{session ?? Start.SessionId}', '{Now:O}',
                '{Start.AttemptId}', '{source ?? Start.ReservationId}', '{publication ?? Publication}', repeat('{digest}', 64))
            """;

        public string Claim => $"""
            UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt", "ActionClaimId" = gen_random_uuid()
            WHERE "AttemptId" = '{Transfer}'
            """;

        public string Finish(bool withheld) => $"""
            UPDATE "MemberTransferAttempts" SET "FinishedAt" = "ReservedAt",
                "ActionFinishId" = gen_random_uuid(), "Withheld" = {withheld}
            WHERE "AttemptId" = '{Transfer}'
            """;

        public async Task PublishAsync(KoratDbContext db)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(Output("publication")));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(Reserve()));
            await tx.CommitAsync();
        }

        public async Task ProgressAsync(KoratDbContext db, string stage, string state)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberActionOutputs" SET "State" = {state},
                    "InvokedAt" = CASE WHEN {state} = 'invoked' THEN "ReservedAt" ELSE "InvokedAt" END,
                    "FinishedAt" = CASE WHEN {state} IN ('returned', 'skipped') THEN "ReservedAt" END
                WHERE "AttemptId" = {Start.AttemptId} AND "Stage" = {stage}
                """));
        }
    }

    [SkippableFact]
    public Task MemberActionTransferUpgradePreservesOldWritersAndLocalHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionOutputMigration);
            var a = await ActionTransfer.CreateAsync(db, 'A');
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberActionOutputs"
                    ("AttemptId", "ReservationId", "ActivationId", "GrantId", "Digest", "ReservedAt", "State")
                VALUES ({a.Start.AttemptId}, {Guid.NewGuid()}, {a.Start.ActivationId}, {a.Start.GrantId},
                    repeat('A', 64), {Now}, 'pending');
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                    VALUES ({a.Transfer}, {a.Handle}, {a.Receiver}, {a.Start.SessionId}, {Now});
                """);
            await db.Database.MigrateAsync(ActionTransferMigration);
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal("local", await db.Set<MemberActionOutput>().Select(x => x.Stage).SingleAsync());
            Assert.Null(await db.Set<MemberTransferAttempt>().Select(x => x.ActionId).SingleAsync());
            await RejectAsync(db, """
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt", "ActionClaimId" = gen_random_uuid()
                """, TransferTransition);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt"
                """));
            await a.ProgressAsync(db, "local", "skipped");
            await RejectAsync(db, a.Output("publication"), "IX_MemberActionOutputs_Initial");
            await db.Database.MigrateAsync(ActionOutputMigration);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberTransferAttempts" SET "FinishedAt" = "ClaimedAt"
                """));
            await db.Database.MigrateAsync(ActionTransferMigration);
            Assert.True(await db.Set<MemberTransferAttempt>().AnyAsync(t => t.ActionId == null && t.FinishedAt != null));
            Assert.True(await db.Set<MemberActionOutput>().AnyAsync(o => o.Stage == "local" && o.State == "skipped"));
            Assert.Equal(1, await db.Set<MemberTransferCoverage>().Select(x => x.AttemptCount).SingleAsync());
        });

    [SkippableFact]
    public Task MemberActionTransferBindsOnePublicationAndRejectsOldClaimsAndMixedReceipts() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionTransferMigration);
            var a = await ActionTransfer.CreateAsync(db, 'A');
            var b = await ActionTransfer.CreateAsync(db, 'B');
            await RejectAsync(db, a.Output("publication"), "MemberActionPublicationTransfer");
            await RejectAsync(db, a.Reserve(), TransferTransition);
            foreach (var sql in new[]
            {
                a.Reserve(source: b.Start.ReservationId), a.Reserve(publication: b.Publication),
                a.Reserve(digest: 'B'), a.Reserve(session: b.Start.SessionId), (a with { Receiver = b.Receiver }).Reserve(),
                (a with { Handle = b.Handle, Receiver = b.Receiver }).Reserve(),
                (a with { Transfer = a.Start.AttemptId }).Reserve(),
                (a with { Transfer = a.Start.ReservationId }).Reserve(),
                (a with { Transfer = a.Publication }).Reserve()
            })
            {
                await using var rejected = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlRawAsync(a.Output("publication"));
                await RejectAsync(db, sql, TransferTransition);
            }
            await using (var rolledBack = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync(a.Output("publication"));
                await db.Database.ExecuteSqlRawAsync(a.Reserve());
                await rolledBack.RollbackAsync();
            }
            Assert.False(await db.Set<MemberTransferAttempt>().AnyAsync());
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync());
            Assert.False(await db.Set<MemberTransferCoverage>().AnyAsync(c => c.AttemptCount != 0));
            await a.PublishAsync(db);
            await RejectAsync(db, a.Claim, TransferTransition);
            await RejectAsync(db, a.Finish(true), TransferTransition);
            await a.ProgressAsync(db, "publication", "invoked");
            await RejectAsync(db, a.Finish(true), TransferTransition);
            await RejectAsync(db, a.Output("local"), "IX_MemberActionOutputs_Initial");
            await RejectAsync(db, a.Output("receiver"), ReceiverTransfer);
            await RejectAsync(db, """
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt"
                """, TransferTransition);
            await RejectAsync(db, """
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt",
                    "ActionClaimId" = gen_random_uuid(), "ReplyDigest" = repeat('B', 64)
                """, TransferTransition);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Claim));
            await RejectAsync(db, a.Claim, TransferTransition);
            await RejectAsync(db, a.Output("receiver", 'B'), ReceiverTransfer);
            await RejectAsync(db, b.Output("receiver"), ReceiverTransfer);
            await RejectAsync(db, a.Finish(false), TransferTransition);
            await RejectAsync(db, """
                UPDATE "MemberTransferAttempts" SET "FinishedAt" = "ClaimedAt", "Withheld" = true
                """, TransferTransition);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Output("receiver")));
            await HoldsAsync(true, true);
            var samePair = a with
            {
                Start = await AddOutputStartAsync(db,
                    await db.Set<MemberHttpExecution>().SingleAsync(e => e.SessionId == a.Start.SessionId),
                    await db.Set<MemberActionPolicyRecord>().SingleAsync(p => p.ActivationId == a.Start.ActivationId), 2)
            };
            await RejectAsync(db, samePair.Output("local"), "IX_MemberActionOutputs_PendingPair");
            await RejectAsync(db, a.Finish(true), TransferTransition);
            await a.ProgressAsync(db, "receiver", "invoked");
            await HoldsAsync(false, true);
            await RejectAsync(db, a.Finish(false), TransferTransition);
            await a.ProgressAsync(db, "receiver", "returned");
            // The transfer row remains a separate drain obligation. Even a
            // concurrent typed settlement cannot replace the winning receipt.
            await using (var other = factory.CreateDbContext())
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Finish(false)));
                var competing = other.Database.ExecuteSqlRawAsync(a.Finish(true));
                await AssertBlockedAsync(db, competing);
                await tx.CommitAsync();
                var duplicate = await Assert.ThrowsAsync<PostgresException>(() => competing);
                Assert.Equal("MemberTransferAttemptMonotone", duplicate.ConstraintName);
            }
            await HoldsAsync(false, true);
            await a.ProgressAsync(db, "publication", "returned");
            await HoldsAsync(false, false);
            var rollback = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(ActionOutputMigration));
            Assert.Equal("MemberActionTransferHistory", rollback.ConstraintName);
            await using var read = factory.CreateDbContext();
            Assert.Equal(ActionTransferMigration, (await read.Database.GetAppliedMigrationsAsync()).Last());
            var transfer = await read.Set<MemberTransferAttempt>().SingleAsync();
            Assert.False(transfer.Withheld);
            Assert.NotNull(transfer.ActionClaimId);
            Assert.NotNull(transfer.ActionFinishId);
            Assert.Equal(1, await read.Set<MemberTransferCoverage>().Where(c => c.Handle == a.Handle)
                .Select(c => c.AttemptCount).SingleAsync());
            Assert.Equal(2, await read.Set<MemberActionOutput>().CountAsync(o => o.State == "returned"));

            async Task HoldsAsync(bool edit, bool remove)
            {
                await using var check = factory.CreateDbContext();
                Assert.Equal(edit, await MemberActionStart.HasPendingForChangeAsync(check,
                    a.Start.ActivationId, a.Start.GrantId, default));
                Assert.Equal(remove, await MemberActionStart.HasOutstandingForRemovalAsync(check,
                    a.Start.ActivationId, a.Start.GrantId, default));
                Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(check,
                    b.Start.ActivationId, b.Start.GrantId, default));
            }
        });

    [SkippableFact]
    public Task MemberActionTransferSerializesReceiverAdmissionAndWithholdingInBothOrders() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionTransferMigration);
            await using var other = factory.CreateDbContext();
            var skipped = await ActionTransfer.CreateAsync(db, 'A');
            await skipped.PublishAsync(db);
            await skipped.ProgressAsync(db, "publication", "skipped");
            await RejectAsync(db, skipped.Claim, TransferTransition);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(skipped.Finish(true)));
            await RejectAsync(db, skipped.Output("receiver"), ReceiverTransfer);

            foreach (var receiverFirst in new[] { false, true })
            {
                var a = await ActionTransfer.CreateAsync(db, receiverFirst ? 'B' : 'C');
                await a.PublishAsync(db);
                await a.ProgressAsync(db, "publication", "invoked");
                await a.ProgressAsync(db, "publication", "returned");
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Claim));
                var receive = a.Output("receiver");
                var withhold = a.Finish(true);
                await using (var tx = await db.Database.BeginTransactionAsync())
                {
                    Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(receiverFirst ? receive : withhold));
                    var waiting = other.Database.ExecuteSqlRawAsync(receiverFirst ? withhold : receive);
                    await AssertBlockedAsync(db, waiting);
                    await tx.CommitAsync();
                    var error = await Assert.ThrowsAsync<PostgresException>(() => waiting);
                    Assert.Equal(receiverFirst ? TransferTransition : ReceiverTransfer, error.ConstraintName);
                }
                Assert.Equal(receiverFirst, await db.Set<MemberActionOutput>().AnyAsync(o =>
                    o.AttemptId == a.Start.AttemptId && o.Stage == "receiver"));
                if (receiverFirst)
                {
                    await a.ProgressAsync(db, "receiver", "skipped");
                    await RejectAsync(db, a.Finish(false), TransferTransition);
                    Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(withhold));
                }
            }
            Assert.Equal(3, await db.Set<MemberTransferAttempt>().CountAsync(t => t.Withheld && t.ActionFinishId != null));
            Assert.Equal(2, await db.Set<MemberTransferAttempt>().CountAsync(t => t.ActionClaimId != null));
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.FinishedAt == null));
        });

    [SkippableFact]
    public Task MemberActionTransferHasOneInitialRouteEvenAfterThePendingHoldClears() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await using var other = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionTransferMigration);
            foreach (var localFirst in new[] { true, false })
            {
                var a = await ActionTransfer.CreateAsync(db, localFirst ? 'A' : 'B');
                var winner = localFirst ? "local" : "publication";
                await using var tx = await db.Database.BeginTransactionAsync();
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Output(winner)));
                if (!localFirst)
                    Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Reserve()));
                await a.ProgressAsync(db, winner, "invoked");
                var competing = other.Database.ExecuteSqlRawAsync(a.Output(localFirst ? "publication" : "local"));
                await AssertBlockedAsync(db, competing);
                await tx.CommitAsync();
                var error = await Assert.ThrowsAsync<PostgresException>(() => competing);
                Assert.Equal("IX_MemberActionOutputs_Initial", error.ConstraintName);
                Assert.Equal(winner, await db.Set<MemberActionOutput>().Where(o => o.AttemptId == a.Start.AttemptId)
                    .Select(o => o.Stage).SingleAsync());
                Assert.Equal(localFirst ? 0L : 1L, await db.Set<MemberTransferCoverage>()
                    .Where(c => c.Handle == a.Handle).Select(c => c.AttemptCount).SingleAsync());
            }
        });

    private static async Task AssertBlockedAsync(KoratDbContext blocker, Task waiting)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!waiting.IsCompleted && !await blocker.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_locks
                WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(timeout.Token))
            await Task.Delay(10, timeout.Token);
        Assert.False(waiting.IsCompleted);
    }
}
