using System.Data;
using Korat.Domain;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public sealed partial class EfMetadataRepository : IMemberPublisherStopStore
{
    public async Task<bool> ReservePublisherStopAsync(SessionId id, ConnectionId connection, SpaceId space,
        McpServerId server, NodeId publisher, Guid epoch, Guid leaseId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidPublisherStop(id, space, publisher, epoch, leaseId) ||
            string.IsNullOrWhiteSpace(connection.Value) || string.IsNullOrWhiteSpace(server.Value)) return false;

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        // Serialize first offers with one another and with EndSessionAsync.
        // A waiter must see the winning commit in the *next* statement.
        // The local publisher requires only the original seal, including
        // during the migration rehearsal before HTTP coverage exists.
        var receipt = await db.Set<MemberSessionReceipt>().FromSql($"""
            SELECT "Sealed" FROM "MemberSessionReceipts" WHERE "SessionId" = {id.Value} FOR UPDATE
            """).Select(r => new { r.Sealed }).SingleOrDefaultAsync(ct);
        if (receipt is null || receipt.Sealed) return false;

        // This binds the obligation to the opening. Dispatch still needs
        // its own fresh authority and lifetime check after this commit.
        var opening =
            from s in db.Sessions
            join b in db.Set<MemberBackendIntent>() on s.Id equals b.SessionId
            join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
            join g in db.Grants on s.GrantId equals g.Id
            join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
            where s.Id == id.Value && s.SpaceId == space.Value && s.McpServerId == server.Value &&
                s.PublisherNodeId == publisher.Value && s.AgentConnectionId == connection.Value &&
                s.ClientNodeId == WellKnownNodeIds.AggregatorSentinelNodeId &&
                s.AgentConnectionId == ConnectionId.AggregatorPrefix + h.Handle &&
                s.Status == SessionStatus.Active && s.EndedAt == null && s.CloseReason == null &&
                b.Transport == "Stdio" && b.PublisherNodeId == s.PublisherNodeId &&
                h.ConsumerId == s.ConsumerId && h.GrantId == g.Id && g.ConsumerId == s.ConsumerId &&
                g.SpaceId == s.SpaceId && g.McpServerId == s.McpServerId && g.MemberActivationId == a.Id &&
                g.Status == GrantStatus.Active && g.RevokedAt == null && g.RevokedByUserId == null &&
                g.ApprovedDefinitionDigest == b.DefinitionDigest && a.GrantId == g.Id && a.RevokedAt == null &&
                a.Version == h.ActivationVersion && a.ApprovedVersion == r.Version && a.AccountId == r.EmployeeId &&
                a.AssignmentId == r.AssignmentId && a.MemberGeneration == r.MemberGeneration &&
                r.Status == "approved" && r.WithdrawnAt == null && r.RegistrationInvalidatedAt == null &&
                r.Mode == "localProfile" && r.SpaceId == s.SpaceId && r.ServerId == s.McpServerId &&
                r.DefinitionDigest == b.DefinitionDigest && r.ExecutionBinding == b.ExecutionBinding
            select new MemberPublisherStop
            {
                SessionId = s.Id, SpaceId = s.SpaceId, ServerId = s.McpServerId, PublisherNodeId = s.PublisherNodeId,
                Epoch = epoch, LeaseId = leaseId, Handle = h.Handle, ConsumerId = h.ConsumerId, GrantId = h.GrantId,
                ActivationId = h.ActivationId, ActivationVersion = h.ActivationVersion,
                ExecutionBinding = b.ExecutionBinding, DefinitionDigest = b.DefinitionDigest, ReservedAt = DateTimeOffset.UtcNow
            };

        if (!await db.Set<MemberPublisherStop>().AnyAsync(x => x.SessionId == id.Value, ct))
        {
            var pin = await opening.SingleOrDefaultAsync(ct);
            if (pin is null) return false;
            db.Add(pin);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);

        // A retry can only reuse the first pending generation. Verify it in
        // a fresh statement, including any concurrent seal or withdrawal.
        return await (from stop in MatchingPublisherStop(db, id, space, publisher, epoch, leaseId)
                      join current in opening on stop.SessionId equals current.SessionId
                      join accepted in db.Set<MemberSessionReceipt>() on stop.SessionId equals accepted.SessionId
                      where !accepted.Sealed && stop.ConfirmedAt == null && stop.ServerId == server.Value
                      select stop.SessionId).AnyAsync(ct);
    }

    public async Task<bool> ConfirmPublisherStopAsync(SessionId id, SpaceId space, NodeId publisher,
        Guid epoch, Guid leaseId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidPublisherStop(id, space, publisher, epoch, leaseId)) return false;
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return false;

        // The conditional UPDATE serializes competing receipts. Read the
        // committed result for both the winner and any duplicate.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var match = MatchingPublisherStop(db, id, space, publisher, epoch, leaseId);
        await match.Where(x => x.ConfirmedAt == null).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.ConfirmedAt, x => DateTimeOffset.UtcNow), ct);
        await tx.CommitAsync(ct);
        return await match.AnyAsync(x => x.ConfirmedAt != null, ct);
    }

    private static bool ValidPublisherStop(SessionId id, SpaceId space, NodeId publisher, Guid epoch, Guid leaseId) =>
        id.Value is { Length: 32 } && id.Value.All(char.IsAsciiHexDigitLower) && !string.IsNullOrWhiteSpace(space.Value) &&
        NodeId.IsWellFormed(publisher.Value) && epoch != Guid.Empty && leaseId != Guid.Empty;

    // Use the original request and opening identity, never current routes
    // or policy state. The activation version can rotate during withdrawal.
    private static IQueryable<MemberPublisherStop> MatchingPublisherStop(KoratDbContext db, SessionId id,
        SpaceId space, NodeId publisher, Guid epoch, Guid leaseId) =>
        from stop in db.Set<MemberPublisherStop>()
        join b in db.Set<MemberBackendIntent>() on stop.SessionId equals b.SessionId
        join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
        join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
        join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
        where r.SpaceId == stop.SpaceId && r.ServerId == stop.ServerId && r.Mode == "localProfile" &&
            r.ExecutionBinding == stop.ExecutionBinding && r.DefinitionDigest == stop.DefinitionDigest &&
            stop.SessionId == id.Value && stop.SpaceId == space.Value && stop.PublisherNodeId == publisher.Value &&
            stop.Epoch == epoch && stop.LeaseId == leaseId && b.Transport == "Stdio" &&
            b.PublisherNodeId == stop.PublisherNodeId && b.DefinitionDigest == stop.DefinitionDigest &&
            b.ExecutionBinding == stop.ExecutionBinding && h.Handle == stop.Handle && h.GrantId == stop.GrantId &&
            h.ConsumerId == stop.ConsumerId && h.ActivationId == stop.ActivationId && h.ActivationVersion == stop.ActivationVersion
        select stop;
}
