using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberCombinedRefusedRollbackKeepsOwnerDecisionsAndOriginalActionIdentities() =>
        WithPostgresAsync(async factory =>
        {
            await using var prior = factory.CreateDbContext();
            await prior.Database.MigrateAsync(ActionMigration);
            var existing = AddActivation(prior, "prior");
            await prior.SaveChangesAsync();
            var activation = existing.Activation.Id;
            var narrowed = await ChangeEnrollmentPolicyAsync(factory, activation, "restricted");
            var oldDecision = await prior.Set<MemberActionDecisionReceipt>().AsNoTracking().SingleAsync();

            Assert.Equal(narrowed, oldDecision.Revision);
            await prior.Database.MigrateAsync(ActionTransferMigration);
            await prior.Database.OpenConnectionAsync();
            var sent = await ActionTransfer.CreateAsync(prior, 'A');
            await sent.PublishAsync(prior);
            await sent.ProgressAsync(prior, "publication", "skipped");
            Assert.Equal(1, await prior.Database.ExecuteSqlRawAsync(sent.Finish(true)));
            var settled = await prior.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync();
            Assert.NotNull(settled.ActionFinishId);
            var publication = await prior.Set<MemberActionOutput>().AsNoTracking().SingleAsync();
            await RejectRepeatedRequestAsync();
            var ordinary = new HttpOutput(sent, Guid.NewGuid());
            Assert.Equal(1, await prior.Database.ExecuteSqlRawAsync(ordinary.Write));

            await using var current = factory.CreateDbContext();
            // The later rollback has its own check of access dates.
            await current.Database.MigrateAsync(BeforeLastingAccess);
            var restored = await ChangeEnrollmentPolicyAsync(factory, activation, "serviceWide");
            var newDecision = await current.Set<MemberActionDecisionReceipt>().AsNoTracking()
                .SingleAsync(r => r.Revision == restored);
            Assert.Equal(narrowed, newDecision.PreviousRevision);

            var http = await ReserveCombinedHttpOutputAsync(current);
            // Complete the older write on its original connection while the
            // new action is still pending. Neither can confirm the other.
            Assert.Equal(1, await prior.Database.ExecuteSqlRawAsync(ordinary.Confirm));
            var start = http.Route.Start;
            await SetInventoryLifetimeAsync(current,
                await current.Set<MemberActivation>().SingleAsync(a => a.Id == start.ActivationId));
            var waiting = new ActionInventory(start.GrantId, Starts: 1, StartedStarts: 1,
                Outputs: 2, ReturnedOutputs: 1, PendingOutputs: 1, OpenHttp: 1, OldestOpenOutputAt: Now,
                EditHeld: true, RemovalHeld: true, OpenStages: [new("http", "pending", 1, Now)],
                HttpUnconfirmed: 1, OldestUnconfirmedHttpAt: Now);
            await AssertActionInventoryAsync(current, start.OrganizationId, start.ActivationId, waiting);

            // EF can first remove the rebuildable, unconfigured counter. The
            // owner step must still refuse before reaching the HTTP history guard.
            await InsertCombinedRowsAsync(prior, "owner-server", "owner-session");
            Assert.Equal(1, await current.Set<McpServerRecord>().Where(s => s.Id == "owner-server")
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.EncryptedOnly, true)));
            Assert.Equal(1, await current.Set<SessionRecord>().Where(s => s.Id == "owner-session")
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.Encrypted, true)));
            await using (var downgrade = factory.CreateDbContext())
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    downgrade.Database.MigrateAsync(ActionTransferMigration));
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("EncryptedConnectionHistory", error.ConstraintName);
            }

            await using var read = factory.CreateDbContext();
            await AssertAtOwnerSettingsAsync(read);
            Assert.True(await read.Set<McpServerRecord>().Where(s => s.Id == "owner-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.True(await read.Set<SessionRecord>().Where(s => s.Id == "owner-session")
                .Select(s => s.Encrypted).SingleAsync());
            var policy = await read.Set<MemberActionPolicyRecord>().SingleAsync(p => p.ActivationId == activation);
            Assert.Equal(("serviceWide", restored), (policy.Mode, policy.Revision));
            var decisions = await read.Set<MemberActionDecisionReceipt>().Where(r => r.ActivationId == activation)
                .ToDictionaryAsync(r => r.OperationId);
            Assert.Equal(2, decisions.Count);
            Assert.Equivalent(oldDecision, decisions[oldDecision.OperationId], strict: true);
            Assert.Equivalent(newDecision, decisions[newDecision.OperationId], strict: true);
            Assert.Equivalent(sent.Start, await read.Set<MemberActionStart>().SingleAsync(a =>
                a.AttemptId == sent.Start.AttemptId), strict: true);
            Assert.Equivalent(publication, await read.Set<MemberActionOutput>().SingleAsync(o =>
                o.AttemptId == sent.Start.AttemptId), strict: true);
            Assert.Equivalent(settled, await read.Set<MemberTransferAttempt>().SingleAsync(), strict: true);
            Assert.Equal(Now, await read.Set<MemberResponseWrite>()
                .Where(w => w.Handle == sent.Handle && w.AttemptId == ordinary.WriteId)
                .Select(w => w.ConfirmedAt).SingleAsync());
            await AssertActionInventoryAsync(read, start.OrganizationId, start.ActivationId, waiting);
            await RejectAsync(read, http.Confirm, "MemberActionHttpReturn");

            await RejectRepeatedRequestAsync();

            // Only the original HTTP return can unlock its own confirmation.
            await http.Route.ProgressAsync(current, "http", "invoked");
            await http.Route.ProgressAsync(current, "http", "returned");
            Assert.Equal(1, await current.Database.ExecuteSqlRawAsync(http.Confirm));
            await AssertActionInventoryAsync(read, start.OrganizationId, start.ActivationId,
                new(start.GrantId, Starts: 1, StartedStarts: 1, Outputs: 2, ReturnedOutputs: 2, HttpConfirmed: 1));

            await read.Database.MigrateAsync();
            await AssertCapacityAsync(read, start.OrganizationId, 1, null);
            await AssertCapacityAsync(read, sent.Start.OrganizationId, 1, null);
            await RejectRepeatedRequestAsync();

            // Fresh identifiers cannot reuse a recorded request, even after
            // the original publication stopped holding up policy changes.
            async Task RejectRepeatedRequestAsync()
            {
                await using var retry = factory.CreateDbContext();
                var execution = await retry.Set<MemberHttpExecution>()
                    .SingleAsync(e => e.SessionId == sent.Start.SessionId && e.ExecutionId == sent.Start.ExecutionId);
                var original = await retry.Set<MemberActionPolicyRecord>()
                    .SingleAsync(p => p.ActivationId == sent.Start.ActivationId);
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                    AddOutputStartAsync(retry, execution, original, sent.Start.RequestId, "pending"));
                var error = Assert.IsType<PostgresException>(failure.InnerException);
                Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
                Assert.Equal("IX_MemberActionStarts_SessionId_RequestId", error.ConstraintName);
            }
        });

    [SkippableTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task MemberCombinedRollbackOrdersEachOwnerFlagBeforeDroppingColumns(bool server, bool session) =>
        WithPostgresAsync(async factory =>
        {
            await using var writer = factory.CreateDbContext();
            await writer.Database.MigrateAsync();
            await InsertCombinedRowsAsync(writer, "rolling-server", "rolling-session");

            await using var downgrade = factory.CreateDbContext();
            await using var tx = await writer.Database.BeginTransactionAsync();
            // The control case rolls back a real update rather than testing empty tables.
            if (server)
                Assert.Equal(1, await writer.McpServers.Where(s => s.Id == "rolling-server")
                    .ExecuteUpdateAsync(s => s.SetProperty(row => row.EncryptedOnly, true)));
            else
                Assert.Equal(1, await writer.Sessions.Where(s => s.Id == "rolling-session")
                    .ExecuteUpdateAsync(s => s.SetProperty(row => row.Encrypted, true)));

            var pending = downgrade.Database.MigrateAsync(ActionHttpMigration);
            await AssertBlockedAsync(writer, pending);
            await using var check = factory.CreateDbContext();
            if (server || session)
            {
                await tx.CommitAsync();
                var error = await Assert.ThrowsAsync<PostgresException>(() => pending);
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("EncryptedConnectionHistory", error.ConstraintName);
                await AssertAtOwnerSettingsAsync(check);
                await check.Database.MigrateAsync();
            }
            else
            {
                await tx.RollbackAsync();
                await pending;
                Assert.Equal(ActionHttpMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
                await check.Database.MigrateAsync();
            }

            Assert.Equal(server, await check.McpServers.Where(s => s.Id == "rolling-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.Equal(session, await check.Sessions.Where(s => s.Id == "rolling-session")
                .Select(s => s.Encrypted).SingleAsync());
        });

    [SkippableFact]
    public Task MemberCombinedRollbackRefusesAnOutdatedViewOfOwnerSettings() =>
        WithPostgresAsync(async factory =>
        {
            await using var writer = factory.CreateDbContext();
            await writer.Database.MigrateAsync();
            await InsertCombinedRowsAsync(writer, "snapshot-server", "snapshot-session");

            await using var earlier = factory.CreateDbContext();
            var script = earlier.GetService<IMigrator>().GenerateScript(
                "20261227134743_AddEncryptedConnections", ActionHttpMigration,
                MigrationsSqlGenerationOptions.NoTransactions);
            await using (var tx = await earlier.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                var setting = earlier.McpServers.Where(s => s.Id == "snapshot-server").Select(s => s.EncryptedOnly);
                Assert.False(await setting.SingleAsync());
                Assert.Equal(1, await writer.McpServers.Where(s => s.Id == "snapshot-server")
                    .ExecuteUpdateAsync(s => s.SetProperty(row => row.EncryptedOnly, true)));
                // Stronger table locks cannot refresh this transaction's earlier snapshot.
                Assert.False(await setting.SingleAsync());
                var error = await Assert.ThrowsAsync<PostgresException>(() => earlier.Database.ExecuteSqlRawAsync(script));
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("EncryptedConnectionHistory", error.ConstraintName);
                await tx.RollbackAsync();
            }

            await using var read = factory.CreateDbContext();
            Assert.True(await read.McpServers.Where(s => s.Id == "snapshot-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.Equal(read.Database.GetMigrations().ToArray(), (await read.Database.GetAppliedMigrationsAsync()).ToArray());
        });
}
