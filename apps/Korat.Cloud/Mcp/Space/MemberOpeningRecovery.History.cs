using System.Data;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

internal sealed partial class MemberOpeningRecovery
{
    internal enum OpeningHistory { Unknown, AwaitingRetirement, NoOpenings, Recorded }

    // HasHandles controls the next page, including cleanup of older openings.
    // Only NoOpenings asserts a known zero. None of these observations is a
    // terminal decision for the job.
    internal sealed record OpeningSummary(OpeningHistory History, bool HasHandles);

    private static async Task<MemberOpeningCoverage?> ReadCoverageAsync(KoratDbContext db,
        Guid activationId, CancellationToken ct)
    {
        var absent = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberOpeningCoverages"') IS NULL AS "Value"
            """).SingleAsync(ct);
        if (absent && (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() is
            "20261215130702_AddMemberPublisherStops" or "20261215175826_AddMemberHttpExecutions" or
            "20261215231604_AddMemberResponseWrites" or "20261216001154_AddMemberReceiverStops" or
            "20261216011859_AddMemberConsumerRegistrations" or "20261216083716_AddMemberTransferAttempts")
            return null;
        return await db.Set<MemberOpeningCoverage>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.ActivationId == activationId, ct);
    }

    // Inspect once per completed grant scan, including a pass with no rows.
    // A fresh snapshot keeps the activation, its original counter and both
    // directions of session ownership together. Do not await peers here.
    internal static async Task<OpeningSummary> InspectOpeningsAsync(KoratDbContext db, Guid organizationId,
        Guid activationId, string grantId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var target = await ReadTargetAsync(db, organizationId, activationId, grantId, ct);
        var result = target is null ? new OpeningSummary(OpeningHistory.Unknown, false)
            : await target.InspectAsync(db, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private sealed record HandleCounts(long Total, long Exact);

    internal sealed partial class OriginalTarget
    {
        internal async Task<OpeningSummary> InspectAsync(KoratDbContext db, CancellationToken ct)
        {
            if (coverage is null || coverage.GrantId != activation.GrantId ||
                coverage.ActivationVersion == Guid.Empty ||
                (activation.RevokedAt is null) != (activation.Version == coverage.ActivationVersion))
            {
                var any = await db.Set<MemberHandleIntent>().AnyAsync(h => h.ActivationId == activation.Id &&
                    h.GrantId == activation.GrantId, ct);
                return new(OpeningHistory.Unknown, any);
            }

            // Count parents before joining children. One opening may own
            // hundreds of backend sessions and cross several worker pages.
            var pin = OriginalPin(activation, request, client, approvedAt, coverage.ActivationVersion);
            var counts = await db.Database.SqlQuery<HandleCounts>($"""
                SELECT COUNT(*) AS "Total",
                       COUNT(*) FILTER (WHERE h."GrantId" = {activation.GrantId}
                           AND h."ActivationVersion" = {coverage.ActivationVersion}
                           AND h."Stamp" = {pin.Stamp} AND h."ConsumerId" = {client.Consumer.Value}
                           AND isfinite(h."CreatedAt") AND h."CreatedAt" >= {activation.IssuedAt}
                           AND h."CreatedAt" < {activation.PathExpiresAt} AND h."CreatedAt" < {activation.ExpiresAt})
                           AS "Exact"
                FROM "MemberHandleIntents" h WHERE h."ActivationId" = {activation.Id}
                """).SingleAsync(ct);
            var hasHandles = counts.Total > 0;
            if (counts.Total != counts.Exact || counts.Total != coverage.HandleCount)
                return new(OpeningHistory.Unknown, hasHandles);

            // Even a terminal session can be missing its original opening.
            // Seek by grant alone first. Filtering this outer set by employee
            // or server could quietly discard the very mismatch we need.
            var disputed = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM "Sessions" s
                    WHERE s."GrantId" = {activation.GrantId} AND NOT EXISTS (
                        SELECT 1 FROM "MemberBackendIntents" b
                        JOIN "MemberHandleIntents" h ON h."Handle" = b."Handle"
                        WHERE b."SessionId" = s."Id" AND h."ActivationId" = {activation.Id}
                          AND s."AgentClientId" = h."ConsumerId" AND s."SpaceId" = {request.SpaceId}
                          AND s."McpServerId" = {request.ServerId}
                          AND s."ClientNodeId" = {WellKnownNodeIds.AggregatorSentinelNodeId}
                          AND s."AgentConnectionId" = {ConnectionId.AggregatorPrefix} || h."Handle"
                          AND s."PublisherNodeId" = b."PublisherNodeId"
                    )
                ) OR EXISTS (
                    SELECT 1 FROM "MemberHandleIntents" h
                    JOIN "MemberBackendIntents" b ON b."Handle" = h."Handle"
                    LEFT JOIN "Sessions" s ON s."Id" = b."SessionId"
                    WHERE h."ActivationId" = {activation.Id} AND (
                        b."PublisherNodeId" <> {publisherNode} OR b."Transport" <> {transport}
                        OR b."ExecutionBinding" <> {request.ExecutionBinding}
                        OR b."DefinitionDigest" <> {request.DefinitionDigest} OR b."CreatedAt" < h."CreatedAt"
                        OR NOT isfinite(b."CreatedAt") OR b."CreatedAt" >= {activation.PathExpiresAt}
                        OR b."CreatedAt" >= {activation.ExpiresAt}
                        OR (s."Id" IS NOT NULL AND s."GrantId" IS DISTINCT FROM h."GrantId"))
                ) AS "Value"
                """).SingleAsync(ct);
            if (disputed) return new(OpeningHistory.Unknown, hasHandles);

            // Closed assignments may enter recovery before retirement.
            // The grant is still active at that point, even for an empty set.
            if (activation.RevokedAt is null)
                return new(OpeningHistory.AwaitingRetirement, hasHandles);
            return new(hasHandles ? OpeningHistory.Recorded : OpeningHistory.NoOpenings, hasHandles);
        }
    }
}
