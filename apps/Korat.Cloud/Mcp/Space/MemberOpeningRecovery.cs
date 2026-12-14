using System.Data;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// Evidence for a future conditional shutdown. Reading a reservation can
// neither authorize a dispatch nor establish what the peer has received.
internal sealed class MemberOpeningRecovery(IDbContextFactory<KoratDbContext> databases)
{
    private const int Limit = 64;

    // Keep the seek keys private. A caller can only reuse a returned position
    // or restart from the beginning. The cursor is never accepted over the wire.
    internal abstract record Cursor;

    private sealed record Position(Guid OrganizationId, Guid ActivationId, string GrantId,
        string Handle, string? SessionId) : Cursor
    {
        public override string ToString() => nameof(Cursor);
    }

    internal sealed record Item(string Handle, MemberServicePin Pin, ConsumerId Consumer,
        Guid ActivationVersion, MemberBackendIntent? Backend)
    {
        public override string ToString() => nameof(Item);
    }

    internal sealed record Page(IReadOnlyList<Item> Items, Cursor? Next);

    // null is unresolved, distinct from a verified withdrawal with no opens.
    internal async Task<Page?> ReadAsync(Guid organizationId, Guid activationId, string grantId,
        Cursor? cursor = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var after = cursor as Position;
        if (cursor != null && (after == null || after.OrganizationId != organizationId ||
            after.ActivationId != activationId || after.GrantId != grantId)) return null;

        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var target = await (from a in db.Set<MemberActivation>()
                            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                            join g in db.Grants on a.GrantId equals g.Id
                            join p in db.Set<OrganizationPublication>() on r.PublicationId equals p.Id
                            where a.Id == activationId && a.GrantId == grantId && r.OrganizationId == organizationId &&
                                a.RevokedAt != null && a.InvalidationCompletedAt == null &&
                                a.AccountId == r.EmployeeId && a.AssignmentId == r.AssignmentId &&
                                a.MemberGeneration == r.MemberGeneration && a.ExpiresAt == r.ExpiresAt &&
                                g.MemberActivationId == a.Id && g.Status == GrantStatus.Revoked && g.RevokedAt != null &&
                                g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId &&
                                g.ApprovedAt == r.DecidedAt && g.ApprovedDefinitionDigest == r.DefinitionDigest &&
                                p.BindingId == r.BindingId && p.ServerId == r.ServerId && p.Approved == true &&
                                p.CandidateId == r.CandidateId && p.SourceRevision == r.SourceRevision &&
                                p.ExecutionBinding == r.ExecutionBinding && p.DefinitionDigest == r.DefinitionDigest &&
                                p.Mode == r.Mode && p.PublisherId == r.PublisherId && p.RecipientId == r.EmployeeId &&
                                p.RecipientAssignmentId == r.AssignmentId && p.RecipientGeneration == r.MemberGeneration
                            select new { Activation = a, Request = r, g.ConsumerId, g.ApprovedByUserId, g.ApprovedAt,
                                p.PublisherNode })
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (target == null) return null;

        var activation = target.Activation;
        var request = target.Request;
        var client = new MemberClient(new(new(organizationId), new(activation.AccountId), activation.MemberGeneration),
            new(request.SpaceId), request.ClientId);
        if (target.ConsumerId != client.Consumer.Value || target.ApprovedByUserId != request.OwnerId.ToString("N"))
            return null;

        // Detached bindings and retired publications retain the original
        // address. Today's profile may already point at a different node.
        if (!await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "OrganizationSpaceBindings"
            WHERE "Id" = {request.BindingId} AND "OrganizationId" = {organizationId}
                AND "SpaceId" = {request.SpaceId} AND "OwnerId" = {request.OwnerId}
            """).AnyAsync(ct)) return null;
        var transport = request.Mode switch
        {
            "anonymousHttp" when target.PublisherNode is null => McpServerTransports.HttpCloud,
            "localProfile" when NodeId.IsWellFormed(target.PublisherNode) => "Stdio",
            _ => null
        };
        if (transport is null) return null;

        // Seek both indexes in database order. The previous handle can still
        // have children. If it has none left, suppress its synthetic null row.
        var handles = after == null ? db.Set<MemberHandleIntent>().AsQueryable() :
            db.Set<MemberHandleIntent>().FromSql($"""
                SELECT * FROM "MemberHandleIntents" WHERE "Handle" >= {after.Handle}
                """);
        var backends = after == null ? db.Set<MemberBackendIntent>().AsQueryable() :
            db.Set<MemberBackendIntent>().FromSql($"""
                SELECT * FROM "MemberBackendIntents"
                WHERE ("Handle", "SessionId") > ({after.Handle}, {after.SessionId ?? ""})
                """);
        var previous = after?.Handle;
        var rows = await (from h in handles
                          join child in backends on h.Handle equals child.Handle into children
                          from b in children.DefaultIfEmpty()
                          where h.ActivationId == activationId && h.GrantId == grantId &&
                              (h.Handle != previous || b != null)
                          orderby h.Handle, b.SessionId
                          select new { Handle = h, Backend = b })
            .AsNoTracking().Take(Limit + 1).ToArrayAsync(ct);
        await tx.CommitAsync(ct);

        var items = new List<Item>(Limit);
        foreach (var row in rows.Take(Limit))
        {
            var h = row.Handle;
            if (h.ConsumerId != target.ConsumerId ||
                row.Backend is { } b && (b.ExecutionBinding != request.ExecutionBinding ||
                    b.DefinitionDigest != request.DefinitionDigest || b.CreatedAt < h.CreatedAt ||
                    b.Transport != transport || b.PublisherNodeId != (target.PublisherNode ?? "")))
                return null;

            var pin = OriginalPin(activation, request, client, target.ApprovedAt, h.ActivationVersion);
            if (pin.Stamp != h.Stamp) return null;
            items.Add(new(h.Handle, pin, client.Consumer, h.ActivationVersion, row.Backend));
        }
        var next = rows.Length > Limit
            ? new Position(organizationId, activationId, grantId, items[^1].Handle, items[^1].Backend?.SessionId)
            : null;
        return new(items, next);
    }

    // Retirement rotates the activation version. Recreate the opening stamp
    // from the historical request and grant, independent of today's directory.
    private static MemberServicePin OriginalPin(MemberActivation a, MemberServiceRequest r, MemberClient client,
        DateTimeOffset approvedAt, Guid openingVersion)
    {
        var key = new MemberBindingKey(a.Id, a.AuthorizationId, a.AccountId, r.ApplicationId, r.ClientId,
            r.SpaceId, r.ServerId);
        var account = new AssignedAccount(client.Session.User, a.MemberGeneration);
        var service = new SharedService(client.Session.Organization, client.Space, new(r.ServerId));
        var review = new ReviewedPublication(service, r.CandidateId, r.DefinitionDigest);
        var binding = new LiveMemberBinding(key, openingVersion, r.ApplicationVersion, r.Resource, r.RedirectDigest,
            r.OfflineAccess, r.BindingId, r.PublicationId, r.SourceRevision, r.ExecutionBinding, r.Mode,
            new(new(a.GrantId), client, a.ConsentRevision, review),
            new(a.AssignmentId, account, a.MemberGeneration, a.PathExpiresAt), a.ExpiresAt);
        return new(a.Id, a.AuthorizationId, a.AccountId, r.ApplicationId, r.ClientId, r.SpaceId, r.ServerId,
            a.GrantId, r.OwnerId, MemberServicePolicy.Stamp(binding, account, approvedAt, new UserId(r.OwnerId)));
    }
}
