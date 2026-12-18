using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// Claim, retirement and checkpointing use short database transactions. A slow
// peer can occupy a claim on one activation, never a lock on its organization.
internal sealed class MemberInvalidationQueue(IDbContextFactory<KoratDbContext> databases)
{
    internal async Task<MemberInvalidationProgress?> ClaimAsync(TimeSpan lifetime, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var organizations = await db.Database.SqlQueryRaw<Guid>("""
            SELECT "OrganizationId" AS "Value" FROM "MemberInvalidationSchedules"
            WHERE "DueAt" <= statement_timestamp()
            ORDER BY "DueAt", "OrganizationId" LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToArrayAsync(ct);
        if (organizations.Length == 0) return null;
        var organization = organizations.Single();
        var items = await db.Set<MemberInvalidationProgress>().FromSql($"""
            UPDATE "MemberInvalidationProgress"
            SET "ClaimId" = {Guid.NewGuid()}, "DueAt" = clock_timestamp() + {lifetime}
            WHERE "ActivationId" = (
                SELECT "ActivationId" FROM "MemberInvalidationProgress"
                WHERE "OrganizationId" = {organization} AND "DueAt" <= statement_timestamp()
                ORDER BY "DueAt", "ActivationId" LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            RETURNING *
            """).AsNoTracking().ToArrayAsync(ct);

        // Yield even if the worker crashes before saving its first page.
        await RescheduleAsync(db, organization, ct);
        await tx.CommitAsync(ct);
        return items.SingleOrDefault();
    }

    private static Task LockCheckpointAsync(KoratDbContext db, MemberInvalidationProgress item, CancellationToken ct)
    {
        // Lock in the trigger's order before testing expiry. A WHERE clause
        // can run before UPDATE waits for a row lock and won't necessarily
        // run again if the previous holder released the row unchanged.
        return db.Database.ExecuteSqlAsync($"""
            SELECT "OrganizationId" FROM "MemberInvalidationSchedules"
            WHERE "OrganizationId" = {item.OrganizationId} FOR UPDATE;
            SELECT "ActivationId" FROM "MemberInvalidationProgress"
            WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId} FOR UPDATE
            """, ct);
    }

    internal static IQueryable<MemberInvalidationProgress> Owned(KoratDbContext db, MemberInvalidationProgress item) =>
        db.Set<MemberInvalidationProgress>().FromSql($"""
            SELECT * FROM "MemberInvalidationProgress"
            WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId}
              AND "ClaimId" = {item.ClaimId} AND "DueAt" > clock_timestamp()
            """);

    // The caller must roll back the entire decision if the lease changed.
    // Check database time again after waiting for both checkpoint locks.
    internal static async Task<bool> FinishClaimAsync(KoratDbContext db, MemberInvalidationProgress item,
        CancellationToken ct)
    {
        await LockCheckpointAsync(db, item, ct);
        var removed = await db.Database.ExecuteSqlAsync($"""
            DELETE FROM "MemberInvalidationProgress"
            WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId}
              AND "ClaimId" = {item.ClaimId} AND "DueAt" > clock_timestamp()
            """, ct);
        if (removed != 1) return false;
        var empty = await db.Database.ExecuteSqlAsync($"""
            DELETE FROM "MemberInvalidationSchedules"
            WHERE "OrganizationId" = {item.OrganizationId} AND NOT EXISTS (
                SELECT 1 FROM "MemberInvalidationProgress" WHERE "OrganizationId" = {item.OrganizationId})
            """, ct);
        if (empty == 0) await RescheduleAsync(db, item.OrganizationId, ct);
        return true;
    }

    // Retirement happens once. All writers run after the enqueue trigger
    // has locked the schedule. A worker that retired this approval may keep
    // its lease. A competing writer must fence any page started earlier.
    internal static async Task ReleasePriorScanAsync(KoratDbContext db, Guid organization, Guid activation, CancellationToken ct)
    {
        if (await ResetScanAsync(db, organization, activation, null, ct) != 1)
            throw new SharingRejected(SharingFailure.Conflict);
    }

    internal static async Task<bool> RestartClaimedScanAsync(KoratDbContext db,
        MemberInvalidationProgress item, CancellationToken ct)
    {
        if (item.ClaimId is null) return false;
        await LockCheckpointAsync(db, item, ct);
        // The trigger brought the schedule forward, but the existing work
        // item is leased. Restore the next due time even if we stop here.
        await RescheduleAsync(db, item.OrganizationId, ct);
        return await ResetScanAsync(db, item.OrganizationId, item.ActivationId, item.ClaimId, ct) == 1;
    }

    private static Task<int> ResetScanAsync(KoratDbContext db, Guid organization, Guid activation,
        Guid? claimId, CancellationToken ct)
    {
        var keepClaim = claimId.HasValue;
        return db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberInvalidationProgress"
            SET "ClaimId" = {claimId},
                "DueAt" = CASE WHEN {keepClaim} THEN "DueAt" ELSE statement_timestamp() END,
                "BackendNext" = FALSE, "RegistryDone" = FALSE, "BackendDone" = FALSE,
                "RegistryGeneration" = NULL, "RegistryAfter" = 0, "RegistryThrough" = 0,
                "BackendAfter" = NULL, "BackendThrough" = NULL
            WHERE "OrganizationId" = {organization} AND "ActivationId" = {activation}
              AND (NOT {keepClaim} OR ("ClaimId" = {claimId} AND "DueAt" > clock_timestamp()))
            """, ct);
    }

    internal async Task<bool> SaveAsync(MemberInvalidationProgress item, TimeSpan delay, CancellationToken ct,
        MemberInvalidationDecision? observation = null)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Sample the end of verification before waiting on the checkpoint.
        // Never derive this from the next retry or the claiming node's clock.
        var checkedAt = observation is null ? null : await ObservationTimeAsync(db, ct);
        await LockCheckpointAsync(db, item, ct);
        if (checkedAt is { } at)
        {
            // Keep the claim locked through the upsert. The UPDATE below checks
            // expiry again, so even a wait on the observation rolls back both.
            var reason = observation switch
            {
                MemberInvalidationDecision.History => "history",
                MemberInvalidationDecision.Confirmation => "confirmation",
                MemberInvalidationDecision.Timeout => "timeout",
                MemberInvalidationDecision.Checking => "checking",
                _ => throw new ArgumentOutOfRangeException(nameof(observation))
            };
            var written = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberInvalidationObservations"
                    ("ActivationId", "OrganizationId", "CheckedAt", "Reason", "HistoryIncomplete")
                SELECT w."ActivationId", w."OrganizationId", {at}, {reason}, {observation == MemberInvalidationDecision.History}
                FROM "MemberInvalidationProgress" w
                JOIN "MemberActivations" a ON a."Id" = w."ActivationId"
                JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId" AND r."OrganizationId" = w."OrganizationId"
                WHERE w."OrganizationId" = {item.OrganizationId} AND w."ActivationId" = {item.ActivationId}
                    AND w."ClaimId" = {item.ClaimId} AND w."DueAt" > clock_timestamp()
                    AND a."InvalidationCompletedAt" IS NULL
                ON CONFLICT ("ActivationId") DO UPDATE
                SET "CheckedAt" = EXCLUDED."CheckedAt", "Reason" = EXCLUDED."Reason",
                    "HistoryIncomplete" = "MemberInvalidationObservations"."HistoryIncomplete" OR EXCLUDED."HistoryIncomplete"
                WHERE "MemberInvalidationObservations"."OrganizationId" = EXCLUDED."OrganizationId"
                """, ct);
            if (written != 1) return false;
        }
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberInvalidationProgress"
            SET "ClaimId" = NULL, "DueAt" = clock_timestamp() + {delay},
                "BackendNext" = {item.BackendNext}, "RegistryDone" = {item.RegistryDone},
                "BackendDone" = {item.BackendDone}, "RegistryGeneration" = {item.RegistryGeneration},
                "RegistryAfter" = {item.RegistryAfter}, "RegistryThrough" = {item.RegistryThrough},
                "BackendAfter" = {item.BackendAfter}, "BackendThrough" = {item.BackendThrough}
            WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId}
              AND "ClaimId" = {item.ClaimId} AND "DueAt" > clock_timestamp()
            """, ct);
        if (changed != 1) return false;

        await RescheduleAsync(db, item.OrganizationId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task<DateTimeOffset?> ObservationTimeAsync(KoratDbContext db, CancellationToken ct)
    {
        var at = await db.Database.SqlQueryRaw<DateTimeOffset?>("""
            SELECT clock_timestamp() AS "Value" WHERE to_regclass('"MemberInvalidationObservations"') IS NOT NULL
            """).SingleOrDefaultAsync(ct);
        // Older recovery nodes may run before the migration job. A missing
        // table on an upgraded database is an error, not an older schema.
        if (at is not null || (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() is
            "20261215130702_AddMemberPublisherStops" or "20261215175826_AddMemberHttpExecutions" or
            "20261215231604_AddMemberResponseWrites" or "20261216001154_AddMemberReceiverStops" or
            "20261216011859_AddMemberConsumerRegistrations" or "20261216083716_AddMemberTransferAttempts" or
            "20261216092700_AddMemberOpeningCoverage")
            return at;
        throw new InvalidOperationException("Member invalidation observation storage is missing.");
    }

    // The oldest outstanding page orders work WITHIN the organization.
    // Outside it, move a backlogged organization behind already due peers.
    // This separate statement observes the progress update in this transaction.
    private static Task RescheduleAsync(KoratDbContext db, Guid organization, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberInvalidationSchedules" SET "DueAt" = GREATEST(clock_timestamp(), (
                SELECT "DueAt" FROM "MemberInvalidationProgress"
                WHERE "OrganizationId" = {organization} ORDER BY "DueAt", "ActivationId" LIMIT 1
            )) WHERE "OrganizationId" = {organization}
            """, ct);
}
