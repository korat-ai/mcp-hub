using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// Only the two short database transactions below lock the schedule. A slow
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

    internal async Task<bool> SaveAsync(MemberInvalidationProgress item, TimeSpan delay, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Lock in the trigger's order before testing expiry. A WHERE clause
        // can run before UPDATE waits for a row lock and won't necessarily
        // run again if the previous holder released the row unchanged.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "OrganizationId" FROM "MemberInvalidationSchedules"
            WHERE "OrganizationId" = {item.OrganizationId} FOR UPDATE;
            SELECT "ActivationId" FROM "MemberInvalidationProgress"
            WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId} FOR UPDATE
            """, ct);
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
