using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record PublicationMemberDto(Guid AssignmentId, Guid AccountId, string? DisplayName);
internal sealed record PublicationServerDto(string ServerId, Guid SourceRevision, string Name, string Mode, Guid? ProfileRevision);
internal sealed record PublicationManagedDto(Guid BindingId, string SpaceName,
    PublicationMemberDto[] Members, PublicationServerDto[] Sources);
internal sealed record PublicationWorkDto(Guid Id, Guid BindingId, string SpaceName, string Name, string Mode,
    Guid SourceRevision, Guid PublisherId, Guid ReviewerId, Guid RecipientId, string Status,
    bool CanSubmit, bool CanDecide, bool CanWithdraw, string? PublisherName, string? ReviewerName,
    string? RecipientName, Guid? ProfileRevision);
internal sealed record PublicationItemDto(Guid Id, string SpaceName, string Name, string Mode);
internal sealed record PublicationOverview(Guid AccountId, List<PublicationManagedDto> Managed,
    List<PublicationWorkDto> Work, List<PublicationItemDto> Catalog);

internal sealed partial class OrganizationPublications
{
    public Task<PublicationOverview> OverviewAsync(SharingActor caller, CancellationToken ct) =>
        ReadAsync(caller, false, ct);

    // The employee entry point never needs an inventory of assignments or
    // management work, even when the employee manages another binding.
    public async Task<List<PublicationItemDto>> CatalogAsync(SharingActor caller, CancellationToken ct) =>
        (await ReadAsync(caller, true, ct)).Catalog;

    private async Task<PublicationOverview> ReadAsync(SharingActor caller, bool catalogOnly, CancellationToken ct)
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
            var sources = new Dictionary<string, EligibleSource>(StringComparer.Ordinal);
            var candidates = await PublicationSourceReader.ReadForCatalogAsync(db, new(scope.SpaceId), permitted, ct);
            var profiles = candidates.Any(c => c.Server.Transport == "Stdio")
                ? await ProfilesAsync(db, scope, permitted, null, ct) : null;
            foreach (var candidate in candidates)
            {
                var source = Identify(scope, candidate, profiles);
                if (source != null) sources.Add(candidate.Server.Id.Value, source);
            }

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
                var mayWithdraw = !catalogOnly && CanWithdraw(scope, row, caller, clock.GetUtcNow());
                if (!catalogOnly && (manager || publisher || mayWithdraw || reviewer && row.CandidateId != null))
                {
                    var status = authority is null ? "stale" : row.CandidateId is null ? "assigned"
                        : row.Approved is null ? "pending" : row.Approved.Value ? "approved" : "rejected";
                    result.Work.Add(new(row.Id, id, scope.SpaceName,
                        authority is null ? "Unavailable service" : current!.Snapshot.Server.DisplayName,
                        row.Mode, row.SourceRevision, row.PublisherId, row.ReviewerId, row.RecipientId, status,
                        publisher && status == "assigned", reviewer && status == "pending",
                        mayWithdraw, authority?.Publisher.DisplayName,
                        authority?.Reviewer.DisplayName, authority?.Recipient.DisplayName,
                        row.PublisherNode == null ? null : row.ExecutionBinding));
                }

                if (row.Approved != true || authority is null || !authority.Recipient.Matches(caller)) continue;
                // An active invitation alone never makes a service visible. Resolve
                // both the live approval and the exact assignment path on every read.
                var server = current!.Snapshot.Server;
                var view = await authority.Policy.ReconcileAsync(authority.Review(), authority.Source,
                    new ServicePolicyView(server, null, false, authority.Audience, null, null, null), ct);
                if (await new SharedServiceAccess(authority, clock).MayRequestAsync(
                    authority.Recipient.Session, server.SpaceId, view, ct))
                    result.Catalog.Add(new(row.Id, scope.SpaceName, server.DisplayName, current.Mode));
            }
        }

        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
