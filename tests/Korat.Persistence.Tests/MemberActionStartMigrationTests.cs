using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string StartMigration = "20261226091700_AddMemberActionStarts";

    private static async Task RunActionRollbackScriptAsync(KoratDbContext db)
    {
        // The file joins each Down command to the history update. Executing
        // isolated operations via MigrateAsync cannot detect a missing delimiter.
        var script = db.GetService<IMigrator>().GenerateScript(ActionOutputMigration, EnrollmentMigration,
            MigrationsSqlGenerationOptions.NoTransactions);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(script);
        await transaction.CommitAsync();
    }

    [SkippableFact]
    public Task MemberActionStartUpgradeAndEmptyRollbackPreserveExistingApprovals() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(EnrollmentMigration);
            var existing = AddActivation(db, "existing");
            await db.SaveChangesAsync();
            var revision = await ChangeEnrollmentPolicyAsync(factory, existing.Activation.Id, "restricted");
            await CheckSchemaAsync(false);
            await db.Database.MigrateAsync(StartMigration);
            await CheckSchemaAsync(true);
            await db.Database.MigrateAsync(EnrollmentMigration);
            await CheckSchemaAsync(false);
            await db.Database.MigrateAsync(ActionOutputMigration);
            await RunActionRollbackScriptAsync(db);
            await CheckSchemaAsync(false);
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT to_regclass('"MemberActionOutputs"') IS NOT NULL AS "Value"
                """).SingleAsync());
            await db.Database.MigrateAsync(StartMigration);
            await CheckSchemaAsync(true);

            async Task CheckSchemaAsync(bool installed)
            {
                await using var read = factory.CreateDbContext();
                Assert.Equal(installed ? StartMigration : EnrollmentMigration,
                    (await read.Database.GetAppliedMigrationsAsync()).Last());
                Assert.Equal(installed, await read.Database.SqlQueryRaw<bool>("""
                    SELECT to_regclass('"MemberActionStarts"') IS NOT NULL AS "Value"
                    """).SingleAsync());
                Assert.False(await MemberActionStart.HasPendingForChangeAsync(read,
                    existing.Activation.Id, existing.Grant.Id, default));
                if (installed)
                {
                    Assert.False(read.Database.HasPendingModelChanges());
                    Assert.Empty(await read.Set<MemberActionStart>().ToListAsync());
                }
                var policy = await read.Set<MemberActionPolicyRecord>().SingleAsync();
                Assert.Equal(revision, policy.Revision);
                Assert.Equal(existing.Grant.Id, policy.GrantId);
                Assert.Equal("restricted", policy.Mode);
                Assert.Equal(revision, await read.Set<MemberActionDecisionReceipt>().Select(r => r.Revision).SingleAsync());
            }
        });

    [SkippableFact]
    public Task MemberActionStartRequiresOriginalExecutionAndSingleUseReservation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(StartMigration);
            var (first, policy) = await AddActionExecutionAsync(db, "first", 'A');
            var (other, otherPolicy) = await AddActionExecutionAsync(db, "other", 'B');
            var outcomes = new[] { "started", "skipped", "uncertain" };

            // Both foreign keys can match while the two histories belong to
            // different grants. Neither this nor a stale revision may start.
            await RejectInsertAsync(Start(1, execution: other));
            await RejectInsertAsync(Start(1, revision: otherPolicy.Revision));
            await RejectInsertAsync(Start(0));
            foreach (var outcome in outcomes)
                await RejectInsertAsync(Start(1, terminal: outcome));
            Assert.False(await db.Set<MemberActionStart>().AnyAsync());

            for (var i = 0; i < outcomes.Length; i++)
            {
                var start = Start(i + 1);
                db.Add(start);
                await db.SaveChangesAsync();
                Assert.True(await MemberActionStart.HasPendingForChangeAsync(db, first.ActivationId, first.GrantId, default));
                Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, other.ActivationId, other.GrantId, default));
                await RejectInsertAsync(Start(100), "IX_MemberActionStarts_ActivationId_GrantId");
                if (i == 0)
                {
                    // The same request number on an independent grant can
                    // reserve and finish while the original worker is held.
                    await using var sibling = factory.CreateDbContext();
                    var independent = Start(start.RequestId, execution: other, scope: otherPolicy);
                    sibling.Add(independent);
                    await sibling.SaveChangesAsync();
                    independent.State = "skipped";
                    independent.FinishedAt = Now;
                    await sibling.SaveChangesAsync();
                    Assert.True(await MemberActionStart.HasPendingForChangeAsync(sibling, first.ActivationId, first.GrantId, default));
                }
                foreach (var mutation in new[]
                {
                    """ "ReservationId" = gen_random_uuid() """,
                    """ "PolicyRevision" = gen_random_uuid() """,
                    """ "RequestId" = 101 """
                })
                    await RejectAsync(db, $"""
                        UPDATE "MemberActionStarts" SET "State" = 'started', "FinishedAt" = "ReservedAt",
                            {mutation} WHERE "FinishedAt" IS NULL
                        """, "MemberActionStartTransition");
                await RejectAsync(db, """
                    UPDATE "MemberActionStarts" SET "State" = 'started', "FinishedAt" = "ReservedAt" - interval '1 second'
                    WHERE "FinishedAt" IS NULL
                    """, "MemberActionStartState");

                start.State = outcomes[i];
                start.FinishedAt = Now.AddSeconds(1);
                await db.SaveChangesAsync();
                Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, first.ActivationId, first.GrantId, default));
                await RejectAsync(db, $"""
                    UPDATE "MemberActionStarts" SET "State" = 'pending', "FinishedAt" = NULL
                    WHERE "AttemptId" = '{start.AttemptId}'
                    """, "MemberActionStartTransition");
                // Check each identity alone, after the partial unique slot has cleared.
                await RejectInsertAsync(Start(100, attempt: start.AttemptId), "PK_MemberActionStarts");
                await RejectInsertAsync(Start(100, reservation: start.ReservationId), "IX_MemberActionStarts_ReservationId");
                await RejectInsertAsync(Start(start.RequestId), "IX_MemberActionStarts_SessionId_RequestId");
            }

            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberHttpExecutions" SET "ConfirmedAt" = {Now.AddMinutes(1)}
                WHERE "SessionId" = {first.SessionId} AND "ExecutionId" = {first.ExecutionId}
                """));
            await RejectInsertAsync(Start(100));
            await RejectAsync(db, """DELETE FROM "MemberActionStarts" """, "MemberActionStartTransition");
            await RejectAsync(db, """TRUNCATE "MemberActionStarts" """, "MemberActionStartTransition");
            var rollback = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(EnrollmentMigration));
            Assert.Equal("MemberActionStartHistory", rollback.ConstraintName);
            await using var check = factory.CreateDbContext();
            Assert.Equal(StartMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            // The output table is empty. If the next step refuses, the same
            // transaction must preserve its table and history entry as well.
            await check.Database.MigrateAsync(ActionOutputMigration);
            var refusal = await Assert.ThrowsAsync<PostgresException>(() => RunActionRollbackScriptAsync(check));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refusal.SqlState);
            Assert.Equal("MemberActionStartHistory", refusal.ConstraintName);
            Assert.Equal(ActionOutputMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            // The older output table predates the Stage column.
            Assert.False(await check.Set<MemberActionOutput>().AnyAsync());
            Assert.Equal(outcomes, await check.Set<MemberActionStart>().Where(a => a.ActivationId == first.ActivationId)
                .OrderBy(a => a.RequestId)
                .Select(a => a.State).ToArrayAsync());
            Assert.Equal("skipped", await check.Set<MemberActionStart>().Where(a => a.ActivationId == other.ActivationId)
                .Select(a => a.State).SingleAsync());

            MemberActionStart Start(long request, Guid? attempt = null, Guid? reservation = null,
                MemberHttpExecution? execution = null, Guid? revision = null, string? terminal = null,
                MemberActionPolicyRecord? scope = null)
            {
                scope ??= policy;
                execution ??= first;
                return new()
                {
                    AttemptId = attempt ?? Guid.NewGuid(), ReservationId = reservation ?? Guid.NewGuid(),
                    ActivationId = scope.ActivationId, ActivationVersion = scope.ActivationVersion,
                    OrganizationId = scope.OrganizationId, GrantId = scope.GrantId, PolicyRevision = revision ?? scope.Revision,
                    SessionId = execution.SessionId, ExecutionId = execution.ExecutionId,
                    RequestId = request, ReservedAt = Now, State = terminal ?? "pending",
                    FinishedAt = terminal is null ? null : Now
                };
            }

            async Task RejectInsertAsync(MemberActionStart start, string? unique = null)
            {
                await using var writer = factory.CreateDbContext();
                writer.Add(start);
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => writer.SaveChangesAsync());
                var error = Assert.IsType<PostgresException>(failure.InnerException);
                Assert.Equal(unique is null ? PostgresErrorCodes.CheckViolation : PostgresErrorCodes.UniqueViolation,
                    error.SqlState);
                if (unique is not null) Assert.Equal(unique, error.ConstraintName);
            }
        });

    private static async Task<(MemberHttpExecution, MemberActionPolicyRecord)> AddActionExecutionAsync(
        KoratDbContext db, string service, char digit, Guid? receiver = null, Guid? organizationId = null)
    {
        var request = await ApproveRestrictedAsync(db, service, organizationId);
        return await AddActionExecutionAsync(db, request, digit, receiver);
    }

    private static async Task<(MemberHttpExecution, MemberActionPolicyRecord)> AddActionExecutionAsync(
        KoratDbContext db, MemberServiceRequest request, char digit, Guid? receiver)
    {
        var activation = Activation(request);
        var grant = GrantRow(request, activation);
        var policy = EnrollmentPolicy(request, activation, grant, "restricted", new byte[4]);
        var handle = HandleIntent(activation, digit);
        var backend = BackendIntent(handle.Handle, SessionId.New().Value);
        var receipt = new MemberSessionReceipt { SessionId = backend.SessionId, HttpExecutionCount = 0 };
        var execution = new MemberHttpExecution
        {
            SessionId = backend.SessionId, ExecutionId = Guid.NewGuid(), Handle = handle.Handle,
            ConnectionId = "cagg-" + handle.Handle, OrganizationId = request.OrganizationId,
            AccountId = activation.AccountId, ConsumerId = grant.ConsumerId, ActivationId = activation.Id,
            ActivationVersion = activation.Version, GrantId = grant.Id, SpaceId = grant.SpaceId,
            ServerId = grant.McpServerId, Transport = backend.Transport, ExecutionBinding = backend.ExecutionBinding,
            DefinitionDigest = backend.DefinitionDigest, ReservedAt = Now
        };
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        db.AddRange(Receipt(request, activation.ConsentRevision), activation, grant);
        await db.SaveChangesAsync();
        if (receiver is { } id)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({handle.Handle}, 0);
                INSERT INTO "MemberReceiverStops" ("Handle", "ReceiverId") VALUES ({handle.Handle}, {id});
                INSERT INTO "MemberConsumerRegistrations" ("Handle", "ReceiverId", "ConsumerId", "Closed")
                    VALUES ({handle.Handle}, {id}, {handle.ConsumerId}, false);
                INSERT INTO "MemberTransferCoverages" ("Handle", "ReceiverId", "AttemptCount")
                    VALUES ({handle.Handle}, {id}, 0);
                """);
        }
        db.AddRange(policy, handle, backend, receipt);
        await db.SaveChangesAsync();
        if (receiver.HasValue)
            Assert.Equal(1, await db.Set<MemberReceiverStop>().Where(s => s.Handle == handle.Handle)
                .ExecuteUpdateAsync(q => q.SetProperty(s => s.StartedAt, Now)));
        receipt.HttpExecutionCount = 1;
        db.Add(execution);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (execution, policy);
    }
}
