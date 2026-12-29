using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string BeforeActionCapacity = "20261227134743_AddEncryptedConnections";
    private const string WithActionCapacity = "20261229184422_AddMemberActionStartCapacity";

    [SkippableFact]
    public Task MemberActionCapacitySeedsRetainedStartsAndPreservesPriorGrant() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(BeforeActionCapacity);
            var (execution, policy) = await AddActionExecutionAsync(db, "existing", 'A');
            var org = policy.OrganizationId;
            await AddOutputStartAsync(db, execution, policy, 1);
            await AddOutputStartAsync(db, execution, policy, 2, "skipped");
            await AddOutputStartAsync(db, execution, policy, 3, "uncertain");
            var pending = await AddOutputStartAsync(db, execution, policy, 4, "pending");
            var (other, otherPolicy) = await AddActionExecutionAsync(db, "peer", 'B');
            await AddOutputStartAsync(db, other, otherPolicy, 1);

            await db.Database.MigrateAsync();
            await AssertCapacityAsync(db, org, 4, null);
            await AssertCapacityAsync(db, other.OrganizationId, 1, null);
            // Lowering a ceiling below the retained total never truncates history.
            await SetStartCeilingAsync(db, org, 2);
            pending.State = "skipped";
            pending.FinishedAt = Now;
            await db.SaveChangesAsync();
            await AssertCapacityAsync(db, org, 4, 2);
            await AssertStartFailureAsync(factory, execution, policy, 5);
            await AssertStartFailureAsync(factory, execution, policy, 1, duplicate: true);

            var original = await db.Set<MemberActivation>().SingleAsync(a => a.Id == execution.ActivationId);
            Revoke(original, await db.Grants.SingleAsync(g => g.Id == execution.GrantId));
            original.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            var (fresh, approved) = await AddActionExecutionAsync(db, "replacement", 'C', organizationId: org);
            Assert.NotEqual(execution.GrantId, fresh.GrantId);
            await AssertStartFailureAsync(factory, fresh, approved, 1);
            await SetStartCeilingAsync(db, org, 5);
            await AddOutputStartAsync(db, fresh, approved, 1);
            await AssertStartFailureAsync(factory, fresh, approved, 2);
            await AssertCapacityAsync(db, org, 5, 5);
            await AssertCapacityAsync(db, other.OrganizationId, 1, null);
            Assert.Equal(new[] { "started", "skipped", "uncertain", "skipped" },
                await db.Set<MemberActionStart>().Where(s => s.GrantId == execution.GrantId)
                    .OrderBy(s => s.RequestId).Select(s => s.State).ToArrayAsync());
        });

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberActionCapacityOrdersTwoGrantsWithoutDelayingAnotherOrganization(bool commit) =>
        WithPostgresAsync(async factory =>
        {
            await using var setup = factory.CreateDbContext();
            await setup.Database.MigrateAsync();
            var (one, a) = await AddActionExecutionAsync(setup, "one", 'A');
            var org = a.OrganizationId;
            var (two, b) = await AddActionExecutionAsync(setup, "two", 'B', organizationId: org);
            var (peer, other) = await AddActionExecutionAsync(setup, "peer", 'C');
            Assert.NotEqual(one.ActivationId, two.ActivationId);
            Assert.NotEqual(one.GrantId, two.GrantId);
            await SetStartCeilingAsync(setup, org, 1);
            await SetStartCeilingAsync(setup, other.OrganizationId, 1);

            await using var first = factory.CreateDbContext();
            await using var second = factory.CreateDbContext();
            await using var tx = await first.Database.BeginTransactionAsync();
            await AddOutputStartAsync(first, one, a, 1, "pending");
            var waiting = AddOutputStartAsync(second, two, b, 1, "pending");
            await AssertBlockedAsync(first, waiting);
            try
            {
                // Another organization commits on a third connection while one
                // grant holds the final slot and another is waiting on it.
                await using var independent = factory.CreateDbContext();
                await using var peerTx = await independent.Database.BeginTransactionAsync();
                await independent.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'");
                await AddOutputStartAsync(independent, peer, other, 1);
                await peerTx.CommitAsync();
                await AssertCapacityAsync(setup, other.OrganizationId, 1, 1);
                Assert.False(waiting.IsCompleted);
                if (commit) await tx.CommitAsync();
                else await tx.RollbackAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                await ((Task)waiting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }

            if (commit) await AssertExhaustedAsync(waiting);
            else Assert.Equal(two.GrantId, (await waiting).GrantId);
            await AssertCapacityAsync(setup, org, 1, 1);
            Assert.Equal(commit ? one.GrantId : two.GrantId, await setup.Set<MemberActionStart>()
                .Where(s => s.OrganizationId == org).Select(s => s.GrantId).SingleAsync());
        });

    [SkippableFact]
    public Task MemberActionCapacityKeepsPriorRepliesAndRejectsUnsafeRollback() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (unused, inactive) = await AddActionExecutionAsync(db, "zero", 'D');
            await SetStartCeilingAsync(db, inactive.OrganizationId, 0);
            await AssertStartFailureAsync(factory, unused, inactive, 1);
            await AssertCapacityAsync(db, inactive.OrganizationId, 0, 0);
            await AssertRefusedAsync();

            // Replay the earlier migrator's Down commands in order, preserving
            // their statement boundaries. It knows nothing of the new ceiling.
            // Even an empty ledger must keep its charging trigger.
            await using (var oldWriter = factory.CreateDbContext())
            await using (var tx = await oldWriter.Database.BeginTransactionAsync())
            {
                var migrations = oldWriter.GetService<IMigrationsAssembly>();
                var generator = oldWriter.GetService<IMigrationsSqlGenerator>();
                var earlier = oldWriter.Database.GetMigrations().TakeWhile(id => id != WithActionCapacity)
                    .Reverse().TakeWhile(id => id != EnrollmentMigration).ToArray();
                Assert.Equal(BeforeActionCapacity, earlier.First());
                Assert.Equal(StartMigration, earlier.Last());
                var error = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    foreach (var id in earlier)
                    {
                        var migration = migrations.CreateMigration(migrations.Migrations[id], oldWriter.Database.ProviderName!);
                        foreach (var command in generator.Generate(migration.DownOperations))
                            await oldWriter.Database.ExecuteSqlRawAsync(command.CommandText);
                    }
                });
                Assert.Equal(PostgresErrorCodes.DependentObjectsStillExist, error.SqlState);
                Assert.Contains("MemberActionStarts", error.MessageText);
                await tx.RollbackAsync();
            }
            await AssertStartFailureAsync(factory, unused, inactive, 2);

            var http = await ReserveCombinedHttpOutputAsync(db);
            var org = http.Route.Start.OrganizationId;
            await SetStartCeilingAsync(db, org, 1);
            await AssertRefusedAsync();
            await http.Route.ProgressAsync(db, "http", "invoked");
            await http.Route.ProgressAsync(db, "http", "returned");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(http.Confirm));
            await AssertCapacityAsync(db, org, 1, 1);
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(db,
                http.Route.Start.ActivationId, http.Route.Start.GrantId, default));

            foreach (var edit in new[]
            {
                """UPDATE "MemberActionStartCapacity" SET "RecordedStarts" = 0""",
                """UPDATE "MemberActionStartCapacity" SET "MaximumStarts" = NULL""",
                """UPDATE "MemberActionStartCapacity" SET "OrganizationId" = gen_random_uuid()""",
                """DELETE FROM "MemberActionStartCapacity" """,
                """TRUNCATE "MemberActionStartCapacity" """
            })
                await RejectAsync(db, edit, "MemberActionCapacityHistory");
            await AssertCapacityAsync(db, org, 1, 1);
            await AssertCapacityAsync(db, inactive.OrganizationId, 0, 0);

            async Task AssertRefusedAsync()
            {
                await using var rollback = factory.CreateDbContext();
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    rollback.Database.MigrateAsync(BeforeActionCapacity));
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("MemberActionCapacityHistory", error.ConstraintName);
                // EF commits each completed Down separately. The publisher column can
                // already be gone, but the configured ceiling must stop this step.
                var retained = db.Database.GetMigrations().TakeWhile(id => id != WithActionCapacity)
                    .Append(WithActionCapacity);
                Assert.Equal(retained, await db.Database.GetAppliedMigrationsAsync());

                await db.Database.MigrateAsync();
                Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
            }
        });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberActionCapacityOrdersFirstLimitBeforeRollback(bool commit) =>
        WithPostgresAsync(async factory =>
        {
            await using var writer = factory.CreateDbContext();
            await writer.Database.MigrateAsync();
            var (execution, policy) = await AddActionExecutionAsync(writer, "first-limit", 'F');
            var org = policy.OrganizationId;
            await using var rollback = factory.CreateDbContext();
            await using var setting = await writer.Database.BeginTransactionAsync();
            await SetStartCeilingAsync(writer, org, 0);
            var change = rollback.Database.MigrateAsync(BeforeActionCapacity);
            await AssertBlockedAsync(writer, change);
            if (commit)
            {
                await setting.CommitAsync();
                var error = await Assert.ThrowsAsync<PostgresException>(() => change);
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("MemberActionCapacityHistory", error.ConstraintName);
                await AssertCapacityAsync(writer, org, 0, 0);
                await AssertStartFailureAsync(factory, execution, policy, 1);
            }
            else
            {
                await setting.RollbackAsync();
                await change;
                await AssertAtOwnerSettingsAsync(writer);
                await writer.Database.MigrateAsync();
                await AddOutputStartAsync(writer, execution, policy, 1);
                await AssertCapacityAsync(writer, org, 1, null);
            }
        });

    [SkippableFact]
    public Task MemberActionCapacityIncludesWritersAroundUpgradeAndRejectsStaleSnapshots() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(BeforeActionCapacity);
            var (execution, policy) = await AddActionExecutionAsync(db, "existing", 'A');
            var org = policy.OrganizationId;
            var script = db.GetService<IMigrator>().GenerateScript(BeforeActionCapacity, WithActionCapacity,
                MigrationsSqlGenerationOptions.NoTransactions);
            await using var earlier = factory.CreateDbContext();
            await using (var snapshot = await earlier.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
            {
                Assert.False(await earlier.Set<MemberActionStart>().AnyAsync());
                await AddOutputStartAsync(db, execution, policy, 1);
                await RejectAsync(earlier, script, "MemberActionCapacitySnapshot");
                await snapshot.RollbackAsync();
            }
            await AssertAtOwnerSettingsAsync(db);

            // Keep the same physical connection open on both sides of the migration.
            await db.Database.OpenConnectionAsync();
            await using var migrator = factory.CreateDbContext();
            await using (var writing = await db.Database.BeginTransactionAsync())
            {
                await AddOutputStartAsync(db, execution, policy, 2);
                var upgrade = migrator.Database.MigrateAsync();
                await AssertBlockedAsync(db, upgrade);
                await writing.CommitAsync();
                await upgrade;
            }
            await AssertCapacityAsync(db, org, 2, null);
            var pending = await AddOutputStartAsync(db, execution, policy, 3, "pending");
            Assert.Equal(0, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberActionStarts"
                SELECT * FROM "MemberActionStarts" WHERE "AttemptId" = {pending.AttemptId}
                ON CONFLICT DO NOTHING
                """));
            await AssertCapacityAsync(db, org, 3, null);

            // No configured limit exists yet. Remove only the rebuildable
            // counter, append on the prior schema, and rebuild from history.
            await migrator.Database.MigrateAsync(BeforeActionCapacity);
            await AssertAtOwnerSettingsAsync(db);
            pending.State = "uncertain";
            pending.FinishedAt = Now;
            await db.SaveChangesAsync();
            await AddOutputStartAsync(db, execution, policy, 4);
            await migrator.Database.MigrateAsync();
            await AssertCapacityAsync(db, org, 4, null);
            var down = db.GetService<IMigrator>().GenerateScript(WithActionCapacity, BeforeActionCapacity,
                MigrationsSqlGenerationOptions.NoTransactions);
            await using (var stale = await earlier.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
            {
                Assert.Empty(await earlier.Database.SqlQueryRaw<long>("""
                    SELECT "MaximumStarts" AS "Value" FROM "MemberActionStartCapacity" WHERE "MaximumStarts" IS NOT NULL
                    """).ToArrayAsync());
                await SetStartCeilingAsync(db, org, 4);
                await RejectAsync(earlier, down, "MemberActionCapacityHistory");
                await stale.RollbackAsync();
            }
            await AssertCapacityAsync(db, org, 4, 4);
            await AssertStartFailureAsync(factory, execution, policy, 5);
        });

    private static async Task AssertAtOwnerSettingsAsync(KoratDbContext db)
    {
        var ids = db.Database.GetMigrations().TakeWhile(id => id != BeforeActionCapacity).Append(BeforeActionCapacity);
        Assert.Equal(ids, await db.Database.GetAppliedMigrationsAsync());
        Assert.True(await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberActionStartCapacity"') IS NULL AS "Value"
            """).SingleAsync());
    }

    private static async Task SetStartCeilingAsync(KoratDbContext db, Guid organization, long maximum) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberActionStartCapacity" ("OrganizationId", "MaximumStarts")
            VALUES ({organization}, {maximum})
            ON CONFLICT ("OrganizationId") DO UPDATE SET "MaximumStarts" = EXCLUDED."MaximumStarts"
            """));

    private static async Task AssertCapacityAsync(KoratDbContext db, Guid organization, long expected, long? maximum)
    {
        Assert.Equal(expected, await db.Set<MemberActionStart>().LongCountAsync(s => s.OrganizationId == organization));
        Assert.Equal(expected, await db.Database.SqlQuery<long>($"""
            SELECT "RecordedStarts" AS "Value" FROM "MemberActionStartTotals" WHERE "OrganizationId" = {organization}
            """).SingleOrDefaultAsync());
        Assert.Equal(expected, await db.Database.SqlQuery<long>($"""
            SELECT "RecordedStarts" AS "Value" FROM "MemberActionStartCapacity" WHERE "OrganizationId" = {organization}
            """).SingleAsync());
        Assert.Equal(maximum, await db.Database.SqlQuery<long?>($"""
            SELECT "MaximumStarts" AS "Value" FROM "MemberActionStartCapacity" WHERE "OrganizationId" = {organization}
            """).SingleAsync());
    }

    private static async Task AssertStartFailureAsync(Factory factory, MemberHttpExecution execution,
        MemberActionPolicyRecord policy, long request, bool duplicate = false)
    {
        await using var writer = factory.CreateDbContext();
        var reserve = AddOutputStartAsync(writer, execution, policy, request, "pending");
        if (duplicate)
        {
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => reserve);
            var error = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            Assert.Equal("IX_MemberActionStarts_SessionId_RequestId", error.ConstraintName);
        }
        else await AssertExhaustedAsync(reserve);
    }

    private static async Task AssertExhaustedAsync(Task reserve)
    {
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => reserve);
        var error = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("MemberActionStartCapacityExceeded", error.ConstraintName);
    }
}
