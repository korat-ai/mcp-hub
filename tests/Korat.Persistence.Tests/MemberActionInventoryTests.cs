using System.Text.Json;
using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionInventoryCountsStartsAndOutputStagesWithoutMultiplyingRows() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var route = await ActionTransfer.CreateAsync(db, 'A');
            var execution = await db.Set<MemberHttpExecution>().SingleAsync();
            var policy = await db.Set<MemberActionPolicyRecord>().SingleAsync();
            var activation = await db.Set<MemberActivation>().SingleAsync();
            await SetInventoryLifetimeAsync(db, activation);

            await route.PublishAsync(db);
            await route.ProgressAsync(db, "publication", "invoked");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Claim));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("receiver")));
            var expected = new ActionInventory(route.Start.GrantId, Starts: 1, Outputs: 2,
                PendingOutputs: 1, InvokedOutputs: 1, OpenPublication: 1, OpenReceiver: 1,
                OldestOpenOutputAt: Now, EditHeld: true, RemovalHeld: true, StartedStarts: 1,
                OpenStages: [new("publication", "invoked", 1, Now), new("receiver", "pending", 1, Now)]);
            await AssertActionInventoryAsync(db, policy.OrganizationId, activation.Id, expected);

            await route.ProgressAsync(db, "receiver", "invoked");
            expected = expected with
            {
                PendingOutputs = 0, InvokedOutputs = 2, EditHeld = false,
                OpenStages = [new("publication", "invoked", 1, Now), new("receiver", "invoked", 1, Now)]
            };
            await AssertActionInventoryAsync(db, policy.OrganizationId, activation.Id, expected);

            var unknown = await AddInventoryLocalOutputAsync(db, await AddOutputStartAsync(db, execution, policy, 2),
                Now.AddMinutes(2));
            unknown.State = "uncertain";
            await db.SaveChangesAsync();
            var skipped = await AddInventoryLocalOutputAsync(db, await AddOutputStartAsync(db, execution, policy, 3),
                Now.AddMinutes(1));
            skipped.State = "skipped";
            skipped.FinishedAt = skipped.ReservedAt;
            await db.SaveChangesAsync();
            await AddOutputStartAsync(db, execution, policy, 4, "uncertain");
            await AddOutputStartAsync(db, execution, policy, 5, "skipped");
            var secondUnknown = await AddInventoryLocalOutputAsync(db, await AddOutputStartAsync(db, execution, policy, 6),
                Now.AddMinutes(4));
            secondUnknown.State = "uncertain";
            await db.SaveChangesAsync();
            var anotherInvoked = await AddInventoryLocalOutputAsync(db, await AddOutputStartAsync(db, execution, policy, 7),
                Now.AddMinutes(3));
            anotherInvoked.State = "invoked";
            anotherInvoked.InvokedAt = anotherInvoked.ReservedAt;
            await db.SaveChangesAsync();
            var pending = new MemberActionStart
            {
                AttemptId = Guid.NewGuid(), ReservationId = Guid.NewGuid(), ActivationId = policy.ActivationId,
                ActivationVersion = policy.ActivationVersion, GrantId = policy.GrantId,
                OrganizationId = policy.OrganizationId, PolicyRevision = policy.Revision,
                SessionId = execution.SessionId, ExecutionId = execution.ExecutionId,
                RequestId = 8, ReservedAt = Now.AddMinutes(5)
            };
            db.Add(pending);
            await db.SaveChangesAsync();

            expected = expected with
            {
                Starts = 8, PendingStarts = 1, UncertainStarts = 1, OldestPendingStartAt = pending.ReservedAt,
                StartedStarts = 5, SkippedStarts = 1,
                Outputs = 6, InvokedOutputs = 3, UncertainOutputs = 2, OpenLocal = 3, SkippedOutputs = 1, EditHeld = true,
                OpenStages = [new("local", "invoked", 1, anotherInvoked.ReservedAt),
                    new("local", "uncertain", 2, unknown.ReservedAt),
                    new("publication", "invoked", 1, Now), new("receiver", "invoked", 1, Now)]
            };
            await AssertActionInventoryAsync(db, policy.OrganizationId, activation.Id, expected);

            await route.ProgressAsync(db, "receiver", "returned");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Finish(false)));
            await route.ProgressAsync(db, "publication", "returned");
            // Both closed stages and the skipped local output are older than the unresolved local output.
            expected = expected with
            {
                InvokedOutputs = 1, ReturnedOutputs = 2, OpenPublication = 0, OpenReceiver = 0,
                OldestOpenOutputAt = unknown.ReservedAt,
                OpenStages = [new("local", "invoked", 1, anotherInvoked.ReservedAt),
                    new("local", "uncertain", 2, unknown.ReservedAt)]
            };
            await AssertActionInventoryAsync(db, policy.OrganizationId, activation.Id, expected);
        });

    [SkippableFact]
    public Task MemberActionInventoryTracksHoldsThroughTerminalAndUnknownStates() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (execution, policy) = await AddActionExecutionAsync(db, "inventory-holds", 'A');
            var activation = await db.Set<MemberActivation>().SingleAsync();
            await SetInventoryLifetimeAsync(db, activation);
            var expected = new ActionInventory(policy.GrantId);
            await CheckAsync();

            var start = await AddOutputStartAsync(db, execution, policy, 1, "pending");
            expected = expected with
            {
                Starts = 1, PendingStarts = 1, OldestPendingStartAt = Now, EditHeld = true, RemovalHeld = true
            };
            await CheckAsync();
            start.State = "started";
            start.FinishedAt = Now;
            await db.SaveChangesAsync();
            expected = expected with
            {
                PendingStarts = 0, OldestPendingStartAt = null, EditHeld = false, RemovalHeld = false, StartedStarts = 1
            };
            await CheckAsync();

            var output = await AddInventoryLocalOutputAsync(db, start, Now.AddSeconds(1));
            expected = expected with
            {
                Outputs = 1, PendingOutputs = 1, OpenLocal = 1, OldestOpenOutputAt = output.ReservedAt,
                EditHeld = true, RemovalHeld = true, OpenStages = [new("local", "pending", 1, output.ReservedAt)]
            };
            await CheckAsync();
            output.State = "invoked";
            output.InvokedAt = output.ReservedAt;
            await db.SaveChangesAsync();
            expected = expected with
            {
                PendingOutputs = 0, InvokedOutputs = 1, EditHeld = false,
                OpenStages = [new("local", "invoked", 1, output.ReservedAt)]
            };
            await CheckAsync();
            output.State = "returned";
            output.FinishedAt = output.ReservedAt;
            await db.SaveChangesAsync();
            expected = expected with
            {
                InvokedOutputs = 0, ReturnedOutputs = 1, OpenLocal = 0, OldestOpenOutputAt = null,
                RemovalHeld = false, OpenStages = []
            };
            await CheckAsync();

            // A settled uncertain start no longer holds either operation. An uncertain output still holds removal.
            await AddOutputStartAsync(db, execution, policy, 2, "uncertain");
            expected = expected with { Starts = 2, UncertainStarts = 1 };
            await CheckAsync();
            var unknown = await AddInventoryLocalOutputAsync(db, await AddOutputStartAsync(db, execution, policy, 3),
                Now.AddSeconds(2));
            unknown.State = "uncertain";
            await db.SaveChangesAsync();
            expected = expected with
            {
                Starts = 3, StartedStarts = 2, Outputs = 2, UncertainOutputs = 1, OpenLocal = 1,
                OldestOpenOutputAt = unknown.ReservedAt, RemovalHeld = true,
                OpenStages = [new("local", "uncertain", 1, unknown.ReservedAt)]
            };
            await CheckAsync();

            async Task CheckAsync() => await AssertActionInventoryAsync(db, policy.OrganizationId, activation.Id, expected);
        });

    [SkippableFact]
    public Task MemberActionInventoryScopesOriginalGrantAndDistinguishesEmptyFromUnknown() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (execution, policy) = await AddActionExecutionAsync(db, "inventory-owner", 'A');
            var (foreignExecution, foreignPolicy) = await AddActionExecutionAsync(db, "inventory-foreign", 'B');
            var original = await db.Set<MemberActivation>().SingleAsync(a => a.Id == policy.ActivationId);
            var foreign = await db.Set<MemberActivation>().SingleAsync(a => a.Id == foreignPolicy.ActivationId);
            var grant = await db.Grants.SingleAsync(g => g.Id == policy.GrantId);
            var empty = AddActivation(db, "inventory-empty", organizationId: policy.OrganizationId);
            AddInventoryOrganization(db, policy.OrganizationId);
            AddInventoryOrganization(db, foreignPolicy.OrganizationId);
            await db.SaveChangesAsync();
            await SetInventoryLifetimeAsync(db, original);
            await SetInventoryLifetimeAsync(db, foreign);
            await SetInventoryLifetimeAsync(db, empty.Activation);

            var pending = await AddOutputStartAsync(db, execution, policy, 1, "pending");
            var otherStart = await AddOutputStartAsync(db, foreignExecution, foreignPolicy, 1);
            var otherOutput = await AddInventoryLocalOutputAsync(db, otherStart, Now);
            otherOutput.State = "uncertain";
            await db.SaveChangesAsync();

            var expected = new ActionInventory(policy.GrantId, Starts: 1, PendingStarts: 1,
                OldestPendingStartAt: pending.ReservedAt, EditHeld: true, RemovalHeld: true);
            await AssertActionInventoryAsync(db, policy.OrganizationId, original.Id, expected);
            await AssertActionInventoryAsync(db, foreignPolicy.OrganizationId, foreign.Id,
                new ActionInventory(foreignPolicy.GrantId, Starts: 1, Outputs: 1, UncertainOutputs: 1,
                    OpenLocal: 1, OldestOpenOutputAt: Now, RemovalHeld: true, StartedStarts: 1,
                    OpenStages: [new("local", "uncertain", 1, Now)]));
            await AssertActionInventoryAsync(db, policy.OrganizationId, empty.Activation.Id,
                new ActionInventory(empty.Grant.Id));
            Assert.Null(await ReadActionInventoryAsync(db, policy.OrganizationId, foreign.Id));
            Assert.Null(await ReadActionInventoryAsync(db, foreignPolicy.OrganizationId, original.Id));
            Assert.Null(await ReadActionInventoryAsync(db, policy.OrganizationId, Guid.NewGuid()));
            Assert.Null(await ReadActionInventoryAsync(db, Guid.NewGuid(), original.Id));
            Assert.Null(await ReadActionInventoryAsync(db, policy.OrganizationId, Guid.Empty));
            Assert.Null(await ReadActionInventoryAsync(db, Guid.Empty, original.Id));

            original.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(pending.ActivationVersion, original.Version);
            await AssertActionInventoryAsync(db, policy.OrganizationId, original.Id, expected);
            Revoke(original, grant);
            original.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            await AssertActionInventoryAsync(db, policy.OrganizationId, original.Id, expected with { Ended = true });
            var replacement = AddActivation(db, "inventory-owner", organizationId: policy.OrganizationId);
            await SetInventoryLifetimeAsync(db, replacement.Activation);
            await AssertActionInventoryAsync(db, policy.OrganizationId, replacement.Activation.Id,
                new ActionInventory(replacement.Grant.Id));
            await AssertActionInventoryAsync(db, policy.OrganizationId, original.Id, expected with { Ended = true });
            await AssertActionInventoryAsync(db, policy.OrganizationId, empty.Activation.Id,
                new ActionInventory(empty.Grant.Id));

            // Each end signal is sufficient by itself, even when the grant has no action history.
            var activationRevoked = AddActivation(db, "activation-revoked", organizationId: policy.OrganizationId);
            var grantRevokedAt = AddActivation(db, "grant-revoked-at", organizationId: policy.OrganizationId);
            var grantRevokedStatus = AddActivation(db, "grant-revoked-status", organizationId: policy.OrganizationId);
            var expired = AddActivation(db, "expired", organizationId: policy.OrganizationId);
            var pathExpired = AddActivation(db, "path-expired", organizationId: policy.OrganizationId);
            foreach (var scope in new[] { activationRevoked, grantRevokedAt, grantRevokedStatus, expired, pathExpired })
                await SetInventoryLifetimeAsync(db, scope.Activation);
            activationRevoked.Activation.RevokedAt = Now;
            activationRevoked.Activation.RevocationReason = "withdrawn";
            grantRevokedAt.Grant.RevokedAt = Now;
            grantRevokedStatus.Grant.Status = GrantStatus.Revoked;
            var past = (await CompletionDatabaseClockAsync(db)).AddDays(-1);
            db.Entry(expired.Activation).Property(a => a.ExpiresAt).CurrentValue = past;
            db.Entry(pathExpired.Activation).Property(a => a.PathExpiresAt).CurrentValue = past;
            await db.SaveChangesAsync();
            foreach (var scope in new[] { activationRevoked, grantRevokedAt, grantRevokedStatus, expired, pathExpired })
                await AssertActionInventoryAsync(db, policy.OrganizationId, scope.Activation.Id,
                    new ActionInventory(scope.Grant.Id, Ended: true));
        });

    private static async Task SetInventoryLifetimeAsync(KoratDbContext db, MemberActivation activation)
    {
        var dbNow = await CompletionDatabaseClockAsync(db);
        var entry = db.Entry(activation);
        entry.Property(a => a.IssuedAt).CurrentValue = dbNow.AddDays(-2) < Now ? dbNow.AddDays(-2) : Now;
        entry.Property(a => a.ExpiresAt).CurrentValue = dbNow.AddDays(1);
        entry.Property(a => a.PathExpiresAt).CurrentValue = dbNow.AddDays(1);
        await db.SaveChangesAsync();
    }

    private static async Task<MemberActionOutput> AddInventoryLocalOutputAsync(KoratDbContext db,
        MemberActionStart start, DateTimeOffset reservedAt)
    {
        var output = new MemberActionOutput
        {
            AttemptId = start.AttemptId, ReservationId = Guid.NewGuid(), ActivationId = start.ActivationId,
            GrantId = start.GrantId, Digest = new string('A', 64), ReservedAt = reservedAt
        };
        db.Add(output);
        await db.SaveChangesAsync();
        return output;
    }

    private static async Task AssertActionInventoryAsync(KoratDbContext db, Guid organizationId, Guid activationId,
        ActionInventory expected)
    {
        var actual = Assert.IsType<ActionInventory>(await ReadActionInventoryAsync(db, organizationId, activationId));
        Assert.Equal(expected with { OpenStages = null }, actual with { OpenStages = null });
        Assert.Equal<OpenStage>(expected.OpenStages ?? [], Assert.IsType<OpenStage[]>(actual.OpenStages));
        Assert.Equal(expected.EditHeld,
            await MemberActionStart.HasPendingForChangeAsync(db, activationId, expected.GrantId, default));
        Assert.Equal(expected.RemovalHeld,
            await MemberActionStart.HasOutstandingForRemovalAsync(db, activationId, expected.GrantId, default));
    }

    private static async Task<ActionInventory?> ReadActionInventoryAsync(KoratDbContext db, Guid organizationId,
        Guid activationId)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.action-inventory.sql");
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
        ActionInventory? result = null;
        DateTimeOffset? asOf = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organizationId);
            command.Parameters.AddWithValue("activation_id", activationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "grant_id", "ended", "starts", "pending_starts", "uncertain_starts",
                "oldest_pending_start_at", "outputs", "pending_outputs", "invoked_outputs", "uncertain_outputs",
                "open_local", "open_publication", "open_receiver", "open_http", "oldest_open_output_at",
                "http_returned_unconfirmed", "http_confirmed", "edit_held", "removal_held",
                "started_starts", "skipped_starts", "returned_outputs", "skipped_outputs", "open_stages",
                "http_unconfirmed", "oldest_unconfirmed_http_at", "http_skipped" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.Equal(typeof(string), reader.GetFieldType(1));
            Assert.Equal("text", reader.GetDataTypeName(1));
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (i is 0 or 6 or 15 or 26)
                    Assert.Equal("timestamp with time zone", reader.GetDataTypeName(i));
                else if (i is 2 or 18 or 19)
                    Assert.Equal(typeof(bool), reader.GetFieldType(i));
                else if (i == 24)
                    Assert.Equal("jsonb", reader.GetDataTypeName(i));
                else if (i != 1)
                    Assert.Equal(typeof(long), reader.GetFieldType(i));
            }
            if (await reader.ReadAsync())
            {
                asOf = reader.GetFieldValue<DateTimeOffset>(0);
                result = new ActionInventory(reader.GetString(1), reader.GetBoolean(2), reader.GetInt64(3),
                    reader.GetInt64(4), reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10),
                    reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14),
                    reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15), reader.GetInt64(16),
                    reader.GetInt64(17), reader.GetBoolean(18), reader.GetBoolean(19), reader.GetInt64(20),
                    reader.GetInt64(21), reader.GetInt64(22), reader.GetInt64(23), ReadOpenStages(reader.GetString(24)),
                    reader.GetInt64(25), reader.IsDBNull(26) ? null : reader.GetFieldValue<DateTimeOffset>(26), reader.GetInt64(27));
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

    private static OpenStage[] ReadOpenStages(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(stage =>
        {
            Assert.Equal(new[] { "entries", "oldest_reserved_at", "stage", "state" },
                stage.EnumerateObject().Select(property => property.Name).Order());
            return new OpenStage(stage.GetProperty("stage").GetString()!, stage.GetProperty("state").GetString()!,
                stage.GetProperty("entries").GetInt64(), stage.GetProperty("oldest_reserved_at").GetDateTimeOffset());
        }).ToArray();
    }

    private sealed record OpenStage(string Stage, string State, long Entries, DateTimeOffset OldestReservedAt);

    private sealed record ActionInventory(string GrantId, bool Ended = false, long Starts = 0,
        long PendingStarts = 0, long UncertainStarts = 0, DateTimeOffset? OldestPendingStartAt = null,
        long Outputs = 0, long PendingOutputs = 0, long InvokedOutputs = 0, long UncertainOutputs = 0,
        long OpenLocal = 0, long OpenPublication = 0, long OpenReceiver = 0, long OpenHttp = 0,
        DateTimeOffset? OldestOpenOutputAt = null, long HttpReturnedUnconfirmed = 0, long HttpConfirmed = 0,
        bool EditHeld = false, bool RemovalHeld = false, long StartedStarts = 0, long SkippedStarts = 0,
        long ReturnedOutputs = 0, long SkippedOutputs = 0, OpenStage[]? OpenStages = null,
        long HttpUnconfirmed = 0, DateTimeOffset? OldestUnconfirmedHttpAt = null, long HttpSkipped = 0);
}
