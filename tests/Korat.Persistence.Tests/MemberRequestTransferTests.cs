using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberRequestTransfersSeparateSenderFromReceiver() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var owner = AddRequestTransferActivation(db, "transfer-stages");
            AddInventoryOrganization(db, owner.OrganizationId);
            await db.SaveChangesAsync();
            var opening = await AddRequestTransferOpeningAsync(db, owner.Activation, 'A');
            var other = await AddRequestTransferOpeningAsync(db, owner.Activation, 'B');
            var reserved = await ReserveRequestTransferAsync(db, opening);
            var claimed = await ReserveRequestTransferAsync(db, opening);
            var senderStopped = await ReserveRequestTransferAsync(db, opening);
            var withheld = await ReserveRequestTransferAsync(db, other);
            var returned = await ReserveRequestTransferAsync(db, other);
            Assert.Equal(5, await db.Set<MemberTransferAttempt>().CountAsync());
            Assert.Equal(2, await db.Sessions.CountAsync());
            Assert.Equal(2, await db.Set<MemberSessionReceipt>().CountAsync());
            await CheckAsync(new(2, 0, 5, 0, 0, 0, 0));

            foreach (var attempt in new[] { claimed, withheld, returned })
                await ClaimRequestTransferAsync(db, attempt);
            await CheckAsync(new(2, 0, 2, 3, 0, 0, 0));
            await FinishRequestTransferAsync(db, senderStopped, true);
            await CheckAsync(new(2, 0, 1, 3, 1, 0, 0));
            await FinishRequestTransferAsync(db, withheld, true);
            await CheckAsync(new(2, 0, 1, 2, 1, 1, 0));
            await FinishRequestTransferAsync(db, returned, false);
            await CheckAsync(new(2, 0, 1, 1, 1, 1, 1));
            Assert.NotEqual(reserved, claimed);

            async Task CheckAsync(RequestTransfers expected) => Assert.Equal(expected,
                await ReadRequestTransfersAsync(db, owner.OrganizationId, owner.Activation.RequestId));
        });

    [SkippableFact]
    public Task MemberRequestTransfersKeepOriginalRequestAfterRevocation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var owner = AddRequestTransferActivation(db, "transfer-original");
            var peer = AddRequestTransferActivation(db, "transfer-neighbor", organizationId: owner.OrganizationId);
            var foreign = AddRequestTransferActivation(db, "transfer-foreign");
            AddInventoryOrganization(db, owner.OrganizationId);
            AddInventoryOrganization(db, foreign.OrganizationId);
            await db.SaveChangesAsync();
            var original = await AddRequestTransferOpeningAsync(db, owner.Activation, 'A');
            var neighbor = await AddRequestTransferOpeningAsync(db, peer.Activation, 'B');
            var outsider = await AddRequestTransferOpeningAsync(db, foreign.Activation, 'C');
            var attempt = await ReserveRequestTransferAsync(db, original);
            await ClaimRequestTransferAsync(db, attempt);
            await FinishRequestTransferAsync(db, attempt, false);
            await ReserveRequestTransferAsync(db, neighbor);
            await ReserveRequestTransferAsync(db, neighbor);
            var foreignAttempt = await ReserveRequestTransferAsync(db, outsider);
            await FinishRequestTransferAsync(db, foreignAttempt, true);

            var org = owner.OrganizationId;
            var requestId = owner.Activation.RequestId;
            var expected = new RequestTransfers(1, 0, 0, 0, 0, 0, 1);
            Assert.Equal(expected, await ReadRequestTransfersAsync(db, org, requestId));
            Assert.Equal(new RequestTransfers(1, 0, 2, 0, 0, 0, 0),
                await ReadRequestTransfersAsync(db, org, peer.Activation.RequestId));
            Assert.Equal(new RequestTransfers(1, 0, 0, 0, 1, 0, 0),
                await ReadRequestTransfersAsync(db, foreign.OrganizationId, foreign.Activation.RequestId));
            Assert.Null(await ReadRequestTransfersAsync(db, org, foreign.Activation.RequestId));
            Assert.Null(await ReadRequestTransfersAsync(db, foreign.OrganizationId, requestId));
            Assert.Null(await ReadRequestTransfersAsync(db, Guid.Empty, requestId));
            Assert.Null(await ReadRequestTransfersAsync(db, org, Guid.Empty));
            Assert.Null(await ReadRequestTransfersAsync(db, Guid.NewGuid(), requestId));
            Assert.Null(await ReadRequestTransfersAsync(db, org, Guid.NewGuid()));

            var request = await db.Set<MemberServiceRequest>().SingleAsync(r => r.Id == requestId);
            request.Status = "withdrawn";
            request.WithdrawnAt = Now.AddMinutes(2);
            request.Version = Guid.NewGuid();
            var issuanceVersion = owner.Activation.Version;
            Revoke(owner.Activation, owner.Grant);
            owner.Activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberConsumerRegistrations" SET "Closed" = true WHERE "Handle" = {original.Handle}
                """));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberReceiverStops" SET "DrainedAt" = {Now.AddMinutes(2)} WHERE "Handle" = {original.Handle}
                """));
            var session = await db.Sessions.SingleAsync(s => s.Id == original.Session);
            session.Status = SessionStatus.Closed;
            session.EndedAt = Now.AddMinutes(2);
            session.CloseReason = SessionCloseReason.Revoked;
            var receipt = await db.Set<MemberSessionReceipt>().SingleAsync(r => r.SessionId == original.Session);
            receipt.Sealed = true;
            await db.SaveChangesAsync();
            Assert.Equal(issuanceVersion, await db.Set<MemberOpeningCoverage>().Where(c => c.ActivationId == owner.Activation.Id)
                .Select(c => c.ActivationVersion).SingleAsync());
            Assert.Equal(expected, await ReadRequestTransfersAsync(db, org, requestId));

            // Same member and service, fresh assignment and approval after withdrawal.
            var nextRequest = AddRequestTransferRequest(db, "transfer-original", org);
            var entry = db.Entry(nextRequest);
            entry.Property(r => r.EmployeeId).CurrentValue = owner.Activation.AccountId;
            entry.Property(r => r.MemberGeneration).CurrentValue = owner.Activation.MemberGeneration + 1;
            var replacement = Activation(nextRequest);
            db.AddRange(Receipt(nextRequest, nextRequest.ConsentRevision), Receipt(nextRequest, replacement.ConsentRevision),
                replacement, GrantRow(nextRequest, replacement));
            await db.SaveChangesAsync();
            Assert.Equal(owner.Activation.AccountId, replacement.AccountId);
            Assert.NotEqual(owner.Activation.GrantId, replacement.GrantId);
            Assert.NotEqual(owner.Activation.AssignmentId, replacement.AssignmentId);
            var fresh = await AddRequestTransferOpeningAsync(db, replacement, 'D');
            var freshAttempt = await ReserveRequestTransferAsync(db, fresh);
            await ClaimRequestTransferAsync(db, freshAttempt);
            Assert.Equal(new RequestTransfers(1, 0, 0, 1, 0, 0, 0),
                await ReadRequestTransfersAsync(db, org, nextRequest.Id));
            Assert.Equal(expected, await ReadRequestTransfersAsync(db, org, requestId));
        });

    [SkippableFact]
    public Task MemberRequestTransfersDistinguishMissingFromEmpty() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            // An opening recorded after upgrade cannot establish coverage back to issuance.
            await db.GetService<IMigrator>().MigrateAsync("20261216083716_AddMemberTransferAttempts");
            var early = AddRequestTransferActivation(db, "transfer-before-opening-counter");
            await db.SaveChangesAsync();
            await db.Database.MigrateAsync();
            await AddRequestTransferOpeningAsync(db, early.Activation, 'F', started: false);
            Assert.False(await db.Set<MemberOpeningCoverage>().AnyAsync(c => c.ActivationId == early.Activation.Id));
            Assert.Equal(new RequestTransfers(1, 1),
                await ReadRequestTransfersAsync(db, early.OrganizationId, early.Activation.RequestId));

            var empty = AddRequestTransferActivation(db, "transfer-empty");
            var org = empty.OrganizationId;
            var mixed = AddRequestTransferActivation(db, "transfer-mixed", organizationId: org);
            var uncovered = AddRequestTransferActivation(db, "transfer-uncovered", organizationId: org);
            var noActivation = Request("transfer-pending", org);
            noActivation.Status = "pending";
            noActivation.DecidedBy = null;
            noActivation.DecidedAt = null;
            noActivation.ReviewedVersion = null;
            db.AddRange(noActivation, Receipt(noActivation, noActivation.ConsentRevision));
            AddInventoryOrganization(db, org);
            await db.SaveChangesAsync();
            Assert.Null(await ReadRequestTransfersAsync(db, org, noActivation.Id));
            Assert.Equal(new RequestTransfers(0, 0), await ReadRequestTransfersAsync(db, org, empty.Activation.RequestId));

            // A registered but not yet started receiver has complete zero coverage.
            await AddRequestTransferOpeningAsync(db, empty.Activation, 'A', started: false);
            Assert.Equal(new RequestTransfers(1, 0, 0, 0, 0, 0, 0),
                await ReadRequestTransfersAsync(db, org, empty.Activation.RequestId));
            var healthy = await AddRequestTransferOpeningAsync(db, mixed.Activation, 'B');
            await ReserveRequestTransferAsync(db, healthy);
            Assert.Equal(new RequestTransfers(1, 0, 1, 0, 0, 0, 0),
                await ReadRequestTransfersAsync(db, org, mixed.Activation.RequestId));

            // Historic openings written before transfer coverage are still legal.
            db.Add(HandleIntent(mixed.Activation, 'C'));
            await db.SaveChangesAsync();
            await AddRequestTransferOpeningAsync(db, uncovered.Activation, 'D', covered: false);
            Assert.Equal(new RequestTransfers(2, 1), await ReadRequestTransfersAsync(db, org, mixed.Activation.RequestId));
            Assert.Equal(new RequestTransfers(1, 1), await ReadRequestTransfersAsync(db, org, uncovered.Activation.RequestId));
            Assert.Equal(new RequestTransfers(1, 0, 0, 0, 0, 0, 0),
                await ReadRequestTransfersAsync(db, org, empty.Activation.RequestId));

            var faults = new[]
            {
                RequestTransferFault.Binding, RequestTransferFault.Digest, RequestTransferFault.MissingSession,
                RequestTransferFault.ActivationVersion, RequestTransferFault.MissingReceipt, RequestTransferFault.SessionConnection
            };
            for (var i = 0; i < faults.Length; i++)
            {
                var fault = faults[i];
                var scope = AddRequestTransferActivation(db, "transfer-" + fault, organizationId: org);
                await db.SaveChangesAsync();
                var disputed = await AddRequestTransferOpeningAsync(db, scope.Activation, (char)('0' + i), fault: fault);
                // The persistence trigger permits these historical rows. The report must not count them as proof.
                await ReserveRequestTransferAsync(db, disputed);
                Assert.Equal(new RequestTransfers(1, 1), await ReadRequestTransfersAsync(db, org, scope.Activation.RequestId));
            }

            // Restricted transfers contribute to coverage, but never ordinary frame outcomes.
            var restricted = await ActionTransfer.CreateAsync(db, 'E');
            var restrictedActivation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == restricted.Start.ActivationId);
            AddInventoryOrganization(db, restricted.Start.OrganizationId);
            await db.SaveChangesAsync();
            await restricted.PublishAsync(db);
            Assert.Equal(1L, await db.Set<MemberTransferCoverage>().Where(c => c.Handle == restricted.Handle)
                .Select(c => c.AttemptCount).SingleAsync());
            Assert.Equal(new RequestTransfers(1, 0, 0, 0, 0, 0, 0),
                await ReadRequestTransfersAsync(db, restricted.Start.OrganizationId, restrictedActivation.RequestId));
        });

    private static MemberServiceRequest AddRequestTransferRequest(KoratDbContext db, string service,
        Guid? organizationId = null)
    {
        var request = Request(service, organizationId);
        var entry = db.Add(request);
        entry.Property(r => r.ExecutionBinding).CurrentValue = Guid.NewGuid();
        entry.Property(r => r.DefinitionDigest).CurrentValue = McpServerDefinition.Digest("http_cloud", "", "", null, null, null);
        return request;
    }

    private static (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) AddRequestTransferActivation(
        KoratDbContext db, string service, Guid? organizationId = null)
    {
        var request = AddRequestTransferRequest(db, service, organizationId);
        var activation = Activation(request);
        var grant = GrantRow(request, activation);
        db.AddRange(Receipt(request, request.ConsentRevision), Receipt(request, activation.ConsentRevision), activation, grant);
        return (activation, grant, request.OrganizationId);
    }

    private sealed record RequestTransferOpening(string Handle, Guid Receiver, string Session);
    private enum RequestTransferFault { None, Binding, Digest, MissingSession, ActivationVersion, MissingReceipt, SessionConnection }

    private static async Task<RequestTransferOpening> AddRequestTransferOpeningAsync(KoratDbContext db,
        MemberActivation activation, char digit, bool started = true, bool covered = true,
        RequestTransferFault fault = RequestTransferFault.None)
    {
        var request = await db.Set<MemberServiceRequest>().SingleAsync(r => r.Id == activation.RequestId);
        var grant = await db.Grants.SingleAsync(g => g.Id == activation.GrantId);
        var handle = new MemberHandleIntent
        {
            Handle = new string(digit, 32), ActivationId = activation.Id, GrantId = grant.Id,
            ActivationVersion = fault == RequestTransferFault.ActivationVersion ? Guid.NewGuid() : activation.Version,
            Stamp = new string('D', 64), ConsumerId = grant.ConsumerId, CreatedAt = Now
        };
        var receiver = Guid.NewGuid();
        var backend = new MemberBackendIntent
        {
            Handle = handle.Handle, SessionId = SessionId.New().Value, CreatedAt = Now,
            Transport = "http_cloud", PublisherNodeId = "",
            ExecutionBinding = fault == RequestTransferFault.Binding ? Guid.NewGuid() : request.ExecutionBinding,
            DefinitionDigest = fault == RequestTransferFault.Digest ? new string('0', 32) : request.DefinitionDigest
        };
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberReceiverStops" ("Handle", "ReceiverId") VALUES ({handle.Handle}, {receiver});
            INSERT INTO "MemberConsumerRegistrations" ("Handle", "ReceiverId", "ConsumerId", "Closed")
                VALUES ({handle.Handle}, {receiver}, {handle.ConsumerId}, false);
            """);
        if (covered)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferCoverages" ("Handle", "ReceiverId", "AttemptCount")
                    VALUES ({handle.Handle}, {receiver}, 0)
                """);
        db.AddRange(handle, backend);
        if (started && fault != RequestTransferFault.MissingReceipt)
            db.Add(new MemberSessionReceipt { SessionId = backend.SessionId, HttpExecutionCount = 0 });
        if (started && fault != RequestTransferFault.MissingSession)
            db.Add(new SessionRecord
            {
                Id = backend.SessionId, SpaceId = grant.SpaceId, McpServerId = grant.McpServerId,
                GrantId = grant.Id, ConsumerId = grant.ConsumerId, PublisherNodeId = backend.PublisherNodeId,
                AgentConnectionId = ConnectionId.AggregatorPrefix + (fault == RequestTransferFault.SessionConnection ? new string('F', 32) : handle.Handle),
                ClientNodeId = WellKnownNodeIds.AggregatorSentinelNodeId, StartedAt = Now, Status = SessionStatus.Active
            });
        await db.SaveChangesAsync();
        if (started)
            Assert.Equal(1, await db.Set<MemberReceiverStop>().Where(s => s.Handle == handle.Handle)
                .ExecuteUpdateAsync(q => q.SetProperty(s => s.StartedAt, Now)));
        await tx.CommitAsync();
        return new(handle.Handle, receiver, backend.SessionId);
    }

    private static async Task<Guid> ReserveRequestTransferAsync(KoratDbContext db, RequestTransferOpening opening)
    {
        var id = Guid.NewGuid();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                VALUES ({id}, {opening.Handle}, {opening.Receiver}, {opening.Session}, {Now})
            """));
        return id;
    }

    private static async Task ClaimRequestTransferAsync(KoratDbContext db, Guid attempt) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "ClaimedAt" = {Now.AddSeconds(1)} WHERE "AttemptId" = {attempt}
            """));

    private static async Task FinishRequestTransferAsync(KoratDbContext db, Guid attempt, bool withheld) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "FinishedAt" = {Now.AddSeconds(2)}, "Withheld" = {withheld}
                WHERE "AttemptId" = {attempt}
            """));

    private static async Task<RequestTransfers?> ReadRequestTransfersAsync(KoratDbContext db, Guid organizationId,
        Guid requestId)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.request-transfers.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.Contains("ROLLBACK;", sql);
        foreach (var parameter in new[] { "organization_id", "request_id" })
        {
            var psqlParameter = $":'{parameter}'";
            var index = sql.IndexOf(psqlParameter, StringComparison.Ordinal);
            Assert.True(index >= 0);
            Assert.Equal(index, sql.LastIndexOf(psqlParameter, StringComparison.Ordinal));
            sql = sql.Replace(psqlParameter, $"@{parameter}", StringComparison.Ordinal);
        }
        var before = await CompletionDatabaseClockAsync(db);
        RequestTransfers? result = null;
        DateTimeOffset? asOf = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organizationId);
            command.Parameters.AddWithValue("request_id", requestId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "openings", "incomplete_openings", "reserved_unclaimed", "claimed_unfinished",
                "sender_stopped", "receiver_withheld", "writer_returned" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.Equal("timestamp with time zone", reader.GetDataTypeName(0));
            for (var i = 1; i < reader.FieldCount; i++) Assert.Equal("bigint", reader.GetDataTypeName(i));
            if (await reader.ReadAsync())
            {
                asOf = reader.GetFieldValue<DateTimeOffset>(0);
                Assert.Equal(TimeSpan.Zero, asOf.Value.Offset);
                long? Count(int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
                result = new(reader.GetInt64(1), reader.GetInt64(2), Count(3), Count(4), Count(5), Count(6), Count(7));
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

    private sealed record RequestTransfers(long Openings, long IncompleteOpenings,
        long? ReservedUnclaimed = null, long? ClaimedUnfinished = null, long? SenderStopped = null,
        long? ReceiverWithheld = null, long? WriterReturned = null);
}
