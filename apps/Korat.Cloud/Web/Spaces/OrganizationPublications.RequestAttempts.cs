using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The opening is reserved before the receiver starts. A positive match
    // proves one attempt on this approval, never delivery or current access.
    private static async Task<Dictionary<Guid, DateTimeOffset>> RecordedConnectionAttemptsAsync(
        KoratDbContext db, Dictionary<Guid, MemberServiceRequest> confirmed, DateTimeOffset readAt, CancellationToken ct)
    {
        if (confirmed.Count == 0) return [];
        var available = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberHandleIntents"') IS NOT NULL AS "Value"
            """).SingleAsync(ct);
        if (!available)
        {
            if ((await db.Database.GetAppliedMigrationsAsync(ct)).Contains("20261214210412_AddMemberOpenIntents"))
                throw new InvalidOperationException("Member opening storage is missing.");
            return [];
        }

        var ids = confirmed.Keys.ToArray();
        var candidates = from a in db.Set<MemberActivation>()
                         join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                         join g in db.Grants on a.GrantId equals g.Id
                         join original in db.Set<MemberConsentDecision>() on r.ConsentRevision equals original.Revision
                         join fresh in db.Set<MemberConsentDecision>() on a.ConsentRevision equals fresh.Revision
                         where ids.Contains(a.RequestId) && a.Id != Guid.Empty && a.Version != Guid.Empty &&
                             a.ApprovedVersion == r.Version && a.AccountId == r.EmployeeId &&
                             a.AssignmentId == r.AssignmentId && a.MemberGeneration == r.MemberGeneration &&
                             (a.ExpiresAt == MemberActivation.UntilRevoked || a.ExpiresAt == r.ExpiresAt) &&
                             a.PathExpiresAt > readAt && a.ExpiresAt > readAt &&
                             a.IssuedAt >= r.DecidedAt && a.IssuedAt <= readAt && a.RevokedAt == null &&
                             a.RevocationReason == null && a.InvalidationCompletedAt == null &&
                             g.MemberActivationId == a.Id && g.Status == GrantStatus.Active &&
                             g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId && g.ApprovedAt == r.DecidedAt &&
                             g.ApprovedDefinitionDigest == r.DefinitionDigest && g.CreatedFromAccessRequestId == null &&
                             g.RevokedAt == null && g.RevokedByUserId == null &&
                             !db.Set<MemberServiceRequest>().Any(x => x.ConsentRevision == a.ConsentRevision) &&
                             !db.Set<MemberActivation>().Any(x => x.ConsentRevision == r.ConsentRevision)
                         select new { Activation = a, Original = original, Fresh = fresh,
                             g.ConsumerId, g.ApprovedByUserId, g.ApprovedAt };

        var expected = new List<(Guid ActivationId, string Stamp, Guid RequestId, DateTimeOffset Until)>();
        await foreach (var row in candidates.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
        {
            var a = row.Activation;
            var request = confirmed[a.RequestId];
            if (!ValidIntent(new(request.Resource, request.RedirectDigest, request.OfflineAccess)) ||
                !ValidReceiptPair(row.Original, row.Fresh, request, a.IssuedAt)) continue;
            var client = new MemberClient(new(new(request.OrganizationId), new(a.AccountId), a.MemberGeneration),
                new(request.SpaceId), request.ClientId);
            if (row.ConsumerId != client.Consumer.Value || row.ApprovedByUserId != request.OwnerId.ToString("N")) continue;
            var pin = MemberOpeningRecovery.OriginalPin(a, request, client, row.ApprovedAt, a.Version);
            expected.Add((a.Id, pin.Stamp, request.Id, a.PathExpiresAt));
        }
        if (expected.Count == 0) return [];

        // Match each reconstructed stamp only to its own activation. Avoid
        // loading handle histories or issuing a separate query per request.
        var activations = expected.Select(e => e.ActivationId).ToArray();
        var stamps = expected.Select(e => e.Stamp).ToArray();
        var matches = await db.Database.SqlQuery<Guid>($"""
            SELECT a."Id" AS "Value"
            FROM unnest({activations}, {stamps}) AS expected(id, stamp)
            JOIN "MemberActivations" a ON a."Id" = expected.id
            JOIN "Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
            WHERE EXISTS (
                SELECT 1 FROM "MemberHandleIntents" h
                WHERE h."ActivationId" = a."Id" AND h."GrantId" = a."GrantId"
                  AND h."ActivationVersion" = a."Version" AND h."ConsumerId" = g."AgentClientId"
                  AND h."Stamp" = expected.stamp AND h."CreatedAt" >= a."IssuedAt" AND h."CreatedAt" <= {readAt}
            )
            """).ToHashSetAsync(ct);
        return expected.Where(e => matches.Contains(e.ActivationId)).ToDictionary(e => e.RequestId, e => e.Until);
    }
}
