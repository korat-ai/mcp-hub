using System.Collections.Immutable;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Organizations;

namespace Korat.Cloud.Mcp.Space;

internal enum PublicationPermission { Publish, Review }

// A trusted read of current membership and scoped role state, including global
// account status. Both components advance monotonically on relevant changes.
// A missing or indeterminate read cannot establish an approval.
internal readonly record struct AuthorityRevision(long Directory, long Permissions)
{
    public bool Valid => Directory > 0 && Permissions > 0;
}

// Resolve the current grant for this exact organization, Space, service and membership
// generation. Return null when absent. A recreated grant must use a new ID.
internal interface IPublicationPermissions
{
    Task<AuthorityRevision> RevisionAsync(SharedService service, CancellationToken ct);

    Task<Guid?> ResolveAsync(OrganizationSession actor, SharedService service, PublicationPermission permission,
        CancellationToken ct);
}

internal enum PublicationIdentityMode { LocalProfile = 1, HttpAnonymous, HttpPrincipal }
internal sealed record PublicationIdentity(PublicationIdentityMode Mode, Guid Binding);

// Trusted inputs resolved together with the server and its assignments. Reading
// an endpoint, authorization mode or secret hint cannot establish a binding.
internal sealed record PublicationSource(
    SharedService Service, OrganizationSession Publisher, Guid DefinitionRevision, Guid PolicyRevision,
    PublicationIdentity Identity);

internal sealed record PublicationSnapshot(
    PublicationSource Source, NodeId? PublisherNode, string DefinitionDigest, ImmutableArray<ServiceAssignment> Assignments)
{
    public bool Matches(PublicationSnapshot? current) =>
        current is not null && Source == current.Source && PublisherNode == current.PublisherNode &&
        DefinitionDigest == current.DefinitionDigest && Assignments.Length == current.Assignments.Length &&
        Assignments.ToHashSet().SetEquals(current.Assignments);
}

internal sealed record PublicationCandidate(Guid Revision, PublicationSnapshot Snapshot, Guid PublisherPermission);

internal enum PublicationVerdict { Approve = 1, Reject }

internal sealed record PublicationDecision(OrganizationSession Reviewer, Guid ReviewerPermission, PublicationVerdict Verdict);

internal sealed record PublicationReview(PublicationCandidate Candidate, PublicationDecision? Decision);

/// <summary>
/// The caller loads current server metadata and any stored review, then commits
/// a new review with compare-and-swap against the authoritative revisions.
/// For discovery and calls, reconcile afresh and pass the returned view to
/// SharedServiceAccess with the existing consent and grant checks.
/// </summary>
internal sealed class PublicationReviewPolicy(IOrganizationMembershipReader directory, IPublicationPermissions permissions)
{
    public async Task<PublicationReview?> SubmitAsync(OrganizationSession actor, PublicationSource source, McpServer server,
        ImmutableArray<ServiceAssignment> assignments, CancellationToken ct = default)
    {
        var snapshot = Capture(source, server, assignments);
        if (snapshot is null || actor != source.Publisher) return null;

        var before = await permissions.RevisionAsync(source.Service, ct);
        if (!before.Valid) return null;
        var permission = await ResolvePermissionAsync(actor, source.Service, PublicationPermission.Publish, ct);
        if (permission is null || before != await permissions.RevisionAsync(source.Service, ct) ||
            !snapshot.Matches(Capture(source, server, assignments))) return null;
        ct.ThrowIfCancellationRequested();

        return new(new(Guid.NewGuid(), snapshot, permission.Value), null);
    }

    public async Task<PublicationReview?> DecideAsync(OrganizationSession reviewer, Guid expectedRevision,
        PublicationVerdict verdict, PublicationReview review, PublicationSource? source, McpServer server,
        ImmutableArray<ServiceAssignment> assignments, CancellationToken ct = default)
    {
        var candidate = review.Candidate;
        if (candidate.Revision == Guid.Empty || expectedRevision != candidate.Revision ||
            verdict is not (PublicationVerdict.Approve or PublicationVerdict.Reject) ||
            !candidate.Snapshot.Matches(Capture(source, server, assignments)))
            return null;

        var decision = await AuthorizeAsync(candidate, reviewer, verdict, ct);
        if (decision is null || !candidate.Snapshot.Matches(Capture(source, server, assignments))) return null;

        if (review.Decision is null) return review with { Decision = decision };
        return review.Decision == decision ? review : null;
    }

    public async Task<ServicePolicyView> ReconcileAsync(PublicationReview? review, PublicationSource? source,
        ServicePolicyView view, CancellationToken ct = default)
    {
        var hidden = view with { Review = null };
        if (review is not { Decision: { Verdict: PublicationVerdict.Approve } approval } ||
            review.Candidate.Revision == Guid.Empty ||
            !review.Candidate.Snapshot.Matches(Capture(source, view.Server, view.Assignments)))
            return hidden;

        var current = await AuthorizeAsync(review.Candidate, approval.Reviewer, approval.Verdict, ct);
        if (current != approval || view.Server.Status != McpServerStatus.Published || !view.Server.IsAsserted ||
            !review.Candidate.Snapshot.Matches(Capture(source, view.Server, view.Assignments)))
            return hidden;

        var candidate = review.Candidate;
        return view with
        {
            Review = new(candidate.Snapshot.Source.Service, candidate.Revision, candidate.Snapshot.DefinitionDigest)
        };
    }

    private async Task<PublicationDecision?> AuthorizeAsync(PublicationCandidate candidate, OrganizationSession reviewer,
        PublicationVerdict verdict, CancellationToken ct)
    {
        var source = candidate.Snapshot.Source;
        if (reviewer.User == source.Publisher.User) return null;

        // The publisher's permission can be withdrawn while resolving the
        // reviewer. A mixed snapshot must never constitute authorization.
        var before = await permissions.RevisionAsync(source.Service, ct);
        if (!before.Valid) return null;
        if (await ResolvePermissionAsync(source.Publisher, source.Service, PublicationPermission.Publish, ct)
            != candidate.PublisherPermission)
            return null;

        var permission = await ResolvePermissionAsync(reviewer, source.Service, PublicationPermission.Review, ct);
        if (permission is null || before != await permissions.RevisionAsync(source.Service, ct)) return null;
        ct.ThrowIfCancellationRequested();
        return new(reviewer, permission.Value, verdict);
    }

    private async Task<Guid?> ResolvePermissionAsync(OrganizationSession actor, SharedService service,
        PublicationPermission required, CancellationToken ct)
    {
        if (actor.Organization != service.Organization || actor.User.Value == Guid.Empty || actor.Generation <= 0)
            return null;

        var permission = await permissions.ResolveAsync(actor, service, required, ct);
        ct.ThrowIfCancellationRequested();
        if (permission is null || permission == Guid.Empty) return null;

        var member = await directory.ResolveAsync(actor, ct);
        ct.ThrowIfCancellationRequested();
        return member is { IsActive: true } && member.Identity.User == actor.User && member.Generation == actor.Generation
            ? permission
            : null;
    }

    private static PublicationSnapshot? Capture(PublicationSource? source, McpServer server,
        ImmutableArray<ServiceAssignment> assignments)
    {
        if (source is null || source.Service.Organization.Value == Guid.Empty ||
            source.Service.Organization != source.Publisher.Organization || source.Service.Space != server.SpaceId ||
            source.Service.Server != server.Id || string.IsNullOrWhiteSpace(server.SpaceId.Value) ||
            string.IsNullOrWhiteSpace(server.Id.Value) || source.DefinitionRevision == Guid.Empty ||
            source.PolicyRevision == Guid.Empty || source.Identity.Binding == Guid.Empty ||
            !ValidAssignments(assignments, source.Service))
            return null;

        var (transport, command, arguments, endpoint, authMode, header, node) = (server.Transport, server.LaunchCommand,
            server.LaunchArguments, server.RemoteUrl, server.AuthMode, server.AuthHeaderName, server.PublisherNodeId);
        // U+001F is reserved by the definition digest's field encoding.
        string?[] definition = [transport, command, arguments, endpoint, authMode, header];
        if (definition.Any(part => part?.Contains('\u001f') == true)) return null;

        var digest = McpServerDefinition.Digest(transport, command, arguments, endpoint, authMode, header);
        return (transport, source.Identity.Mode) switch
        {
            ("Stdio", PublicationIdentityMode.LocalProfile)
                when NodeId.IsWellFormed(node.Value) && !string.IsNullOrWhiteSpace(command) =>
                new(source, node, digest, assignments),
            (McpServerTransports.HttpCloud, PublicationIdentityMode.HttpAnonymous)
                when authMode == McpServerAuthModes.None && !string.IsNullOrWhiteSpace(endpoint) =>
                new(source, null, digest, assignments),
            (McpServerTransports.HttpCloud, PublicationIdentityMode.HttpPrincipal)
                when authMode is McpServerAuthModes.Bearer or McpServerAuthModes.Header or McpServerAuthModes.Oauth
                && !string.IsNullOrWhiteSpace(endpoint) => new(source, null, digest, assignments),
            _ => null
        };
    }

    private static bool ValidAssignments(ImmutableArray<ServiceAssignment> assignments, SharedService service)
    {
        if (assignments.IsDefaultOrEmpty) return false;

        var ids = new HashSet<Guid>();
        foreach (var assignment in assignments)
        {
            if (assignment.Service != service || assignment.Id == Guid.Empty || !ids.Add(assignment.Id)) return false;
            var knownAudience = assignment.Audience switch
            {
                AssignedAccount account => account.Account.Value != Guid.Empty && account.MembershipGeneration > 0,
                AssignedGroup group => group.Group != Guid.Empty,
                AssignedDepartment department => department.Department != Guid.Empty,
                _ => false
            };
            if (!knownAudience) return false;
        }

        return true;
    }
}
