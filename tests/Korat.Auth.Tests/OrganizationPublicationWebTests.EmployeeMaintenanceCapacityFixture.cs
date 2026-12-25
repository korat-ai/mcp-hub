using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task ProvisionEmployeeCapacityAsync(KoratDbContext db, Guid installationId, Guid workerId)
    {
        Assert.NotNull(db.Database.CurrentTransaction);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE public."SyntheticEmployeeObservationWorkers" (
                "InstallationId" uuid NOT NULL REFERENCES public."SyntheticEmployeeMaintenance",
                "Position" smallint NOT NULL CHECK ("Position" IN (1, 2)),
                "WorkerId" uuid,
                "StoppedAt" timestamptz,
                PRIMARY KEY ("InstallationId", "Position"),
                UNIQUE ("InstallationId", "WorkerId"));
            CREATE TABLE public."SyntheticEmployeeObservationSlots" (
                "Slot" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                "InstallationId" uuid NOT NULL,
                "OrganizationId" uuid NOT NULL,
                "WorkerId" uuid,
                "ActivationId" uuid,
                "AttemptId" uuid,
                "Revision" uuid,
                "StartedAt" timestamptz,
                CHECK (num_nonnulls("WorkerId", "ActivationId", "AttemptId", "Revision", "StartedAt") IN (0, 5)),
                FOREIGN KEY ("InstallationId", "WorkerId")
                    REFERENCES public."SyntheticEmployeeObservationWorkers" ("InstallationId", "WorkerId"),
                FOREIGN KEY ("InstallationId", "OrganizationId")
                    REFERENCES public."SyntheticEmployeeBudgets" ("InstallationId", "OrganizationId"),
                FOREIGN KEY ("ActivationId", "OrganizationId")
                    REFERENCES public."SyntheticEmployeeMaintenanceKeys" ("ActivationId", "BudgetOrganizationId"));
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."SyntheticEmployeeObservationWorkers" ("InstallationId", "Position")
            VALUES ({installationId}, 1), ({installationId}, 2);
            INSERT INTO public."SyntheticEmployeeObservationSlots" ("InstallationId", "OrganizationId")
            SELECT "InstallationId", "OrganizationId" FROM public."SyntheticEmployeeBudgets"
            WHERE "InstallationId" = {installationId}
            """);
        await RegisterEmployeeWorkerAsync(db, installationId, workerId);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fixed_observation_slots
                BEFORE INSERT OR UPDATE OF "Slot", "InstallationId", "OrganizationId" OR DELETE OR TRUNCATE
                ON public."SyntheticEmployeeObservationSlots"
                FOR EACH STATEMENT EXECUTE FUNCTION public.fixed_maintenance_keys();
            CREATE TRIGGER fixed_observation_workers
                BEFORE INSERT OR UPDATE OF "Position", "InstallationId" OR DELETE OR TRUNCATE
                ON public."SyntheticEmployeeObservationWorkers"
                FOR EACH STATEMENT EXECUTE FUNCTION public.fixed_maintenance_keys()
            """);
    }

    private static async Task RegisterEmployeeWorkerAsync(KoratDbContext db, Guid installationId, Guid workerId)
    {
        Assert.NotEqual(Guid.Empty, workerId);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE public."SyntheticEmployeeObservationWorkers" SET "WorkerId" = {workerId}
            WHERE "InstallationId" = {installationId} AND "Position" = (
                SELECT "Position" FROM public."SyntheticEmployeeObservationWorkers"
                WHERE "InstallationId" = {installationId} AND "WorkerId" IS NULL
                ORDER BY "Position" LIMIT 1 FOR UPDATE)
            """));
    }

    private static Task<int> ActiveEmployeeObservationsAsync(KoratDbContext db, Guid organization) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public."SyntheticEmployeeObservationSlots"
            WHERE "OrganizationId" = {organization} AND "WorkerId" IS NOT NULL
            """).SingleAsync();
}
