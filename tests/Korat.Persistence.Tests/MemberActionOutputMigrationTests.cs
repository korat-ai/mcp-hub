using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ActionOutputMigration = "20261226103000_AddMemberActionOutputs";

    [SkippableFact]
    public Task MemberActionOutputUpgradeAndEmptyRollbackPreserveStartHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(StartMigration);
            var (execution, policy) = await AddActionExecutionAsync(db, "output-prefix", 'A');
            var start = await AddOutputStartAsync(db, execution, policy, 1, "pending");

            await CheckPrefixAsync(false, true);
            start.State = "started";
            start.FinishedAt = Now;
            await db.SaveChangesAsync();
            await CheckPrefixAsync(false, false);
            await db.Database.MigrateAsync(ActionOutputMigration);
            await CheckPrefixAsync(true, false);

            // An unexpectedly absent table at the current migration must not
            // permit an edit or removal, even if there is no output history.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "MemberActionOutputs" RENAME TO "HiddenActionOutputs"
                """);
            await using (var check = factory.CreateDbContext())
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => MemberActionStart.HasPendingForChangeAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                await Assert.ThrowsAsync<InvalidDataException>(() => MemberActionStart.HasOutstandingForRemovalAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                await Assert.ThrowsAsync<PostgresException>(() => MemberActionStart.HasPendingAsync(
                    check, policy.ActivationId, policy.GrantId, default));
            }
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "HiddenActionOutputs" RENAME TO "MemberActionOutputs"
                """);
            await db.Database.MigrateAsync(StartMigration);
            await CheckPrefixAsync(false, false);
            await db.Database.MigrateAsync(ActionOutputMigration);
            await CheckPrefixAsync(true, false);

            async Task CheckPrefixAsync(bool installed, bool pending)
            {
                await using var check = factory.CreateDbContext();
                Assert.Equal(installed ? ActionOutputMigration : StartMigration,
                    (await check.Database.GetAppliedMigrationsAsync()).Last());
                Assert.Equal(installed, await check.Database.SqlQueryRaw<bool>("""
                    SELECT to_regclass('"MemberActionOutputs"') IS NOT NULL AS "Value"
                    """).SingleAsync());
                Assert.Equal(pending, await MemberActionStart.HasPendingForChangeAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                Assert.Equal(pending, await MemberActionStart.HasOutstandingForRemovalAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                Assert.Equal(start.State, await check.Set<MemberActionStart>().Select(s => s.State).SingleAsync());
                if (installed)
                {
                    Assert.False(check.Database.HasPendingModelChanges());
                    Assert.Equal(pending, await MemberActionStart.HasPendingAsync(
                        check, policy.ActivationId, policy.GrantId, default));
                    Assert.False(await check.Set<MemberActionOutput>().AnyAsync());
                }
            }
        });

    [SkippableFact]
    public Task MemberActionOutputBindsStartedAttemptAndPreservesInvocationHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionTransferMigration);
            var (first, policy) = await AddActionExecutionAsync(db, "output-first", 'A');
            var (other, otherPolicy) = await AddActionExecutionAsync(db, "output-other", 'B');
            var start = await AddOutputStartAsync(db, first, policy, 1);
            var second = await AddOutputStartAsync(db, first, policy, 2);
            var third = await AddOutputStartAsync(db, first, policy, 3);
            var unrelated = await AddOutputStartAsync(db, other, otherPolicy, 1);
            var skipped = await AddOutputStartAsync(db, first, policy, 4, "skipped");
            var uncertain = await AddOutputStartAsync(db, first, policy, 5, "uncertain");
            var pending = await AddOutputStartAsync(db, first, policy, 6, "pending");
            await RejectInsertAsync(Output(pending), "MemberActionOutputTransition");
            pending.State = "skipped";
            pending.FinishedAt = Now;
            await db.SaveChangesAsync();

            await RejectInsertAsync(Output(skipped), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(uncertain), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start, activationId: unrelated.ActivationId), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start, grantId: unrelated.GrantId), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start, reservedAt: Now.AddSeconds(-1)), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start, attempt: Guid.NewGuid()), "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start, digest: new string('a', 64)), "MemberActionOutputIdentity");
            foreach (var state in new[] { "skipped", "uncertain", "invoked", "returned" })
                await RejectInsertAsync(Output(start, state: state), "MemberActionOutputTransition");

            var output = Output(start);
            db.Add(output);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(true, true);
            await RejectInsertAsync(Output(second), "IX_MemberActionOutputs_PendingPair", unique: true);
            var independent = Output(unrelated);
            db.Add(independent);
            await db.SaveChangesAsync();
            independent.State = "skipped";
            independent.FinishedAt = Now;
            await db.SaveChangesAsync();
            await AssertHoldsAsync(true, true);

            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'returned', "InvokedAt" = "ReservedAt",
                    "FinishedAt" = "ReservedAt" WHERE "AttemptId" = '{output.AttemptId}'
                """, "MemberActionOutputTransition");
            foreach (var mutation in new[]
            {
                """ "ReservationId" = gen_random_uuid() """,
                """ "Digest" = repeat('B', 64) """,
                """ "ReservedAt" = "ReservedAt" - interval '1 second' """
            })
                await RejectAsync(db, $"""
                    UPDATE "MemberActionOutputs" SET "State" = 'invoked', "InvokedAt" = "ReservedAt",
                        {mutation} WHERE "AttemptId" = '{output.AttemptId}'
                    """, "MemberActionOutputTransition");
            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'invoked', "InvokedAt" = "ReservedAt" - interval '1 second'
                WHERE "AttemptId" = '{output.AttemptId}'
                """, "MemberActionOutputState");

            output.State = "invoked";
            output.InvokedAt = Now.AddSeconds(1);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(false, true);
            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'returned', "InvokedAt" = "ReservedAt",
                    "FinishedAt" = "InvokedAt" WHERE "AttemptId" = '{output.AttemptId}'
                """, "MemberActionOutputTransition");
            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'skipped', "InvokedAt" = NULL,
                    "FinishedAt" = "ReservedAt" WHERE "AttemptId" = '{output.AttemptId}'
                """, "MemberActionOutputTransition");

            output.State = "returned";
            output.FinishedAt = Now.AddSeconds(2);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(false, false);
            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'pending', "InvokedAt" = NULL, "FinishedAt" = NULL
                WHERE "AttemptId" = '{output.AttemptId}'
                """, "MemberActionOutputTransition");
            await RejectInsertAsync(Output(start), "PK_MemberActionOutputs", unique: true);
            await RejectInsertAsync(Output(second, reservation: output.ReservationId),
                "IX_MemberActionOutputs_ReservationId", unique: true);

            var skip = Output(second);
            db.Add(skip);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(true, true);
            skip.State = "skipped";
            skip.FinishedAt = Now.AddSeconds(1);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(false, false);

            var unknown = Output(third);
            db.Add(unknown);
            await db.SaveChangesAsync();
            await AssertHoldsAsync(true, true);
            unknown.State = "uncertain";
            await db.SaveChangesAsync();
            await AssertHoldsAsync(false, true);
            await RejectAsync(db, $"""
                UPDATE "MemberActionOutputs" SET "State" = 'invoked', "InvokedAt" = "ReservedAt"
                WHERE "AttemptId" = '{unknown.AttemptId}'
                """, "MemberActionOutputTransition");
            await RejectAsync(db, """DELETE FROM "MemberActionOutputs" """, "MemberActionOutputTransition");
            await RejectAsync(db, """TRUNCATE "MemberActionOutputs" """, "MemberActionOutputTransition");
            await db.Database.MigrateAsync(ActionOutputMigration);
            var rollback = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(StartMigration));
            Assert.Equal("MemberActionOutputHistory", rollback.ConstraintName);
            await using var read = factory.CreateDbContext();
            Assert.Equal(ActionOutputMigration, (await read.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(new[] { "returned", "skipped", "uncertain" },
                await read.Set<MemberActionOutput>().Where(o => o.ActivationId == policy.ActivationId)
                    .OrderBy(o => o.State).Select(o => o.State).ToArrayAsync());
            Assert.Equal(4, await read.Set<MemberActionOutput>().CountAsync());

            async Task AssertHoldsAsync(bool edits, bool removal)
            {
                await using var check = factory.CreateDbContext();
                Assert.Equal(edits, await MemberActionStart.HasPendingAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                Assert.Equal(edits, await MemberActionStart.HasPendingForChangeAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                Assert.Equal(removal, await MemberActionStart.HasOutstandingForRemovalAsync(
                    check, policy.ActivationId, policy.GrantId, default));
                Assert.False(await MemberActionStart.HasPendingForChangeAsync(
                    check, otherPolicy.ActivationId, otherPolicy.GrantId, default));
                Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(
                    check, otherPolicy.ActivationId, otherPolicy.GrantId, default));
            }

            async Task RejectInsertAsync(MemberActionOutput candidate, string constraint, bool unique = false)
            {
                await using var writer = factory.CreateDbContext();
                writer.Add(candidate);
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => writer.SaveChangesAsync());
                var error = Assert.IsType<PostgresException>(failure.InnerException);
                Assert.Equal(unique ? PostgresErrorCodes.UniqueViolation : PostgresErrorCodes.CheckViolation,
                    error.SqlState);
                Assert.Equal(constraint, error.ConstraintName);
            }

            static MemberActionOutput Output(MemberActionStart start, Guid? activationId = null,
                string? grantId = null, DateTimeOffset? reservedAt = null, Guid? attempt = null,
                Guid? reservation = null, string? digest = null, string state = "pending")
            {
                return new()
                {
                    AttemptId = attempt ?? start.AttemptId,
                    ReservationId = reservation ?? Guid.NewGuid(),
                    ActivationId = activationId ?? start.ActivationId,
                    GrantId = grantId ?? start.GrantId,
                    Digest = digest ?? new string('A', 64),
                    ReservedAt = reservedAt ?? Now,
                    State = state,
                    InvokedAt = state is "invoked" or "returned" ? Now : null,
                    FinishedAt = state is "skipped" or "returned" ? Now : null
                };
            }
        });

    private static async Task<MemberActionStart> AddOutputStartAsync(KoratDbContext db, MemberHttpExecution execution,
        MemberActionPolicyRecord policy, long request, string state = "started")
    {
        var start = new MemberActionStart
        {
            AttemptId = Guid.NewGuid(), ReservationId = Guid.NewGuid(), ActivationId = policy.ActivationId,
            ActivationVersion = policy.ActivationVersion, GrantId = policy.GrantId,
            OrganizationId = policy.OrganizationId, PolicyRevision = policy.Revision,
            SessionId = execution.SessionId, ExecutionId = execution.ExecutionId,
            RequestId = request, ReservedAt = Now
        };
        db.Add(start);
        await db.SaveChangesAsync();
        if (state != "pending")
        {
            start.State = state;
            start.FinishedAt = Now;
            await db.SaveChangesAsync();
        }
        return start;
    }
}
