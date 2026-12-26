using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public sealed record MemberPublicationImpact(int ApprovedPublications, int OtherRecipients, int PendingReviews);

// The web catalog owns source and approval eligibility. Give it only the bounded
// inputs of this read, never a session for another employee or a new capability.
public delegate Task<IReadOnlySet<Guid>> CurrentPublicationIds(KoratDbContext db, PublicationScope scope,
    IReadOnlyList<OrganizationPublication> candidates, TimeProvider clock, CancellationToken ct);

public sealed partial class EfOrganizationSharing
{
    // Keep the optional preview bounded even for a company-wide reviewer.
    // If any bound is exceeded, no partial count is safe to display.
    private const int ImpactPublicationLimit = 512;
    private const int ImpactBindingLimit = 8;

    private async Task<MemberPublicationImpact?> EstimateImpactAsync(KoratDbContext db, MemberReview review,
        CurrentPublicationIds current, CancellationToken ct)
    {
        var (row, directory, _, member, view) = review;
        if (!db.Database.IsNpgsql() ||
            (directory.State.SnapshotRevision > 0 && !directory.HasCurrentSnapshot(clock.GetUtcNow()))) return null;

        // The administrator need not belong to the Space. Restrict by organization
        // and the indexed publisher/reviewer columns before loading any assignments.
        // As in the catalog, use the submitted candidate and verdict. Independent
        // writers' wall clocks can disagree about the order of those transitions.
        var target = view.MemberId;
        var generation = member.Generation;
        var candidates = await (
            from p in db.Set<OrganizationPublication>().AsNoTracking()
            join b in db.Set<SharingBinding>().AsNoTracking() on p.BindingId equals b.Id
            where b.OrganizationId == row.Id && b.DetachedAt == null && p.RecipientId != target &&
                p.WithdrawnAt == null && p.InvalidatedAt == null && p.CandidateId != null &&
                p.SubmittedAt != null &&
                ((p.Approved == true && p.DecidedAt != null) ||
                 (p.Approved == null && p.DecidedAt == null)) &&
                ((p.PublisherId == target && p.PublisherGeneration == generation) ||
                 (p.ReviewerId == target && p.ReviewerGeneration == generation))
            orderby p.Id
            select new { Binding = b, Publication = p })
            .Take(ImpactPublicationLimit + 1).ToListAsync(ct);
        if (candidates.Count > ImpactPublicationLimit) return null;
        var groups = candidates.GroupBy(c => c.Binding.Id).ToArray();
        if (groups.Length > ImpactBindingLimit) return null;

        var approved = 0;
        var pending = 0;
        var recipients = new HashSet<Guid>();
        foreach (var group in groups)
        {
            var publications = group.Select(c => c.Publication).ToArray();
            var assignments = publications.SelectMany(p =>
                new Guid?[] { p.PublisherAssignmentId, p.ReviewerAssignmentId, p.RecipientAssignmentId })
                .OfType<Guid>().Distinct().ToArray();
            var scope = await BuildPublicationScopeAsync(db, group.First().Binding, directory.Configuration.Issuer,
                false, null, ct, assignments);
            if (scope is null) continue;
            var currentIds = await current(db, scope, publications, clock, ct);
            // The join is one-to-one on the binding PK, and a row has a single
            // recipient even if this employee has other roles on other rows.
            foreach (var p in publications)
            {
                if (!currentIds.Contains(p.Id)) continue;
                if (p.Approved is null) pending++;
                else
                {
                    approved++;
                    recipients.Add(p.RecipientId);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(approved, recipients.Count, pending);
    }
}
