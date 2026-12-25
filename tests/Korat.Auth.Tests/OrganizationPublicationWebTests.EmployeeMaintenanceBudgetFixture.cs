using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Provision once, before the fixture starts its recorders. No migration or
    // API accepts an installation, an organization or a limit from an operator.
    private static async Task ProvisionEmployeeBudgetsAsync(KoratDbContext db, Guid installationId)
    {
        Assert.NotNull(db.Database.CurrentTransaction);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE public."SyntheticEmployeeBudgets" (
                "InstallationId" uuid NOT NULL,
                "OrganizationId" uuid PRIMARY KEY,
                "Slot" integer GENERATED ALWAYS AS IDENTITY UNIQUE NOT NULL CHECK ("Slot" > 0),
                "LimitBytes" bigint NOT NULL CHECK ("LimitBytes" >= 0),
                "UsedBytes" bigint NOT NULL CHECK ("UsedBytes" BETWEEN 0 AND "LimitBytes"),
                UNIQUE ("InstallationId", "OrganizationId"));
            ALTER TABLE public."SyntheticEmployeeMaintenanceKeys" ADD COLUMN "BudgetOrganizationId" uuid;
            UPDATE public."SyntheticEmployeeMaintenanceKeys" k SET "BudgetOrganizationId" = r."OrganizationId"
            FROM public."MemberActivations" a
            JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId"
            WHERE k."ActivationId" = a."Id";
            """);
        // Initial accounting uses the original request even for a withdrawn grant.
        // No dates, comparison eligibility or access status discount live bytes.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."SyntheticEmployeeBudgets" ("InstallationId", "OrganizationId", "LimitBytes", "UsedBytes")
            SELECT {installationId}, k."BudgetOrganizationId", 104857600,
                   sum(coalesce(octet_length(o."Snapshot"), 0) + coalesce(octet_length(o."Previous"), 0))
            FROM public."SyntheticEmployeeMaintenanceKeys" k
            LEFT JOIN public."MemberToolObservations" o ON o."ActivationId" = k."ActivationId"
            GROUP BY k."BudgetOrganizationId" ORDER BY k."BudgetOrganizationId"
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE public."SyntheticEmployeeMaintenanceKeys"
                ALTER COLUMN "BudgetOrganizationId" SET NOT NULL,
                ADD UNIQUE ("ActivationId", "BudgetOrganizationId"),
                ADD FOREIGN KEY ("InstallationId", "BudgetOrganizationId")
                    REFERENCES public."SyntheticEmployeeBudgets" ("InstallationId", "OrganizationId");
            CREATE TABLE public."SyntheticEmployeeBudgetDecisions" (
                "ActivationId" uuid PRIMARY KEY,
                "OrganizationId" uuid NOT NULL,
                "Revision" uuid NOT NULL,
                "Outcome" text NOT NULL CHECK ("Outcome" IN ('saved', 'full')),
                FOREIGN KEY ("ActivationId", "OrganizationId")
                    REFERENCES public."SyntheticEmployeeMaintenanceKeys" ("ActivationId", "BudgetOrganizationId"));
            """);
        var ids = await db.Database.SqlQueryRaw<Guid>("""
            SELECT "OrganizationId" AS "Value" FROM public."SyntheticEmployeeBudgets"
            """).ToArrayAsync();
        Assert.NotEmpty(ids);
        foreach (var id in ids) await AssertEmployeeBudgetAsync(db, id);
        Assert.Equal(await db.Set<MemberToolObservation>().CountAsync(),
            await db.Set<MemberToolObservation>().CountAsync(o => ids.Contains(o.OrganizationId)));
    }

    // Only change the limit between attempts in the disposable fixture.
    private static async Task SetEmployeeBudgetAsync(KoratDbContext db, Guid organizationId, long limitBytes)
    {
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeBudgets" SET "LimitBytes" = {limitBytes}
            WHERE "OrganizationId" = {organizationId}
            """));
        await AssertEmployeeBudgetAsync(db, organizationId);
    }

    private sealed record EmployeeBudgetTotals(long UsedBytes, long LimitBytes);

    private static async Task<long> AssertEmployeeBudgetAsync(KoratDbContext db, Guid organizationId)
    {
        // Reconstruct ownership from the application tables, independently of
        // the fixture's slot map and the incremental writer. Include stray rows
        // claiming this organization so a copied ID cannot hide a discrepancy.
        var rows = await (
            from o in db.Set<MemberToolObservation>().AsNoTracking()
            join a in db.Set<MemberActivation>().AsNoTracking() on o.ActivationId equals a.Id into activations
            from a in activations.DefaultIfEmpty()
            join r in db.Set<MemberServiceRequest>().AsNoTracking() on a!.RequestId equals r.Id into requests
            from r in requests.DefaultIfEmpty()
            where o.OrganizationId == organizationId || r!.OrganizationId == organizationId
            select new
            {
                o.OrganizationId, RequestOwner = (Guid?)r!.OrganizationId,
                Current = o.Snapshot == null ? 0 : o.Snapshot!.Length,
                Previous = o.Previous == null ? 0 : o.Previous!.Length
            }).ToArrayAsync();
        Assert.All(rows, row =>
        {
            Assert.Equal(organizationId, row.RequestOwner);
            Assert.Equal(organizationId, row.OrganizationId);
        });
        var bytes = rows.Sum(row => (long)row.Current + row.Previous);
        var totals = await db.Database.SqlQuery<EmployeeBudgetTotals>($"""
            SELECT "UsedBytes", "LimitBytes" FROM public."SyntheticEmployeeBudgets"
            WHERE "OrganizationId" = {organizationId}
            """).SingleAsync();
        Assert.Equal(bytes, totals.UsedBytes);
        Assert.InRange(bytes, 0L, totals.LimitBytes);
        return bytes;
    }

    private static async Task AssertEmployeeBudgetDecisionAsync(KoratDbContext db, Guid activationId,
        Guid revision, string outcome)
    {
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT d."Revision" = {revision} AND d."Outcome" = {outcome}
                AND d."OrganizationId" = r."OrganizationId" AS "Value"
            FROM public."SyntheticEmployeeBudgetDecisions" d
            JOIN public."MemberActivations" a ON a."Id" = d."ActivationId"
            JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId"
            WHERE d."ActivationId" = {activationId}
            """).SingleAsync());
    }
}
