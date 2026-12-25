using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

// Only the disposable installation provisions these rows. The slot is an address
// for coordination; the existing authorization and original request establish ownership.
internal sealed record MemberToolBudget(Guid OrganizationId, int Slot)
{
    internal static async Task<MemberToolBudget> ForActivationAsync(KoratDbContext db, Guid installationId,
        Guid activationId, CancellationToken ct)
    {
        var budget = await db.Database.SqlQuery<MemberToolBudget>($"""
            SELECT b."OrganizationId", b."Slot"
            FROM public."SyntheticEmployeeMaintenanceKeys" k
            JOIN public."SyntheticEmployeeBudgets" b ON b."OrganizationId" = k."BudgetOrganizationId"
                AND b."InstallationId" = k."InstallationId"
            WHERE k."ActivationId" = {activationId} AND k."InstallationId" = {installationId}
                AND k."InstallationId" = (SELECT "InstallationId" FROM public."SyntheticEmployeeMaintenance")
            """).SingleOrDefaultAsync(ct);
        return budget is { Slot: > 0 } && budget.OrganizationId != Guid.Empty ? budget : throw Unavailable();
    }

    internal static async Task<MemberToolBudget> ForOrganizationAsync(KoratDbContext db, Guid installationId,
        Guid organizationId, CancellationToken ct)
    {
        var slot = await db.Database.SqlQuery<int>($"""
            SELECT b."Slot" AS "Value" FROM public."SyntheticEmployeeBudgets" b
            JOIN public."SyntheticEmployeeMaintenance" m ON m."InstallationId" = b."InstallationId"
                AND m."OrganizationId" = b."OrganizationId"
            WHERE b."OrganizationId" = {organizationId} AND b."InstallationId" = {installationId}
            """).SingleOrDefaultAsync(ct);
        return slot > 0 ? new(organizationId, slot) : throw Unavailable();
    }

    // Re-read the map inside the transaction. A copied organization or observation
    // cannot move a charge away from the organization of the original request.
    internal async Task VerifyBindingAsync(KoratDbContext db, Guid installationId, Guid activationId,
        CancellationToken ct)
    {
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM public."MemberActivations" a
                JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId"
                JOIN public."SyntheticEmployeeMaintenanceKeys" k ON k."ActivationId" = a."Id"
                    AND k."BudgetOrganizationId" = r."OrganizationId"
                JOIN public."SyntheticEmployeeBudgets" b ON b."OrganizationId" = r."OrganizationId"
                    AND b."InstallationId" = k."InstallationId"
                WHERE a."Id" = {activationId} AND b."OrganizationId" = {OrganizationId}
                    AND b."InstallationId" = {installationId} AND b."Slot" = {Slot}
            ) AS "Value"
            """).SingleAsync(ct)) throw Unavailable();
    }

    private sealed record Usage(long LimitBytes, long UsedBytes);

    // The caller owns the organization lock for the entire transaction. Read
    // actual lengths after every tentative write, including trigger effects.
    internal async Task<bool> AdmitPairAsync(KoratDbContext db, Guid installationId, Guid activationId,
        Guid revision, long beforeBytes, CancellationToken ct)
    {
        var afterBytes = await db.Database.SqlQuery<long>($"""
            SELECT coalesce(octet_length("Snapshot"), 0)::bigint + coalesce(octet_length("Previous"), 0) AS "Value"
            FROM public."MemberToolObservations"
            WHERE "ActivationId" = {activationId} AND "OrganizationId" = {OrganizationId}
                AND "Status" = 'current' AND "Revision" = {revision}
            """).SingleAsync(ct);
        return await ChangeUsageAsync(db, installationId, beforeBytes, afterBytes, ct);
    }

    internal async Task ReleaseBytesAsync(KoratDbContext db, Guid installationId, long removed, CancellationToken ct)
    {
        if (!await ChangeUsageAsync(db, installationId, removed, 0, ct)) throw Unavailable();
    }

    private async Task<bool> ChangeUsageAsync(KoratDbContext db, Guid installationId, long beforeBytes,
        long afterBytes, CancellationToken ct)
    {
        var usage = await db.Database.SqlQuery<Usage>($"""
            SELECT "LimitBytes", "UsedBytes" FROM public."SyntheticEmployeeBudgets"
            WHERE "OrganizationId" = {OrganizationId} AND "InstallationId" = {installationId} AND "Slot" = {Slot}
            """).SingleAsync(ct);
        if (usage.UsedBytes < beforeBytes || usage.UsedBytes > usage.LimitBytes) throw Unavailable();
        var otherBytes = usage.UsedBytes - beforeBytes;
        if (afterBytes > usage.LimitBytes - otherBytes) return false;
        var total = otherBytes + afterBytes;
        if (total != usage.UsedBytes && await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeBudgets" SET "UsedBytes" = {total}
            WHERE "OrganizationId" = {OrganizationId} AND "InstallationId" = {installationId} AND "Slot" = {Slot}
                AND "UsedBytes" = {usage.UsedBytes} AND "LimitBytes" = {usage.LimitBytes}
            """, ct) != 1) throw Unavailable();
        return true;
    }

    internal async Task RecordDecisionAsync(KoratDbContext db, Guid activationId, Guid revision, bool saved,
        CancellationToken ct)
    {
        var outcome = saved ? "saved" : "full";
        if (await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."SyntheticEmployeeBudgetDecisions" AS prior
                ("ActivationId", "OrganizationId", "Revision", "Outcome")
            VALUES ({activationId}, {OrganizationId}, {revision}, {outcome})
            ON CONFLICT ("ActivationId") DO UPDATE SET "Revision" = EXCLUDED."Revision", "Outcome" = EXCLUDED."Outcome"
            WHERE prior."OrganizationId" = EXCLUDED."OrganizationId"
            """, ct) != 1) throw Unavailable();
    }

    private static InvalidOperationException Unavailable() => new("Employee history budget is unavailable.");
}
