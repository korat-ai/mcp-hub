using System.Data;
using Korat.Domain;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Persistence;

public sealed partial class EfMetadataRepository
{
    public bool PublisherChecksEnabled => memberSessions is not null;

    public async Task<Func<bool>?> CheckPublisherDispatchAsync(SessionId id, ConnectionId connection, SpaceId space,
        McpServerId server, NodeId publisher, Guid profileId, string definitionDigest, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (memberSessions is null || profileId == Guid.Empty || !NodeId.IsWellFormed(publisher.Value) ||
            string.IsNullOrWhiteSpace(id.Value) || string.IsNullOrWhiteSpace(connection.Value) ||
            string.IsNullOrWhiteSpace(space.Value) || string.IsNullOrWhiteSpace(server.Value) ||
            definitionDigest is not { Length: McpServerDefinition.DigestHexLength }) return null;

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

        // The profile ID is the operator's reference. Its database revision
        // identifies an installation, independently of the server revision.
        // Withdrawing a Space assignment closes the invitation independently
        // of the grant. All originally assigned participants must still exist.
        var assignments = db.Set<SharingInvitation>().Where(i =>
            i.ClosedAt == null && i.AcceptedAt != null && i.AcceptedAt < i.ExpiresAt);
        var eligible = (IQueryable<MemberHandleIntent> handles) =>
            from s in db.Sessions.AsNoTracking()
            join receipt in db.Set<MemberSessionReceipt>() on s.Id equals receipt.SessionId
            join b in db.Set<MemberBackendIntent>() on s.Id equals b.SessionId
            join h in handles on b.Handle equals h.Handle
            join g in db.Grants on s.GrantId equals g.Id
            join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
            join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
            join auth in db.Set<OpenIddictEntityFrameworkCoreAuthorization>() on a.AuthorizationId equals auth.Id
            join pub in db.Set<OrganizationPublication>() on r.PublicationId equals pub.Id
            join binding in db.Set<SharingBinding>() on r.BindingId equals binding.Id
            join org in db.Set<OrganizationRecord>() on binding.OrganizationId equals org.Id
            join p in db.Set<OrganizationPublisherProfile>() on new { r.BindingId, r.ServerId } equals new { p.BindingId, p.ServerId }
            join m in db.McpServers on s.McpServerId equals m.Id
            join node in db.Nodes on p.NodeId equals node.Id
            where s.Id == id.Value && s.AgentConnectionId == connection.Value && s.SpaceId == space.Value &&
                s.McpServerId == server.Value && s.PublisherNodeId == publisher.Value &&
                s.Status == SessionStatus.Active && s.EndedAt == null && s.CloseReason == null && !receipt.Sealed &&
                b.Transport == "Stdio" && b.PublisherNodeId == s.PublisherNodeId && b.DefinitionDigest == definitionDigest &&
                h.ConsumerId == s.ConsumerId && h.GrantId == g.Id && g.ConsumerId == s.ConsumerId &&
                g.SpaceId == s.SpaceId && g.McpServerId == s.McpServerId && g.MemberActivationId == a.Id &&
                g.Status == GrantStatus.Active && g.RevokedAt == null && g.RevokedByUserId == null &&
                g.ApprovedDefinitionDigest == b.DefinitionDigest && a.GrantId == g.Id && a.RevokedAt == null &&
                a.Version == h.ActivationVersion && auth.Status == Statuses.Valid &&
                a.ApprovedVersion == r.Version && r.EmployeeId == a.AccountId && r.Status == "approved" &&
                r.WithdrawnAt == null && r.RegistrationInvalidatedAt == null && r.Mode == "localProfile" &&
                r.SpaceId == s.SpaceId && r.ServerId == s.McpServerId && r.DefinitionDigest == b.DefinitionDigest &&
                r.ExecutionBinding == b.ExecutionBinding && binding.DetachedAt == null && binding.SpaceId == s.SpaceId &&
                binding.OrganizationId == r.OrganizationId && binding.OwnerId == r.OwnerId &&
                pub.Approved == true && pub.WithdrawnAt == null && pub.InvalidatedAt == null &&
                pub.BindingId == binding.Id && pub.RecipientId == a.AccountId && pub.ServerId == m.Id &&
                pub.Mode == r.Mode && pub.RecipientAssignmentId == r.AssignmentId && a.AssignmentId == r.AssignmentId &&
                pub.ReviewerAssignmentId == r.ReviewerAssignmentId && pub.PublisherAssignmentId == r.PublisherAssignmentId &&
                assignments.Count(i => i.BindingId == binding.Id && i.AcceptedAt <= pub.AssignedAt &&
                    (i.Id == r.AssignmentId && i.RecipientId == r.EmployeeId && i.RecipientLoginId == r.EmployeeLoginId &&
                        i.MemberGeneration == r.MemberGeneration ||
                     i.Id == r.ReviewerAssignmentId && i.RecipientId == r.ReviewerId && i.RecipientLoginId == r.ReviewerLoginId &&
                        i.MemberGeneration == r.ReviewerGeneration ||
                     i.Id == r.PublisherAssignmentId && i.RecipientId == r.PublisherId && i.RecipientLoginId == r.PublisherLoginId &&
                        i.MemberGeneration == r.PublisherGeneration)) == (r.PublisherAssignmentId == null ? 2 : 3) &&
                pub.ExecutionBinding == b.ExecutionBinding && pub.PublisherNode == s.PublisherNodeId &&
                pub.SourceRevision == r.SourceRevision && pub.DefinitionDigest == b.DefinitionDigest &&
                p.ProfileId == profileId && p.Revision == b.ExecutionBinding && p.SourceRevision == r.SourceRevision &&
                p.SourceRevision == EF.Property<Guid?>(m, "PublicationRevision") && p.NodeId == s.PublisherNodeId &&
                node.Kind == NodeKind.Publisher && node.SpaceId == s.SpaceId &&
                m.PublisherNodeId == p.NodeId && m.SpaceId == s.SpaceId && m.Transport == b.Transport &&
                m.Status == McpServerStatus.Published && m.IsAsserted
            select new
            {
                Session = s,
                Evidence = new
                {
                    s.GrantId, s.ConsumerId, s.ClientNodeId, s.HomeGatewayId, s.StartedAt, b.Handle, h.Stamp, b.ExecutionBinding,
                    h.ActivationId, h.ActivationVersion, a.AccountId, a.AuthorizationId, a.RequestId, a.ApprovedVersion,
                    a.ExpiresAt, a.PathExpiresAt, r.OwnerId, r.BindingId, r.PublicationId, r.SourceRevision,
                    g.ApprovedAt, g.ApprovedByUserId, org.PolicyRevision, pub.Version
                }
            };

        var saved = await eligible(db.Set<MemberHandleIntent>()).SingleOrDefaultAsync(ct);
        if (saved is null) return null;
        var within = await memberSessions.CheckPublisherAsync(db, EntityMapping.ToDomain(saved.Session), ct);
        ct.ThrowIfCancellationRequested();
        if (within is null || !within()) return null;
        await tx.CommitAsync(ct);

        // A withdrawal, close or replacement may have committed during the
        // policy snapshot. Re-read in one fresh statement before releasing it.
        var current = await eligible(DispatchableHandles(db)).SingleOrDefaultAsync(ct);
        ct.ThrowIfCancellationRequested();
        return current != null && current.Evidence.Equals(saved.Evidence) && within() ? within : null;
    }
}
