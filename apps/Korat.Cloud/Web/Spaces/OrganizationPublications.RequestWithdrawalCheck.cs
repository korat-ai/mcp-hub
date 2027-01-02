using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private static bool ValidReceiptPair(MemberConsentDecision original, MemberConsentDecision fresh,
        MemberServiceRequest request, DateTimeOffset issuedAt) =>
        ValidReceipt(original, request, request.SubmittedAt) && ValidReceipt(fresh, request, issuedAt) &&
        original.AttemptId != fresh.AttemptId && original.Revision != fresh.Revision &&
        fresh.RequestDigest.All(char.IsAsciiHexDigitUpper) &&
        !string.Equals(original.RequestDigest, fresh.RequestDigest, StringComparison.OrdinalIgnoreCase);

    private static async Task<Dictionary<Guid, string>> WithdrawalChecksAsync(KoratDbContext db,
        Dictionary<Guid, MemberServiceRequest> withdrawn, CancellationToken ct)
    {
        if (withdrawn.Count == 0) return [];
        // During a rolling upgrade the inbox can predate both evidence tables.
        // Check once per snapshot, so a running host also notices an upgrade or
        // a rollback. Missing storage after its migration remains an error.
        var available = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberInvalidationObservations"') IS NOT NULL AS "Value"
            """).SingleAsync(ct);
        if (!available)
        {
            if ((await db.Database.GetAppliedMigrationsAsync(ct)).Contains("20261216115400_AddMemberRemovalHistory"))
                throw new InvalidOperationException("Member invalidation observation storage is missing.");
            return [];
        }

        var ids = withdrawn.Keys.ToArray();
        // An activation permanently consumes exactly one request. Keep it even
        // when evidence is missing, or a broken link could look like no issuance.
        var issued = from a in db.Set<MemberActivation>().AsNoTracking()
                     join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                     join grant in db.Grants on a.GrantId equals grant.Id into grants
                     from g in grants.DefaultIfEmpty()
                     join submission in db.Set<MemberConsentDecision>() on r.ConsentRevision equals submission.Revision into submissions
                     from original in submissions.DefaultIfEmpty()
                     join confirmation in db.Set<MemberConsentDecision>() on a.ConsentRevision equals confirmation.Revision into confirmations
                     from fresh in confirmations.DefaultIfEmpty()
                     where ids.Contains(a.RequestId)
                     select new
                     {
                         a.RequestId, a.IssuedAt, a.InvalidationCompletedAt, Original = original, Fresh = fresh,
                         ConsumerId = g == null ? null : g.ConsumerId,
                         ApprovedBy = g == null ? null : g.ApprovedByUserId,
                         Linked = a.Id != Guid.Empty && a.Version != Guid.Empty && a.ApprovedVersion != Guid.Empty &&
                             r.Id != Guid.Empty && r.Version != Guid.Empty && r.ReviewedVersion != null &&
                             r.ReviewedVersion != Guid.Empty && r.ReviewedVersion != r.Version &&
                             a.ApprovedVersion != r.ReviewedVersion && a.ApprovedVersion != r.Version &&
                             a.AccountId == r.EmployeeId && a.AssignmentId == r.AssignmentId &&
                             a.MemberGeneration == r.MemberGeneration &&
                             (a.ExpiresAt == MemberActivation.UntilRevoked || a.ExpiresAt == r.ExpiresAt) &&
                             r.DecidedAt != null && r.DecidedAt <= a.IssuedAt &&
                             a.RevokedAt != null && a.RevokedAt <= r.WithdrawnAt &&
                             g != null && g.MemberActivationId == a.Id &&
                             g.Status == GrantStatus.Revoked && g.RevokedAt == a.RevokedAt &&
                             g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId && g.ApprovedAt == r.DecidedAt &&
                             g.ApprovedDefinitionDigest == r.DefinitionDigest,
                         // Each unique receipt belongs to exactly one role, even across requests.
                         Reused = db.Set<MemberServiceRequest>().Any(x => x.ConsentRevision == a.ConsentRevision) ||
                             db.Set<MemberActivation>().Any(x => x.ConsentRevision == r.ConsentRevision),
                         Covered = db.Set<MemberOpeningCoverage>().Any(h => h.ActivationId == a.Id &&
                             h.GrantId == a.GrantId && h.ActivationVersion != Guid.Empty && h.ActivationVersion != a.Version),
                         HistoryGap = db.Set<MemberInvalidationObservation>().Any(o => o.ActivationId == a.Id &&
                             (o.OrganizationId != r.OrganizationId ||
                              a.InvalidationCompletedAt == null && (o.HistoryIncomplete || o.Reason == "history")))
                     };
        var checks = ids.ToDictionary(id => id, _ => "no_grants");
        await foreach (var row in issued.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
        {
            var request = withdrawn[row.RequestId];
            var consumer = SpaceMcpConsumerIdentity.DeriveOAuth(request.ClientId, new(request.EmployeeId), new(request.SpaceId));
            var reviewed = !row.Reused && row.Original is { } original && row.Fresh is { } fresh &&
                ValidReceiptPair(original, fresh, request, row.IssuedAt);
            // An earlier retirement may already have completed. A worker's
            // latest observation alone never establishes that result.
            checks[row.RequestId] = !row.Linked || !reviewed || !row.Covered || row.HistoryGap ||
                row.ConsumerId != consumer.Value || row.ApprovedBy != request.OwnerId.ToString("N") ||
                row.InvalidationCompletedAt == DateTimeOffset.MaxValue
                ? "incomplete" : row.InvalidationCompletedAt is null ? "pending" : "completed";
        }
        return checks;
    }
}
