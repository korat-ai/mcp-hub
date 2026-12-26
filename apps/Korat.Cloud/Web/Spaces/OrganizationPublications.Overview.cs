using System.Data;
using System.Text.Json.Serialization;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record PublicationMemberDto(Guid AssignmentId, Guid AccountId, string? DisplayName);
internal sealed record PublicationServerDto(string ServerId, Guid SourceRevision, string Name, string Mode, Guid? ProfileRevision);
internal sealed record PublicationManagedDto(Guid BindingId, string SpaceName,
    PublicationMemberDto[] Members, PublicationServerDto[] Sources);
internal sealed record PublicationSpaceOwnerDto(Guid AccountId, string? DisplayName);
internal sealed record PublicationRecoveryDto(string ServerId, bool OwnerAsPublisher,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? PublisherAssignmentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? ReviewerAssignmentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? RecipientAssignmentId);
internal sealed record PublicationWorkDto(Guid Id, Guid BindingId, string SpaceName, string Name, string Mode,
    Guid SourceRevision, Guid PublisherId, Guid ReviewerId, Guid RecipientId, string Status,
    bool CanSubmit, bool CanDecide, bool CanWithdraw, string? PublisherName, string? ReviewerName,
    string? RecipientName, Guid? ProfileRevision, string? RetainedSourceName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ReviewChanges = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublicationSpaceOwnerDto? SpaceOwner { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublicationRecoveryDto? Recovery { get; init; }
}
internal sealed record PublicationItemDto(Guid Id, string SpaceName, string Name, string Mode);
internal sealed record PublicationOverview(Guid AccountId, List<PublicationManagedDto> Managed,
    List<PublicationWorkDto> Work, List<PublicationItemDto> Catalog);

internal sealed partial class OrganizationPublications
{
    public async Task<PublicationOverview> OverviewAsync(SharingActor caller, CancellationToken ct) =>
        (await ReadAsync(caller, false, ct)).Overview;

    // The employee entry point never needs an inventory of assignments or
    // management work, even when the employee manages another binding.
    public async Task<List<PublicationItemDto>> CatalogAsync(SharingActor caller, CancellationToken ct) =>
        (await ReadAsync(caller, true, ct)).Overview.Catalog;

    private async Task<(PublicationOverview Overview, RequestCandidates? Requests)> ReadAsync(
        SharingActor caller, bool catalogOnly, CancellationToken ct,
        List<(RecipientPublication Resource, PublicationAuthority Authority)>? choices = null,
        MemberRequestLookup? lookup = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var account = caller.Identity.User.Value;
        var result = new PublicationOverview(account, [], [], []);
        foreach (var id in await EfOrganizationSharing.PublicationBindingIdsAsync(db, caller, ct))
        {
            var scope = await sharing.PublicationScopeAsync(db, caller, id, false, ct);
            if (scope is null) continue;
            var manager = !catalogOnly && scope.Owner.Matches(caller);
            var rows = await db.Set<OrganizationPublication>().AsNoTracking()
                .Where(p => p.BindingId == id && p.WithdrawnAt == null &&
                    ((p.RecipientId == account && p.Approved == true)
                     || !catalogOnly && (manager || p.PublisherId == account ||
                         p.ReviewerId == account && p.CandidateId != null)))
                .OrderBy(p => p.AssignedAt).ThenBy(p => p.Id).ToListAsync(ct);
            if (!manager && rows.Count == 0) continue;

            var permitted = manager ? null : rows.Select(p => p.ServerId).Distinct().ToArray();
            var sources = await CatalogSourcesAsync(db, scope, permitted, ct);

            if (manager)
                result.Managed.Add(new(id, scope.SpaceName,
                    scope.Members.OrderBy(m => m.Key).Select(m => new PublicationMemberDto(m.Key, m.Value.AccountId, m.Value.DisplayName)).ToArray(),
                    sources.Values.OrderBy(s => s.Snapshot.Server.DisplayName).ThenBy(s => s.Snapshot.Server.Id.Value)
                        .Select(s => new PublicationServerDto(s.Snapshot.Server.Id.Value, s.Snapshot.Revision,
                            s.Snapshot.Server.DisplayName, s.Mode, s.ProfileRevision)).ToArray()));

            foreach (var row in rows)
            {
                var current = sources.GetValueOrDefault(row.ServerId);
                var authority = PublicationAuthority.TryCreate(scope, row, current, clock);
                var publisher = authority?.Publisher.Matches(caller) == true;
                var reviewer = authority?.Reviewer.Matches(caller) == true;
                var now = clock.GetUtcNow();
                var mayWithdraw = !catalogOnly && CanWithdraw(scope, row, caller, now);
                if (!catalogOnly && (manager || publisher || mayWithdraw || reviewer && row.CandidateId != null))
                {
                    var status = authority is null ? "stale" : row.CandidateId is null ? "assigned"
                        : row.Approved is null ? "pending" : row.Approved.Value ? "approved" : "rejected";
                    var canDecide = reviewer && status == "pending";
                    var spaceOwner = canDecide && authority is { Owner: var owner }
                        ? new PublicationSpaceOwnerDto(owner.AccountId, owner.DisplayName) : null;
                    // The owner can prepare a fresh review only for the exact source
                    // already in Managed. The label may be masked independently.
                    var canPrepareRecovery = manager && authority is null && mayWithdraw &&
                        row.InvalidatedAt is null && current is not null && current.MatchesDefinition(scope, row);
                    var retainedSourceName = canPrepareRecovery
                        ? EfOrganizationSharing.DisplayLabel(current!.Snapshot.Server.DisplayName, row.ServerId) : null;
                    result.Work.Add(new(row.Id, id, scope.SpaceName,
                        authority is null ? "Unavailable service" : current!.Snapshot.Server.DisplayName,
                        row.Mode, row.SourceRevision, row.PublisherId, row.ReviewerId, row.RecipientId, status,
                        publisher && status == "assigned", canDecide,
                        mayWithdraw, authority?.Publisher.DisplayName,
                        authority?.Reviewer.DisplayName, authority?.Recipient.DisplayName,
                        row.PublisherNode == null ? null : row.ExecutionBinding, retainedSourceName)
                    {
                        SpaceOwner = spaceOwner,
                        Recovery = canPrepareRecovery ? RecoveryFor(scope, row, now) : null
                    });
                }

                if (authority != null && await authority.ForRecipientAsync(caller, ct) is { } resource)
                {
                    if (choices != null) choices.Add((resource, authority));
                    else result.Catalog.Add(resource.Listing.ToItem());
                }
            }
        }

        if (!catalogOnly) await AddReviewChangesAsync(db, result.Work, ct);
        var requests = lookup != null && choices is { Count: > 0 }
            ? await ReadRequestCandidatesAsync(db, caller, lookup,
                choices.Select(c => c.Resource.Listing.Id).ToArray(), ct)
            : null;
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return (result, requests);
    }

    private static PublicationRecoveryDto RecoveryFor(PublicationScope scope, OrganizationPublication row,
        DateTimeOffset now)
    {
        bool IsCurrent(Guid? assignment, Guid account, long generation) =>
            scope.Participant(assignment) is { } participant && participant.AccountId == account &&
            participant.Session.Generation == generation && scope.Directory.Resolve(participant.Session, now) is not null;

        Guid? CurrentAssignment(Guid? assignment, Guid account, long generation) =>
            assignment is not null && IsCurrent(assignment, account, generation) ? assignment : null;

        return new(row.ServerId,
            row.PublisherAssignmentId is null && IsCurrent(null, row.PublisherId, row.PublisherGeneration),
            CurrentAssignment(row.PublisherAssignmentId, row.PublisherId, row.PublisherGeneration),
            CurrentAssignment(row.ReviewerAssignmentId, row.ReviewerId, row.ReviewerGeneration),
            CurrentAssignment(row.RecipientAssignmentId, row.RecipientId, row.RecipientGeneration));
    }
}
