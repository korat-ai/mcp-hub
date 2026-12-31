using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionReceiverInventoryCorrelatesPublicationWithTheSameInvocation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var a = await ActionTransfer.CreateAsync(db, 'A');
            var execution = await db.Set<MemberHttpExecution>().SingleAsync();
            var policy = await db.Set<MemberActionPolicyRecord>().SingleAsync();
            var activation = await db.Set<MemberActivation>().SingleAsync();
            AddInventoryOrganization(db, policy.OrganizationId);
            await SetInventoryLifetimeAsync(db, activation);
            var b = a with
            {
                Start = await AddOutputStartAsync(db, execution, policy, 2),
                Transfer = Guid.NewGuid(), Publication = Guid.NewGuid()
            };
            Assert.Equal(a.Start.SessionId, b.Start.SessionId);
            Assert.NotEqual(a.Start.RequestId, b.Start.RequestId);

            var ordinary = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                VALUES ({ordinary}, {a.Handle}, {a.Receiver}, {a.Start.SessionId}, {Now});
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt" WHERE "AttemptId" = {ordinary};
                """);
            await a.PublishAsync(db);
            await a.ProgressAsync(db, "publication", "invoked");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Claim));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(a.Output("receiver")));
            var aInvoked = Now.AddSeconds(1);
            await InvokeReceiverAsync(db, a, aInvoked);

            await b.PublishAsync(db);
            await b.ProgressAsync(db, "publication", "invoked");
            await b.ProgressAsync(db, "publication", "returned");
            // Even an identical synthetic digest on the same route cannot link these
            // two requests. The main inventory only reports separate stage totals.
            var baseline = Assert.IsType<ActionInventory>(await ReadActionInventoryAsync(db,
                policy.OrganizationId, activation.Id));
            Assert.Equal(1L, baseline.ReturnedOutputs);
            Assert.Equal(1L, baseline.OpenReceiver);
            Assert.Equal(1L, baseline.OpenPublication);
            await CheckAsync(new(1, 0, null));

            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(b.Claim));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(b.Output("receiver")));
            await CheckAsync(new(1, 0, null));
            var bInvoked = Now.AddSeconds(2);
            await InvokeReceiverAsync(db, b, bInvoked);
            // A was invoked earlier, but its own publication is still open.
            await CheckAsync(new(2, 1, bInvoked));

            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberActionOutputs" SET "State" = 'returned', "FinishedAt" = {bInvoked}
                WHERE "AttemptId" = {a.Start.AttemptId} AND "Stage" = 'publication'
                """));
            await CheckAsync(new(2, 2, aInvoked));
            await ReturnReceiverAsync(db, a, aInvoked);
            await CheckAsync(new(1, 1, bInvoked));
            await ReturnReceiverAsync(db, b, bInvoked);
            await CheckAsync(new(0, 0, null));

            var uncertain = a with
            {
                Start = await AddOutputStartAsync(db, execution, policy, 3),
                Transfer = Guid.NewGuid(), Publication = Guid.NewGuid()
            };
            await uncertain.PublishAsync(db);
            await uncertain.ProgressAsync(db, "publication", "invoked");
            await uncertain.ProgressAsync(db, "publication", "returned");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(uncertain.Claim));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(uncertain.Output("receiver")));
            await uncertain.ProgressAsync(db, "receiver", "uncertain");
            await CheckAsync(new(0, 0, null));

            async Task CheckAsync(ReceiverInventory expected) => Assert.Equal(expected,
                await ReadReceiverInventoryAsync(db, policy.OrganizationId, activation.Id));
        });

    [SkippableFact]
    public Task MemberActionReceiverInventoryFollowsOnlyTheOriginalApproval() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var original = await ActionTransfer.CreateAsync(db, 'A');
            var foreign = await ActionTransfer.CreateAsync(db, 'B');
            var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == original.Start.ActivationId);
            var grant = await db.Grants.SingleAsync(g => g.Id == original.Start.GrantId);
            var org = original.Start.OrganizationId;
            var foreignOrg = foreign.Start.OrganizationId;
            Assert.NotEqual(org, foreignOrg);
            AddInventoryOrganization(db, org);
            AddInventoryOrganization(db, foreignOrg);
            await SetInventoryLifetimeAsync(db, activation);
            var foreignActivation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == foreign.Start.ActivationId);
            await SetInventoryLifetimeAsync(db, foreignActivation);
            var originalInvoked = Now.AddSeconds(2);
            var foreignInvoked = Now.AddSeconds(1);
            await ReachMatchedAsync(original, originalInvoked);
            await ReachMatchedAsync(foreign, foreignInvoked);

            var expected = new ReceiverInventory(1, 1, originalInvoked);
            var foreignExpected = new ReceiverInventory(1, 1, foreignInvoked);
            Assert.Equal(expected, await ReadReceiverInventoryAsync(db, org, activation.Id));
            Assert.Equal(foreignExpected, await ReadReceiverInventoryAsync(db, foreignOrg, foreignActivation.Id));
            Assert.Null(await ReadReceiverInventoryAsync(db, org, foreignActivation.Id));
            Assert.Null(await ReadReceiverInventoryAsync(db, foreignOrg, activation.Id));
            Assert.Null(await ReadReceiverInventoryAsync(db, org, Guid.Empty));
            Assert.Null(await ReadReceiverInventoryAsync(db, Guid.Empty, activation.Id));
            Assert.Null(await ReadReceiverInventoryAsync(db, org, Guid.NewGuid()));
            Assert.Null(await ReadReceiverInventoryAsync(db, Guid.NewGuid(), activation.Id));

            Revoke(activation, grant);
            activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(original.Start.ActivationVersion, activation.Version);
            Assert.Equal(expected, await ReadReceiverInventoryAsync(db, org, activation.Id));
            // The same employee has a new assignment and approval for this service.
            // Create both consent records from the new request before saving it.
            var request = Request("route-A", org);
            var entry = db.Add(request);
            entry.Property(r => r.EmployeeId).CurrentValue = activation.AccountId;
            entry.Property(r => r.MemberGeneration).CurrentValue = activation.MemberGeneration + 1;
            var replacement = Activation(request);
            db.AddRange(Receipt(request, request.ConsentRevision), Receipt(request, replacement.ConsentRevision),
                replacement, GrantRow(request, replacement));
            await SetInventoryLifetimeAsync(db, replacement);
            Assert.Equal(activation.AccountId, replacement.AccountId);
            Assert.NotEqual(activation.AssignmentId, replacement.AssignmentId);
            Assert.NotEqual(activation.GrantId, replacement.GrantId);
            Assert.True(replacement.MemberGeneration > activation.MemberGeneration);
            Assert.Equal(new ReceiverInventory(0, 0, null),
                await ReadReceiverInventoryAsync(db, org, replacement.Id));
            Assert.Equal(expected, await ReadReceiverInventoryAsync(db, org, activation.Id));
            Assert.Equal(foreignExpected, await ReadReceiverInventoryAsync(db, foreignOrg, foreignActivation.Id));

            async Task ReachMatchedAsync(ActionTransfer route, DateTimeOffset invokedAt)
            {
                await route.PublishAsync(db);
                await route.ProgressAsync(db, "publication", "invoked");
                await route.ProgressAsync(db, "publication", "returned");
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Claim));
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("receiver")));
                await InvokeReceiverAsync(db, route, invokedAt);
            }
        });

    private static async Task InvokeReceiverAsync(KoratDbContext db, ActionTransfer route, DateTimeOffset invokedAt)
    {
        // Keep ReservedAt and InvokedAt distinct; the output transition allows a later invocation.
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActionOutputs" SET "State" = 'invoked', "InvokedAt" = {invokedAt}
            WHERE "AttemptId" = {route.Start.AttemptId} AND "Stage" = 'receiver'
            """));
    }

    private static async Task ReturnReceiverAsync(KoratDbContext db, ActionTransfer route, DateTimeOffset invokedAt)
    {
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActionOutputs" SET "State" = 'returned', "FinishedAt" = {invokedAt.AddSeconds(1)}
            WHERE "AttemptId" = {route.Start.AttemptId} AND "Stage" = 'receiver'
            """));
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "FinishedAt" = {invokedAt.AddSeconds(1)},
                "ActionFinishId" = gen_random_uuid()
            WHERE "AttemptId" = {route.Transfer}
            """));
    }

    private static async Task<ReceiverInventory?> ReadReceiverInventoryAsync(KoratDbContext db, Guid organizationId,
        Guid activationId)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.action-receiver-inventory.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.Contains("ROLLBACK;", sql);
        foreach (var parameter in new[] { "organization_id", "activation_id" })
        {
            var psqlParameter = $":'{parameter}'";
            var parameterIndex = sql.IndexOf(psqlParameter, StringComparison.Ordinal);
            Assert.True(parameterIndex >= 0);
            Assert.Equal(parameterIndex, sql.LastIndexOf(psqlParameter, StringComparison.Ordinal));
            sql = sql.Replace(psqlParameter, $"@{parameter}", StringComparison.Ordinal);
        }
        var before = await CompletionDatabaseClockAsync(db);
        ReceiverInventory? result = null;
        DateTimeOffset? asOf = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organizationId);
            command.Parameters.AddWithValue("activation_id", activationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "open_invoked_receivers", "matched_receivers", "oldest_matched_invoked_at" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.Equal("timestamp with time zone", reader.GetDataTypeName(0));
            Assert.Equal("bigint", reader.GetDataTypeName(1));
            Assert.Equal("bigint", reader.GetDataTypeName(2));
            Assert.Equal("timestamp with time zone", reader.GetDataTypeName(3));
            if (await reader.ReadAsync())
            {
                asOf = reader.GetFieldValue<DateTimeOffset>(0);
                result = new ReceiverInventory(reader.GetInt64(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
                Assert.False(await reader.ReadAsync());
            }
            Assert.False(await reader.NextResultAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        if (asOf is { } value)
            Assert.InRange(value, before, await CompletionDatabaseClockAsync(db));
        return result;
    }

    private sealed record ReceiverInventory(long OpenInvokedReceivers, long MatchedReceivers,
        DateTimeOffset? OldestMatchedInvokedAt);
}
