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
    private readonly EligibleSource current;
    private readonly TimeProvider time;
    public PublicationParticipant Owner => scope.Owner;
    public long AdministrationEpoch => scope.Directory.Members[Owner.Session.User].AdministrationEpoch;
    public OrganizationPublication Publication => row;
    public readonly PublicationParticipant Publisher;
    public readonly PublicationParticipant Reviewer;
    public readonly PublicationParticipant Recipient;
    public readonly PublicationSource Source;
    public readonly ImmutableArray<ServiceAssignment> Audience;
    public readonly PublicationReviewPolicy Policy;

    private PublicationAuthority(PublicationScope scope, OrganizationPublication row,
        PublicationParticipant publisher, PublicationParticipant reviewer, PublicationParticipant recipient,
        EligibleSource current, TimeProvider time)
    {
        this.scope = scope;
        this.row = row;
        this.current = current;
        this.time = time;
        Publisher = publisher;
        Reviewer = reviewer;
        Recipient = recipient;
        var service = new SharedService(publisher.Session.Organization, new(scope.SpaceId), new(row.ServerId));
        Source = new(service, publisher.Session, row.SourceRevision, row.Id, current.Identity);
        Audience = [new(row.RecipientAssignmentId, service,
            new AssignedAccount(recipient.Session.User, recipient.Session.Generation), DateTimeOffset.MaxValue)];
        Policy = new(this, this);
    }

    public static PublicationAuthority? TryCreate(PublicationScope scope, OrganizationPublication row,
        EligibleSource? current, TimeProvider time)
    {
        if (row.BindingId != scope.BindingId || row.WithdrawnAt != null || row.InvalidatedAt != null || current is null ||
            !current.MatchesDefinition(scope, row) ||
            scope.Participant(row.PublisherAssignmentId) is not { } publisher || publisher.AccountId != row.PublisherId ||
            publisher.Session.Generation != row.PublisherGeneration ||
            scope.Participant(row.ReviewerAssignmentId) is not { } reviewer || reviewer.AccountId != row.ReviewerId ||
            reviewer.Session.Generation != row.ReviewerGeneration ||
            scope.Participant(row.RecipientAssignmentId) is not { } recipient || recipient.AccountId != row.RecipientId ||
            recipient.Session.Generation != row.RecipientGeneration)
            return null;
        var result = new PublicationAuthority(scope, row, publisher, reviewer, recipient, current, time);
        return result.IsCurrent() ? result : null;
    }

    // Both catalogs and a fresh selection must pass the same review and
    // assignment checks. Neither management rights nor an invitation suffice.
    public Task<RecipientPublication?> ForRecipientAsync(SharingActor caller, CancellationToken ct) =>
        Recipient.Matches(caller) ? EligibleRecipientAsync(ct) : Task.FromResult<RecipientPublication?>(null);

    public Task<RecipientPublication?> ForBoundRecipientAsync(MemberServiceRequest request, CancellationToken ct) =>
        request.PublicationId == row.Id && request.BindingId == scope.BindingId &&
        request.OrganizationId == Recipient.Session.Organization.Value && request.SpaceId == scope.SpaceId &&
        request.ServerId == row.ServerId && request.AssignmentId == Recipient.AssignmentId &&
        request.EmployeeId == Recipient.AccountId && request.EmployeeLoginId == Recipient.LoginId &&
        request.MemberGeneration == Recipient.Session.Generation && Owner.AccountId != Recipient.AccountId
            ? EligibleRecipientAsync(ct) : Task.FromResult<RecipientPublication?>(null);

    // An owner reviews the employee's eligibility under the owner's own proof.
    // No employee browser session is loaded, retained or simulated.
    public Task<RecipientPublication?> ForOwnerReviewAsync(SharingActor caller, CancellationToken ct) =>
        Owner.Matches(caller) && Owner.AccountId != Recipient.AccountId
            ? EligibleRecipientAsync(ct) : Task.FromResult<RecipientPublication?>(null);

    // Validate the original audience without acting as the employee. For an
    // outstanding review the pure policy must still permit a decision. Its
    // return value is discarded and no verdict is written.
    internal async Task<bool> CountsTowardImpactAsync(CancellationToken ct)
    {
        if (row.Approved == true) return await EligibleRecipientAsync(ct) is not null;
        return Review() is { Decision: null } pending &&
            await Policy.DecideAsync(Reviewer.Session, pending.Candidate.Revision,
                PublicationVerdict.Approve, pending, Source, current.Snapshot.Server, Audience, ct) is not null;
    }

    private async Task<RecipientPublication?> EligibleRecipientAsync(CancellationToken ct)
    {
        if (row.Approved != true || row.DecidedAt is not { } approvedAt ||
            Recipient.AssignmentId is not { } assignment || assignment != row.RecipientAssignmentId ||
            scope.BindingId == Guid.Empty || string.IsNullOrWhiteSpace(scope.SpaceName) ||
            string.IsNullOrWhiteSpace(scope.OrganizationName)) return null;

        var server = current.Snapshot.Server;
        var view = await ReconcileAsync(ct);
        if (view.Review is not { } review || !await new SharedServiceAccess(this, time)
            .MayRequestAsync(Recipient.Session, server.SpaceId, view, ct)) return null;

        return new(new SpaceAssignment(scope.BindingId, assignment, Recipient.Session), Recipient.LoginId, review,
            new(Recipient.AccountId, row.Id, server.DisplayName, scope.SpaceName, scope.OrganizationName,
                current.Mode, review.Revision, approvedAt.ToUniversalTime()),
            Recipient.DisplayName, row.SourceRevision, row.ExecutionBinding, Owner.AccountId, Owner.DisplayName);
    }

    internal Task<ServicePolicyView> ReconcileAsync(CancellationToken ct) =>
        Policy.ReconcileAsync(Review(), Source,
            new ServicePolicyView(current.Snapshot.Server, null, false, Audience, null, null, null), ct);

    public bool IsCurrent() => IsCurrent(time.GetUtcNow());

    internal DateTimeOffset? CurrentUntil(DateTimeOffset now)
    {
        if (!IsCurrent(now)) return null;
        var limit = DateTimeOffset.MaxValue;
        foreach (var participant in new[] { Owner, Publisher, Reviewer, Recipient })
        {
            if (scope.Directory.CurrentUntil(participant.Session, now) is not { } deadline) return null;
            if (deadline < limit) limit = deadline;
        }
        return limit;
    }

    public bool IsCurrent(DateTimeOffset now)
    {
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
