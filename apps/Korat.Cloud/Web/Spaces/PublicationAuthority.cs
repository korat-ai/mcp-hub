using System.Collections.Immutable;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

// The role IDs are immutable for this exact policy. Replacing an assignment
// always creates a different authorization, even when a user rejoins.
internal sealed class PublicationAuthority : IOrganizationMembershipReader, IPublicationPermissions
{
    private readonly PublicationScope scope;
    private readonly OrganizationPublication row;
    private readonly TimeProvider time;
    public readonly PublicationParticipant Publisher;
    public readonly PublicationParticipant Reviewer;
    public readonly PublicationParticipant Recipient;
    public readonly PublicationSource Source;
    public readonly ImmutableArray<ServiceAssignment> Audience;
    public readonly PublicationReviewPolicy Policy;

    private PublicationAuthority(PublicationScope scope, OrganizationPublication row,
        PublicationParticipant publisher, PublicationParticipant reviewer, PublicationParticipant recipient,
        PublicationIdentity identity, TimeProvider time)
    {
        this.scope = scope;
        this.row = row;
        this.time = time;
        Publisher = publisher;
        Reviewer = reviewer;
        Recipient = recipient;
        var service = new SharedService(publisher.Session.Organization, new(scope.SpaceId), new(row.ServerId));
        Source = new(service, publisher.Session, row.SourceRevision, row.Id, identity);
        Audience = [new(row.RecipientAssignmentId, service,
            new AssignedAccount(recipient.Session.User, recipient.Session.Generation), DateTimeOffset.MaxValue)];
        Policy = new(this, this);
    }

    public static PublicationAuthority? TryCreate(PublicationScope scope, OrganizationPublication row,
        EligibleSource? current, TimeProvider time)
    {
        if (row.BindingId != scope.BindingId || row.WithdrawnAt != null || row.InvalidatedAt != null || current is null ||
            current.Snapshot.Server.Id.Value != row.ServerId || current.Snapshot.Server.SpaceId.Value != scope.SpaceId ||
            current.Snapshot.Revision != row.SourceRevision || current.Identity.Binding != row.ExecutionBinding ||
            current.Mode != row.Mode || current.PublisherNode != row.PublisherNode ||
            McpServerDefinition.Digest(current.Snapshot.Server) != row.DefinitionDigest ||
            scope.Participant(row.PublisherAssignmentId) is not { } publisher || publisher.AccountId != row.PublisherId ||
            publisher.Session.Generation != row.PublisherGeneration ||
            scope.Participant(row.ReviewerAssignmentId) is not { } reviewer || reviewer.AccountId != row.ReviewerId ||
            reviewer.Session.Generation != row.ReviewerGeneration ||
            scope.Participant(row.RecipientAssignmentId) is not { } recipient || recipient.AccountId != row.RecipientId ||
            recipient.Session.Generation != row.RecipientGeneration)
            return null;
        var result = new PublicationAuthority(scope, row, publisher, reviewer, recipient, current.Identity, time);
        return result.IsCurrent() ? result : null;
    }

    public bool IsCurrent()
    {
        var now = time.GetUtcNow();
        return scope.Directory.Resolve(scope.Owner.Session, now) is { Administrator: true } &&
               scope.Directory.Resolve(Publisher.Session, now) != null &&
               scope.Directory.Resolve(Reviewer.Session, now) != null &&
               scope.Directory.Resolve(Recipient.Session, now) != null;
    }

    public Task<OrganizationMember?> ResolveAsync(OrganizationSession actor, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(scope.Directory.Resolve(actor, time.GetUtcNow()));
    }

    public Task<AuthorityRevision> RevisionAsync(SharedService service, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(service == Source.Service && IsCurrent()
            ? new AuthorityRevision(scope.Directory.PolicyRevision, row.Version) : default);
    }

    public Task<Guid?> ResolveAsync(OrganizationSession actor, SharedService service,
        PublicationPermission permission, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<Guid?>(service != Source.Service ? null :
            actor == Publisher.Session && permission == PublicationPermission.Publish ? row.PublisherPermissionId :
            actor == Reviewer.Session && permission == PublicationPermission.Review ? row.ReviewerPermissionId : null);
    }

    // Reconstruct only from the immutable fields persisted at assignment/submission.
    // The policy compares this snapshot against the current server independently.
    public PublicationReview? Review()
    {
        if (row.CandidateId is not { } id) return null;
        var snapshot = new PublicationSnapshot(Source,
            row.PublisherNode is null ? null : new NodeId(row.PublisherNode), row.DefinitionDigest, Audience);
        return new(new(id, snapshot, row.PublisherPermissionId), row.Approved is not { } approved ? null :
            new(Reviewer.Session, row.ReviewerPermissionId, approved ? PublicationVerdict.Approve : PublicationVerdict.Reject));
    }
}
