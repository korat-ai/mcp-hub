using System.Data;
using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Korat.Persistence;

public sealed partial class EfMetadataRepository : IMemberHttpExecutionStore
{
    public async Task<HttpExecutionReservation?> ReserveHttpExecutionAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget? target, Guid executionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(id.Value) || string.IsNullOrWhiteSpace(connection.Value) ||
            executionId == Guid.Empty) return null;

        MemberHttpExecutionBinding binding;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            if (!db.Database.IsNpgsql())
                return await UntrackedHttpSessionAsync(db, id, connection, target, member: false, ct);

            // Same first lock as EndSessionAsync. Read the opening in a new
            // statement so a waiter sees the preceding registration or seal.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var receipt = await db.Set<MemberSessionReceipt>().FromSql($"""
                SELECT * FROM "MemberSessionReceipts" WHERE "SessionId" = {id.Value} FOR UPDATE
                """).AsTracking().SingleOrDefaultAsync(ct);
            if (receipt?.HttpExecutionCount is not { } count)
                return await UntrackedHttpSessionAsync(db, id, connection, target, member: receipt != null, ct);
            if (receipt.Sealed || target is not { IsAnonymous: true }) return null;

            var row = await ReadHttpOpeningAsync(db, id, connection, target, executionId, ct);
            if (row is null) return null;

            var history = db.Set<MemberHttpExecution>().Where(x => x.SessionId == id.Value);
            if (await history.LongCountAsync(ct) != count) return null;
            binding = new(row.SessionId, row.ExecutionId, row.ConnectionId, row.Handle,
                row.OrganizationId, row.AccountId, row.ConsumerId, row.ActivationId, row.ActivationVersion,
                row.GrantId, row.SpaceId, row.ServerId, row.Transport, row.ExecutionBinding, row.DefinitionDigest);
            if (!await history.AnyAsync(x => x.ExecutionId == executionId, ct))
            {
                if (count == int.MaxValue) return null;
                receipt.HttpExecutionCount = count + 1;
                db.Add(row);
                await db.SaveChangesAsync(ct);
            }
            await CommitHttpExecutionAsync(tx, ct);
        }

        // A duplicate may reuse only the same pending execution. A seal
        // after insertion still leaves this worker responsible for cleanup.
        // The caller must obtain fresh dispatch permission before any output.
        await using var read = await dbContextFactory.CreateDbContextAsync(ct);
        return await MatchingHttpExecution(read, binding).AnyAsync(x => x.ConfirmedAt == null, ct)
            ? new HttpExecutionReservation(binding) : null;
    }

    public async Task<bool> ConfirmHttpExecutionAsync(MemberHttpExecutionBinding binding, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (binding.ExecutionId == Guid.Empty || string.IsNullOrWhiteSpace(binding.SessionId)) return false;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            if (!db.Database.IsNpgsql()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            // Concurrent duplicates must preserve the first committed time.
            await MatchingHttpExecution(db, binding).Where(x => x.ConfirmedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ConfirmedAt, x => DateTimeOffset.UtcNow), ct);
            await CommitHttpExecutionAsync(tx, ct);
        }

        await using var read = await dbContextFactory.CreateDbContextAsync(ct);
        return await MatchingHttpExecution(read, binding).AnyAsync(x => x.ConfirmedAt >= x.ReservedAt, ct);
    }

    private static async Task CommitHttpExecutionAsync(IDbContextTransaction tx, CancellationToken ct)
    {
        try
        {
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or DbException or TimeoutException)
        {
            // A lost reply and a rollback are indistinguishable here. Dispose
            // the transaction and context, then verify once. Never replay work.
            ct.ThrowIfCancellationRequested();
        }
    }

    // Both owner and member traffic can use the aggregator prefix. Absence
    // of a receipt alone cannot establish a legacy owner or node session.
    private static async Task<HttpExecutionReservation?> UntrackedHttpSessionAsync(KoratDbContext db,
        SessionId id, ConnectionId connection, HttpDispatchTarget? target, bool member, CancellationToken ct)
    {
        var routes = from s in db.Sessions
                     join g in db.Grants on s.GrantId equals g.Id
                     where s.Id == id.Value && s.AgentConnectionId == connection.Value && s.PublisherNodeId == "" &&
                         g.SpaceId == s.SpaceId && g.ConsumerId == s.ConsumerId && g.McpServerId == s.McpServerId
                     select new { Session = s, Grant = g };
        if (target != null)
            routes = routes.Where(x => x.Session.SpaceId == target.SpaceId.Value && x.Session.McpServerId == target.ServerId.Value);

        // An uncovered session can still receive the ordinary rejection for
        // a late frame. Verify its original address even after withdrawal.
        if (member)
        {
            var source = await (from route in routes
                                join b in db.Set<MemberBackendIntent>() on route.Session.Id equals b.SessionId
                                join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
                                where b.Transport == McpServerTransports.HttpCloud && b.PublisherNodeId == "" &&
                                    route.Session.ClientNodeId == WellKnownNodeIds.AggregatorSentinelNodeId &&
                                    route.Session.AgentConnectionId == ConnectionId.AggregatorPrefix + h.Handle &&
                                    h.GrantId == route.Grant.Id && h.ConsumerId == route.Session.ConsumerId &&
                                    h.ActivationId == route.Grant.MemberActivationId
                                select new UntrackedHttpChangeSource(route.Session.Id, route.Session.AgentConnectionId,
                                    route.Session.McpServerId, h.ActivationId, h.ActivationVersion, h.GrantId))
                .SingleOrDefaultAsync(ct);
            return source is null ? null : new HttpExecutionReservation(null) { LegacyChanges = source };
        }
        var known = await routes.AnyAsync(x => x.Grant.MemberActivationId == null &&
            !db.Set<MemberBackendIntent>().Any(b => b.SessionId == x.Session.Id), ct);
        return known ? new HttpExecutionReservation(null) : null;
    }

    private static async Task<MemberHttpExecution?> ReadHttpOpeningAsync(KoratDbContext db, SessionId id,
        ConnectionId connection, HttpDispatchTarget target, Guid executionId, CancellationToken ct)
    {
        var opening = await (
            from s in db.Sessions
            join b in db.Set<MemberBackendIntent>() on s.Id equals b.SessionId
            join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
            join g in db.Grants on s.GrantId equals g.Id
            join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
            join pub in db.Set<OrganizationPublication>() on r.PublicationId equals pub.Id
            join link in db.Set<SharingBinding>() on r.BindingId equals link.Id
            join recipient in db.Set<SharingInvitation>() on r.AssignmentId equals recipient.Id
            join server in db.McpServers on s.McpServerId equals server.Id
            where s.Id == id.Value && s.SpaceId == target.SpaceId.Value && s.McpServerId == target.ServerId.Value &&
                s.PublisherNodeId == "" && s.AgentConnectionId == connection.Value &&
                s.ClientNodeId == WellKnownNodeIds.AggregatorSentinelNodeId &&
                s.AgentConnectionId == ConnectionId.AggregatorPrefix + h.Handle &&
                s.Status == SessionStatus.Active && s.EndedAt == null && s.CloseReason == null &&
                b.Transport == McpServerTransports.HttpCloud && b.PublisherNodeId == "" &&
                b.DefinitionDigest == target.DefinitionDigest &&
                h.ConsumerId == s.ConsumerId && h.GrantId == g.Id && g.ConsumerId == s.ConsumerId &&
                g.SpaceId == s.SpaceId && g.McpServerId == s.McpServerId && g.MemberActivationId == a.Id &&
                g.Status == GrantStatus.Active && g.RevokedAt == null && g.RevokedByUserId == null &&
                g.ApprovedDefinitionDigest == b.DefinitionDigest && a.GrantId == g.Id && a.RevokedAt == null &&
                a.Version == h.ActivationVersion && a.ApprovedVersion == r.Version && a.AccountId == r.EmployeeId &&
                a.AssignmentId == r.AssignmentId && a.MemberGeneration == r.MemberGeneration &&
                r.Status == "approved" && r.WithdrawnAt == null && r.RegistrationInvalidatedAt == null &&
                r.Mode == "anonymousHttp" && r.SpaceId == s.SpaceId && r.ServerId == s.McpServerId &&
                r.DefinitionDigest == b.DefinitionDigest && r.ExecutionBinding == b.ExecutionBinding &&
                pub.Approved == true && pub.WithdrawnAt == null && pub.InvalidatedAt == null &&
                pub.BindingId == link.Id && pub.CandidateId == r.CandidateId && pub.SourceRevision == r.SourceRevision &&
                pub.ServerId == r.ServerId && pub.Mode == r.Mode && pub.ExecutionBinding == b.ExecutionBinding &&
                pub.DefinitionDigest == b.DefinitionDigest && pub.RecipientId == a.AccountId &&
                pub.RecipientAssignmentId == recipient.Id && pub.RecipientGeneration == a.MemberGeneration &&
                link.DetachedAt == null && link.SpaceId == s.SpaceId && link.OrganizationId == r.OrganizationId &&
                recipient.BindingId == link.Id && recipient.RecipientId == a.AccountId && recipient.ClosedAt == null &&
                recipient.AcceptedAt != null && recipient.MemberGeneration == a.MemberGeneration &&
                server.SpaceId == s.SpaceId && server.Transport == b.Transport && server.PublisherNodeId == "" &&
                server.Status == McpServerStatus.Published && server.IsAsserted &&
                EF.Property<Guid?>(server, "PublicationRevision") == b.ExecutionBinding
            select new
            {
                Row = new MemberHttpExecution
                {
                    SessionId = s.Id, ExecutionId = executionId, ConnectionId = s.AgentConnectionId, Handle = h.Handle,
                    OrganizationId = r.OrganizationId, AccountId = a.AccountId, ConsumerId = h.ConsumerId,
                    ActivationId = h.ActivationId, ActivationVersion = h.ActivationVersion, GrantId = h.GrantId,
                    SpaceId = s.SpaceId, ServerId = s.McpServerId, Transport = b.Transport,
                    ExecutionBinding = b.ExecutionBinding, DefinitionDigest = b.DefinitionDigest,
                    ReservedAt = DateTimeOffset.UtcNow
                },
                server.LaunchCommand, server.LaunchArguments, server.RemoteUrl, server.AuthMode, server.AuthHeaderName
            }).SingleOrDefaultAsync(ct);

        return opening != null && McpServerDefinition.Digest(opening.Row.Transport, opening.LaunchCommand,
            opening.LaunchArguments, opening.RemoteUrl, opening.AuthMode, opening.AuthHeaderName) == target.DefinitionDigest
            ? opening.Row : null;
    }

    // Compare the caller's original pin and the historical opening. Neither
    // a rotated activation version nor a withdrawn grant blocks cleanup.
    private static IQueryable<MemberHttpExecution> MatchingHttpExecution(KoratDbContext db,
        MemberHttpExecutionBinding pin) =>
        from x in db.Set<MemberHttpExecution>()
        where x.SessionId == pin.SessionId && x.ExecutionId == pin.ExecutionId && x.ConnectionId == pin.ConnectionId &&
            x.Handle == pin.Handle && x.OrganizationId == pin.OrganizationId && x.AccountId == pin.AccountId &&
            x.ConsumerId == pin.ConsumerId && x.ActivationId == pin.ActivationId &&
            x.ActivationVersion == pin.ActivationVersion && x.GrantId == pin.GrantId &&
            x.SpaceId == pin.SpaceId && x.ServerId == pin.ServerId && x.Transport == pin.Transport &&
            x.ExecutionBinding == pin.ExecutionBinding && x.DefinitionDigest == pin.DefinitionDigest &&
            (from b in db.Set<MemberBackendIntent>()
             join h in db.Set<MemberHandleIntent>() on b.Handle equals h.Handle
             join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
             join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
             where b.SessionId == x.SessionId && b.Transport == McpServerTransports.HttpCloud &&
                 b.PublisherNodeId == "" && b.Transport == x.Transport &&
                 b.ExecutionBinding == x.ExecutionBinding && b.DefinitionDigest == x.DefinitionDigest &&
                 h.Handle == x.Handle && x.ConnectionId == ConnectionId.AggregatorPrefix + h.Handle &&
                 h.ConsumerId == x.ConsumerId && h.ActivationId == x.ActivationId && h.ActivationVersion == x.ActivationVersion &&
                 h.GrantId == x.GrantId && a.GrantId == x.GrantId && a.AccountId == x.AccountId &&
                 a.AssignmentId == r.AssignmentId && a.MemberGeneration == r.MemberGeneration &&
                 r.Mode == "anonymousHttp" && r.OrganizationId == x.OrganizationId && r.EmployeeId == x.AccountId &&
                 r.SpaceId == x.SpaceId && r.ServerId == x.ServerId && r.ExecutionBinding == x.ExecutionBinding &&
                 r.DefinitionDigest == x.DefinitionDigest
             select b.SessionId).Any()
        select x;
}
