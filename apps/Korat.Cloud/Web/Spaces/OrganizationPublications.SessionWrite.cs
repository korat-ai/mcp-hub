using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The grain key selects a single committed attempt. An active grant for
    // the same consumer and service cannot substitute for that reservation.
    internal async Task<Func<bool>?> CheckMemberSessionAsync(KoratDbContext db, RelaySession session,
        bool opening, TimeSpan reserve, CancellationToken ct) =>
        (await ResolveMemberSessionAsync(db, session, opening, reserve, ct))?.Within;

    private async Task<(MemberServiceSnapshot Service, Func<bool> Within)?> ResolveMemberSessionAsync(
        KoratDbContext db, RelaySession session, bool opening, TimeSpan reserve, CancellationToken ct,
        LockedActionReview? locked = null)
    {
        ct.ThrowIfCancellationRequested();
        // Only the internal owner transaction can supply this capability.
        // Ordinary session reads and openings keep their isolation levels.
        if (locked is not null && (opening || locked.Database != db || locked.SessionId != session.Id.Value))
            return null;
        var isolation = locked is not null ? IsolationLevel.ReadCommitted :
            opening ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead;
        if (!db.Database.IsNpgsql() || db.Database.CurrentTransaction is not { } tx ||
            tx.GetDbTransaction().IsolationLevel != isolation ||
            session.Status != SessionStatus.Active || session.EndedAt != null || session.CloseReason != null ||
            session.ClientNodeId.Value != WellKnownNodeIds.AggregatorSentinelNodeId ||
            string.IsNullOrWhiteSpace(session.HomeGatewayId.Value)) return null;

        var started = clock.GetUtcNow();
        var attempt = await (from b in db.Set<MemberBackendIntent>()
                             join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
                             join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
                             join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                             where b.SessionId == session.Id.Value && h.GrantId == session.GrantId.Value &&
                                 h.ConsumerId == session.ConsumerId.Value && b.PublisherNodeId == session.PublisherNodeId.Value &&
                                 a.GrantId == h.GrantId && a.Version == h.ActivationVersion && a.RevokedAt == null &&
                                 a.IssuedAt <= h.CreatedAt && h.CreatedAt <= b.CreatedAt && b.CreatedAt <= started &&
                                 r.SpaceId == session.SpaceId.Value && r.ServerId == session.McpServerId.Value &&
                                 r.ExecutionBinding == b.ExecutionBinding && r.DefinitionDigest == b.DefinitionDigest
                             select new { Backend = b, Handle = h, a.AuthorizationId, a.AccountId,
                                 r.ApplicationId, r.ClientId, r.SpaceId, r.ServerId, r.OwnerId })
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (attempt is null || session.AgentConnectionId != SpaceMcpConsumerIdentity.SyntheticConnectionId(attempt.Handle.Handle))
            return null;

        var handle = attempt.Handle;
        var backend = attempt.Backend;
        var key = new MemberBindingKey(handle.ActivationId, attempt.AuthorizationId, attempt.AccountId,
            attempt.ApplicationId, attempt.ClientId, attempt.SpaceId, attempt.ServerId);
        var current = locked?.Service ?? (opening
            ? await PinOpeningAsync(db, key, started, ct)
            : await ReadBindingAsync(db, key, started, ct));
        if (current is null || MemberServicePolicy.Pin(current) != new MemberServicePin(
            key.ActivationId, key.AuthorizationId, key.AccountId, key.ApplicationId, key.ClientId,
            key.SpaceId, key.ServerId, handle.GrantId, attempt.OwnerId, handle.Stamp)) return null;

        var binding = current.Binding;
        var server = current.Target.Server;
        if (binding.ActivationVersion != handle.ActivationVersion || binding.ExecutionBinding != backend.ExecutionBinding ||
            current.Target.Grant.ConsumerId != session.ConsumerId ||
            current.Target.Grant.ApprovedDefinitionDigest != backend.DefinitionDigest ||
            server.Transport != backend.Transport ||
            !await MemberConsumerIndex.PinAsync(db, handle.Handle, session.ConsumerId, ct)) return null;
        var publisher = binding.Mode switch
        {
            "anonymousHttp" when server.Transport == McpServerTransports.HttpCloud && server.PublisherNodeId.Value == "" => "",
            "localProfile" when server.Transport == "Stdio" && NodeId.IsWellFormed(server.PublisherNodeId.Value)
                => server.PublisherNodeId.Value,
            _ => null
        };
        if (publisher is null || publisher != backend.PublisherNodeId) return null;

        ct.ThrowIfCancellationRequested();
        var until = new[] { current.DirectoryUntil, binding.Path.ExpiresAt, binding.ExpiresAt }.Min();
        var valid = SessionDeadline(clock, current.CheckedAt, until, reserve);
        return valid() ? (current, valid) : null;
    }

    // The receiver checks the same deadline on either side of commit.
    // Capture only the clock and timestamps, never the scope or the session.
    private static Func<bool> SessionDeadline(TimeProvider time, DateTimeOffset observed, DateTimeOffset until,
        TimeSpan reserve) =>
        () =>
        {
            var now = time.GetUtcNow();
            if (now < observed || until - now <= reserve) return false;
            observed = now;
            return true;
        };
}
