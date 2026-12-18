using System.Data;
using Korat.Domain;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public sealed partial class EfMetadataRepository
{
    public async Task<Func<bool>?> CheckHttpDispatchAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget target, CancellationToken ct = default) =>
        (await ReadHttpDispatchAsync(id, connection, target, reserveLease: false, ct))?.CanSend;

    public async Task<HttpDispatchPermission?> ReadHttpDispatchAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget target, bool reserveLease, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!target.IsHttp || string.IsNullOrWhiteSpace(id.Value) || string.IsNullOrWhiteSpace(connection.Value))
            return null;

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;

        // Both owner and employee connections can have the aggregator prefix.
        // Only stored evidence identifies the route. The grant also identifies
        // employee sessions that predate the reservation protocol.
        var saved = await (
            from s in db.Sessions.AsNoTracking()
            join g in db.Grants on s.GrantId equals g.Id
            join server in db.McpServers on s.McpServerId equals server.Id
            where server.SpaceId == s.SpaceId && server.Transport == McpServerTransports.HttpCloud &&
                server.Status == McpServerStatus.Published && server.PublisherNodeId == "" &&
                s.Id == id.Value && s.AgentConnectionId == connection.Value &&
                s.SpaceId == target.SpaceId.Value && s.McpServerId == target.ServerId.Value &&
                s.PublisherNodeId == "" && s.Status == SessionStatus.Active &&
                s.CloseReason == null && s.EndedAt == null &&
                g.Status == GrantStatus.Active && g.RevokedAt == null && g.SpaceId == s.SpaceId &&
                g.ConsumerId == s.ConsumerId && g.McpServerId == s.McpServerId &&
                g.ApprovedDefinitionDigest == target.DefinitionDigest
            select new
            {
                Session = s,
                server.Transport, server.LaunchCommand, server.LaunchArguments,
                server.RemoteUrl, server.AuthMode, server.AuthHeaderName,
                Employee = g.MemberActivationId != null,
                Reserved = db.Set<MemberBackendIntent>().Any(b => b.SessionId == s.Id)
            }).SingleOrDefaultAsync(ct);
        ct.ThrowIfCancellationRequested();
        // A long-lived worker and the grant may still match each other after
        // a server edit. Check the current definition without loading secrets.
        if (saved is null || McpServerDefinition.Digest(saved.Transport, saved.LaunchCommand,
            saved.LaunchArguments, saved.RemoteUrl, saved.AuthMode, saved.AuthHeaderName) != target.DefinitionDigest)
            return null;
        if (!saved.Reserved && !saved.Employee)
            return new HttpDispatchPermission(saved.Employee, static () => true);

        if (!saved.Reserved || !saved.Employee || !target.IsAnonymous || memberSessions is null ||
            !db.Database.IsNpgsql() || tx is null) return null;

        var session = EntityMapping.ToDomain(saved.Session);
        var canSend = reserveLease
            ? await memberSessions.CheckPublisherAsync(db, session, ct)
            : await memberSessions.CheckAsync(db, session, opening: false, ct);
        if (canSend is null || !canSend()) return null;
        await tx.CommitAsync(ct);

        // A close or withdrawal can commit while the policy read is in flight.
        // Confirm the unsealed receipt, original grant and destination together
        // in a new statement, outside that snapshot. No lock spans network I/O.
        var current = await (
            from s in MatchingSession(db, session)
            join r in db.Set<MemberSessionReceipt>() on s.Id equals r.SessionId
            join b in db.Set<MemberBackendIntent>() on s.Id equals b.SessionId
            join h in DispatchableHandles(db) on new { b.Handle, s.ConsumerId } equals new { h.Handle, h.ConsumerId }
            join g in db.Grants on s.GrantId equals g.Id
            join a in db.Set<MemberActivation>() on g.Id equals a.GrantId
            join server in db.McpServers on s.McpServerId equals server.Id
            where s.Status == SessionStatus.Active && s.EndedAt == null && s.CloseReason == null &&
                !r.Sealed && b.DefinitionDigest == target.DefinitionDigest && b.Transport == McpServerTransports.HttpCloud &&
                server.SpaceId == s.SpaceId && EF.Property<Guid?>(server, "PublicationRevision") == b.ExecutionBinding &&
                g.MemberActivationId == a.Id && g.Status == GrantStatus.Active && g.RevokedAt == null &&
                g.ApprovedDefinitionDigest == b.DefinitionDigest && a.RevokedAt == null
            select s.Id).AnyAsync(ct);
        ct.ThrowIfCancellationRequested();
        return current && canSend() ? new HttpDispatchPermission(saved.Employee, canSend) : null;
    }
}
