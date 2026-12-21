using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private static async Task AddReviewChangesAsync(KoratDbContext db, List<PublicationWorkDto> work,
        CancellationToken ct)
    {
        // Only current, pending reviewers passed the authority check in ReadAsync.
        var pending = work.Where(item => item.CanDecide).Select(item => item.Id).ToArray();
        if (pending.Length == 0) return;

        var publications = db.Set<OrganizationPublication>().AsNoTracking();
        var withdrawn = publications.Where(p => p.WithdrawnAt != null);
        var comparisons = await (
            from current in publications
            where pending.Contains(current.Id)
            // Match the active publication's unique slot before checking eligibility.
            // A different reviewer or an abandoned assignment breaks the chain.
            from previous in withdrawn.Where(p => p.BindingId == current.BindingId &&
                    p.ServerId == current.ServerId && p.RecipientId == current.RecipientId)
                .OrderByDescending(p => p.WithdrawnAt).Take(1)
            where previous.InvalidatedAt == null && previous.Approved != null &&
                previous.CandidateId != null && previous.CandidateId != Guid.Empty &&
                previous.AssignedAt <= previous.SubmittedAt && previous.SubmittedAt <= previous.DecidedAt &&
                previous.DecidedAt <= previous.WithdrawnAt && previous.WithdrawnAt <= current.AssignedAt &&
                current.AssignedAt <= current.SubmittedAt &&
                previous.PublisherId == current.PublisherId &&
                previous.PublisherAssignmentId == current.PublisherAssignmentId &&
                previous.PublisherGeneration == current.PublisherGeneration &&
                previous.ReviewerId == current.ReviewerId &&
                previous.ReviewerAssignmentId == current.ReviewerAssignmentId &&
                previous.ReviewerGeneration == current.ReviewerGeneration &&
                previous.RecipientAssignmentId == current.RecipientAssignmentId &&
                previous.RecipientGeneration == current.RecipientGeneration &&
                previous.SourceRevision != Guid.Empty && previous.DefinitionDigest.Length == McpServerDefinition.DigestHexLength &&
                (previous.Mode == "anonymousHttp" && previous.PublisherNode == null &&
                    previous.ExecutionBinding == previous.SourceRevision ||
                 previous.Mode == "localProfile" && previous.PublisherNode != null &&
                    previous.ExecutionBinding != Guid.Empty)
            // Never use a random publication ID to resolve a tie or overlap.
            where !withdrawn.Any(other => other.BindingId == current.BindingId &&
                other.ServerId == current.ServerId && other.RecipientId == current.RecipientId &&
                other.Id != previous.Id && (other.WithdrawnAt >= previous.WithdrawnAt ||
                    other.WithdrawnAt > previous.AssignedAt || other.AssignedAt >= previous.AssignedAt ||
                    other.DecidedAt >= previous.DecidedAt))
            select new
            {
                current.Id,
                Source = previous.SourceRevision != current.SourceRevision,
                Definition = previous.DefinitionDigest != current.DefinitionDigest,
                ExecutionMode = previous.Mode != current.Mode,
                LocalProfile = previous.Mode == "localProfile" && current.Mode == "localProfile" &&
                    previous.ExecutionBinding != current.ExecutionBinding
            }).ToDictionaryAsync(item => item.Id, ct);

        for (var i = 0; i < work.Count; i++)
        {
            var item = work[i];
            if (!comparisons.TryGetValue(item.Id, out var comparison)) continue;
            List<string> changes = [];
            if (comparison.Source) changes.Add("source");
            if (comparison.Definition) changes.Add("definition");
            if (comparison.ExecutionMode) changes.Add("executionMode");
            if (comparison.LocalProfile) changes.Add("localProfile");
            work[i] = item with { ReviewChanges = changes.ToArray() };
        }
    }
}
