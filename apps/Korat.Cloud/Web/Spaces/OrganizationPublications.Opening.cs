using System.Data;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberBackendAttempt(SessionId Session, NodeId Publisher, string Transport, string Digest)
{
    public override string ToString() => nameof(MemberBackendAttempt);
}

internal sealed partial class OrganizationPublications
{
    // A handle must be visible to withdrawal before registration. A separate
    // child must exist before each possible publisher wake and backend open.
    // A lost commit reply leaves evidence for recovery, never permission to send.
    internal async Task<bool> ReserveOpeningAsync(MemberServicePin pin, ConsumerId consumer, string handle,
        MemberBackendAttempt? backend, CancellationToken ct, Guid? receiverId = null)
    {
        if (backend is not null &&
            (backend.Session.Value is not { Length: 32 } id || !id.All(char.IsAsciiHexDigitLower)))
            return false;

        var key = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId,
            pin.ClientId, pin.SpaceId, pin.ServerId);
        var started = clock.GetUtcNow();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                if (!db.Database.IsNpgsql()) return false;
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var current = await PinOpeningAsync(db, key, started, ct);
                if (current is null || MemberServicePolicy.Pin(current) != pin ||
                    current.Target.Grant.ConsumerId != consumer) return false;

                var binding = current.Binding;
                if (backend is null)
                {
                    // The real employee grain owns a unique receiver. Reserve
                    // it before the opening. A historic handle cannot acquire
                    // a new receiver by being looked up after withdrawal.
                    if (receiverId is { } receiver)
                    {
                        await db.Database.ExecuteSqlAsync($"""
                            INSERT INTO "MemberReceiverStops" ("Handle", "ReceiverId")
                            VALUES ({handle}, {receiver})
                            """, ct);
                        // The reservation itself publishes the registration. There
                        // is no later add-by-address message that can overtake a
                        // close, even if the caller never gets this commit reply.
                        await db.Database.ExecuteSqlAsync($"""
                            INSERT INTO "MemberConsumerRegistrations" ("Handle", "ConsumerId", "ReceiverId", "Closed")
                            VALUES ({handle}, {consumer.Value}, {receiver}, FALSE)
                            """, ct);
                        // Only new receivers can assert a complete transfer history.
                        await db.Database.ExecuteSqlAsync($"""
                            INSERT INTO "MemberTransferCoverages" ("Handle", "ReceiverId", "AttemptCount")
                            VALUES ({handle}, {receiver}, 0)
                            """, ct);
                    }
                    // Start history before inserting the new handle. The deferred
                    // foreign key requires both rows to commit together. Existing
                    // handles can never acquire a zero count retroactively.
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({handle}, 0)
                        """, ct);
                    db.Set<MemberHandleIntent>().Add(new()
                    {
                        Handle = handle, ActivationId = pin.ActivationId, GrantId = pin.GrantId,
                        ConsumerId = consumer.Value, Stamp = pin.Stamp,
                        ActivationVersion = binding.ActivationVersion, CreatedAt = current.CheckedAt
                    });
                }
                else
                {
                    var server = current.Target.Server;
                    if (server.Transport != backend.Transport || server.PublisherNodeId != backend.Publisher ||
                        current.Target.Grant.ApprovedDefinitionDigest != backend.Digest ||
                        !await db.Set<MemberHandleIntent>().AnyAsync(h => h.Handle == handle &&
                            h.ActivationId == pin.ActivationId && h.GrantId == pin.GrantId &&
                            h.ActivationVersion == binding.ActivationVersion && h.Stamp == pin.Stamp &&
                            h.ConsumerId == consumer.Value && h.CreatedAt <= current.CheckedAt, ct) ||
                        await db.Sessions.AnyAsync(s => s.Id == backend.Session.Value, ct) ||
                        !await MemberConsumerIndex.PinAsync(db, handle, consumer, ct)) return false;
                    db.Set<MemberBackendIntent>().Add(new()
                    {
                        Handle = handle, SessionId = backend.Session.Value, ExecutionBinding = binding.ExecutionBinding,
                        Transport = server.Transport, DefinitionDigest = backend.Digest,
                        PublisherNodeId = server.Transport == McpServerTransports.HttpCloud ? "" : server.PublisherNodeId.Value,
                        CreatedAt = current.CheckedAt
                    });
                }

                await db.SaveChangesAsync(ct);
                // A row or index lock can delay the insert. Roll back a stale
                // reservation before commit, and check again after that wait.
                var ready = clock.GetUtcNow();
                var until = new[] { current.DirectoryUntil, binding.Path.ExpiresAt, binding.ExpiresAt }.Min();
                if (ready < current.CheckedAt || ready >= until) return false;
                await tx.CommitAsync(ct);
                ct.ThrowIfCancellationRequested();
                var now = clock.GetUtcNow();
                return now >= ready && now < until;
            }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
            {
                // Retry only known rollbacks with the same client-generated
                // keys. No open, wake or registration has been dispatched yet.
                if (attempt >= 3) return false;
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
            catch (Exception ex) when (ex is SharingRejected or InvalidDataException or JsonException ||
                ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } or
                    PostgresException { SqlState: PostgresErrorCodes.CheckViolation,
                        ConstraintName: "MemberResponseCoverageMonotone" or "MemberReceiverStopMonotone"
                            or "MemberConsumerRegistrationMonotone" })
            {
                ct.ThrowIfCancellationRequested();
                return false;
            }
        }
    }

    // Lock the same authority as the original handle before installing a
    // subscription. A concurrent withdrawal or recovery seal can beat start.
    // The caller must recheck its own lifetime after this method returns.
    internal async Task<bool> StartReceiverAsync(MemberServicePin pin, ConsumerId consumer,
        string handle, Guid receiverId, CancellationToken ct)
    {
        var key = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId,
            pin.ClientId, pin.SpaceId, pin.ServerId);
        var started = clock.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = await PinOpeningAsync(db, key, started, ct);
        if (current is null || MemberServicePolicy.Pin(current) != pin ||
            current.Target.Grant.ConsumerId != consumer) return false;

        if (!await MemberConsumerIndex.PinAsync(db, handle, consumer, ct, receiverId)) return false;
        var binding = current.Binding;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberReceiverStops" s SET "StartedAt" = {current.CheckedAt}
            FROM "MemberHandleIntents" h
            WHERE s."Handle" = {handle} AND s."ReceiverId" = {receiverId}
                AND s."StartedAt" IS NULL AND s."BlockedAt" IS NULL AND s."DrainedAt" IS NULL
                AND h."Handle" = s."Handle" AND h."ActivationId" = {pin.ActivationId}
                AND h."ActivationVersion" = {binding.ActivationVersion} AND h."GrantId" = {pin.GrantId}
                AND h."ConsumerId" = {consumer.Value} AND h."Stamp" = {pin.Stamp}
                AND h."CreatedAt" <= {current.CheckedAt}
            """, ct);
        var ready = clock.GetUtcNow();
        if (changed != 1 || ready < current.CheckedAt || ready >= current.DirectoryUntil ||
            ready >= binding.Path.ExpiresAt || ready >= binding.ExpiresAt) return false;
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<MemberServiceSnapshot?> PinOpeningAsync(KoratDbContext db, MemberBindingKey key,
        DateTimeOffset started, CancellationToken ct) =>
        (await PinVerifiedMemberAsync(db, key, started, ct, editingActions: false))?.Service;

    private async Task<VerifiedMember?> PinVerifiedMemberAsync(KoratDbContext db, MemberBindingKey key,
        DateTimeOffset started, CancellationToken ct, bool editingActions)
    {
        var request = await (from a in db.Set<MemberActivation>()
                             join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                             where a.Id == key.ActivationId && a.AccountId == key.AccountId &&
                                 a.AuthorizationId == key.AuthorizationId && a.RevokedAt == null &&
                                 r.ApplicationId == key.ApplicationId && r.ClientId == key.ClientId &&
                                 r.SpaceId == key.SpaceId && r.ServerId == key.ServerId
                             select r).AsNoTracking().SingleOrDefaultAsync(ct);
        if (request is null) return null;

        await PinRegistrationAsync(db, request.ApplicationId, request.ClientId, request.ApplicationVersion, ct);
        await PinExchangeSpaceAsync(db, request.SpaceId, ct);
        await PinExchangeMemberAsync(db, request, key.ActivationId, ct, editingActions);
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "OpenIddictAuthorizations" WHERE "Id" = {key.AuthorizationId} FOR SHARE
            """, ct);
        return await ReadVerifiedMemberAsync(db, key, started, ct);
    }
}
