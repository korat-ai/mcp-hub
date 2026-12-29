using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ActionHttpMigration = "20261226153000_AddMemberActionHttpOutputs";

    private sealed record HttpOutput(ActionTransfer Route, Guid WriteId)
    {
        public string Write => $"""
            INSERT INTO "MemberResponseWrites" ("Handle", "AttemptId", "ActivationId", "ActivationVersion",
                "GrantId", "ConsumerId", "Stamp", "ReservedAt")
            SELECT "Handle", '{WriteId}', "ActivationId", "ActivationVersion", "GrantId", "ConsumerId", "Stamp", '{Now:O}'
            FROM "MemberHandleIntents" WHERE "Handle" = '{Route.Handle}'
            """;

        public string Output(int seconds = 0) => $"""
            INSERT INTO "MemberActionOutputs"
                ("AttemptId", "ReservationId", "ActivationId", "GrantId", "Digest", "ReservedAt", "State", "Stage")
            VALUES ('{Route.Start.AttemptId}', '{WriteId}', '{Route.Start.ActivationId}', '{Route.Start.GrantId}',
                repeat('B', 64), '{Now.AddSeconds(seconds):O}', 'pending', 'http')
            """;

        public string Confirm => $"""
            UPDATE "MemberResponseWrites" SET "ConfirmedAt" = "ReservedAt"
            WHERE "Handle" = '{Route.Handle}' AND "AttemptId" = '{WriteId}'
            """;

        public async Task ReserveAsync(KoratDbContext db, bool writeFirst = false)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(writeFirst ? Write : Output()));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(writeFirst ? Output() : Write));
            await tx.CommitAsync();
        }
    }

    [SkippableFact]
    public Task MemberActionHttpOutputUpgradePreservesOrdinaryWritesAndLocalHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionTransferMigration);
            var route = await ActionTransfer.CreateAsync(db, 'A');
            var old = new HttpOutput(route, Guid.NewGuid());
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(old.Write));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("local")));
            await route.ProgressAsync(db, "local", "invoked");
            await route.ProgressAsync(db, "local", "returned");

            await db.Database.MigrateAsync(ActionHttpMigration);
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(old.Confirm));
            await RejectAsync(db, old.Output(), "MemberActionHttpWrite");
            await db.Database.MigrateAsync(ActionTransferMigration);
            await RejectAsync(db, old.Output(), "MemberActionOutputStage");
            await db.Database.MigrateAsync(ActionHttpMigration);
            Assert.Equal(Now, (await db.Set<MemberResponseWrite>().SingleAsync()).ConfirmedAt);
            Assert.Equal(1, await db.Set<MemberResponseCoverage>().Select(c => c.AttemptCount).SingleAsync());
            var original = await db.Set<MemberActionOutput>().SingleAsync();
            Assert.Equal("local", original.Stage);
            Assert.Equal("returned", original.State);
            Assert.Equal(new string('A', 64), original.Digest);
        });

    [SkippableFact]
    public Task MemberActionHttpOutputBindsOneWriteAndRollsBackMismatchesAndCoverage() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionHttpMigration);
            var route = await ActionTransfer.CreateAsync(db, 'A');
            // Same activation, version, grant, consumer, stamp and timestamp. Only the
            // backend session's original handle can distinguish these two openings.
            var second = HandleIntent(await db.Set<MemberActivation>().SingleAsync(), 'B');
            await using (var opening = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({second.Handle}, 0)
                    """);
                db.Add(second);
                await db.SaveChangesAsync();
                await opening.CommitAsync();
            }
            var pair = new HttpOutput(route, Guid.NewGuid());
            var unrelated = pair with { Route = route with { Handle = second.Handle } };
            await RejectPairAsync(pair.Write, pair.Output()); // No source output.
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("local")));
            await route.ProgressAsync(db, "local", "invoked");
            await RejectAsync(db, pair.Output(), "MemberActionHttpWrite");
            await RejectPairAsync(unrelated.Write, pair.Output());
            await RejectPairAsync((pair with { WriteId = Guid.NewGuid() }).Write, pair.Output());
            await RejectPairAsync(pair.Write, pair.Output(seconds: 1));
            foreach (var id in new[] { route.Start.AttemptId, route.Start.ReservationId })
            {
                var reused = pair with { WriteId = id };
                await RejectPairAsync(reused.Write, reused.Output());
            }
            await using (var rolledBack = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync(pair.Output());
                await db.Database.ExecuteSqlRawAsync(pair.Write);
                await rolledBack.RollbackAsync();
            }
            Assert.False(await db.Set<MemberResponseWrite>().AnyAsync());
            Assert.False(await db.Set<MemberResponseCoverage>().AnyAsync(c => c.AttemptCount != 0));
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.Stage == "http"));

            await route.ProgressAsync(db, "local", "returned");
            await pair.ReserveAsync(db);
            Assert.True(await MemberActionStart.HasPendingForChangeAsync(db,
                route.Start.ActivationId, route.Start.GrantId, default));
            await RejectAsync(db, pair.Confirm, "MemberActionHttpReturn");
            // Same write ID on an unrelated handle must remain an ordinary response.
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(unrelated.Write));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(unrelated.Confirm));
            await route.ProgressAsync(db, "http", "invoked");
            await RejectAsync(db, pair.Confirm, "MemberActionHttpReturn");
            Assert.False(await MemberActionStart.HasPendingForChangeAsync(db,
                route.Start.ActivationId, route.Start.GrantId, default));
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(db,
                route.Start.ActivationId, route.Start.GrantId, default));
            await route.ProgressAsync(db, "http", "returned");
            Assert.Null(await db.Set<MemberResponseWrite>().Where(w => w.Handle == route.Handle)
                .Select(w => w.ConfirmedAt).SingleAsync());
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(pair.Confirm));
            await RejectAsync(db, (pair with { WriteId = Guid.NewGuid() }).Output(), "PK_MemberActionOutputs");

            var rollback = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(ActionTransferMigration));
            Assert.Equal("MemberActionHttpHistory", rollback.ConstraintName);
            await using var read = factory.CreateDbContext();
            Assert.Equal(ActionHttpMigration, (await read.Database.GetAppliedMigrationsAsync()).Last());
            var http = await read.Set<MemberActionOutput>().SingleAsync(o => o.Stage == "http");
            Assert.Equal("returned", http.State);
            Assert.Equal(pair.WriteId, http.ReservationId);
            Assert.Equal(new string('B', 64), http.Digest);
            Assert.Equal(2, await read.Set<MemberResponseWrite>().CountAsync(w => w.ConfirmedAt != null));

            async Task RejectPairAsync(string write, string output)
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(write));
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(output));
                var failure = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
                Assert.Equal("MemberActionHttpWrite", failure.ConstraintName);
            }
        });

    [SkippableFact]
    public Task MemberActionHttpOutputRequiresReceiverInvocationAndNeverConfirmsSkipOrUncertainty() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionHttpMigration);
            foreach (var state in new[] { "skipped", "uncertain" })
            {
                var route = await ActionTransfer.CreateAsync(db, state == "skipped" ? 'A' : 'B');
                var pair = new HttpOutput(route, Guid.NewGuid());
                await route.PublishAsync(db);
                await route.ProgressAsync(db, "publication", "invoked");
                var missing = await Assert.ThrowsAsync<PostgresException>(() => pair.ReserveAsync(db));
                Assert.Equal("MemberActionHttpWrite", missing.ConstraintName);
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Claim));
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("receiver")));
                await route.ProgressAsync(db, "receiver", "invoked");
                await pair.ReserveAsync(db, writeFirst: true);
                await route.ProgressAsync(db, "http", state);
                await RejectAsync(db, pair.Confirm, "MemberActionHttpReturn");
            }
            Assert.Equal(2, await db.Set<MemberResponseWrite>().CountAsync(w => w.ConfirmedAt == null));
            Assert.Equal(2, await db.Set<MemberResponseCoverage>().CountAsync(c => c.AttemptCount == 1));
        });
}
