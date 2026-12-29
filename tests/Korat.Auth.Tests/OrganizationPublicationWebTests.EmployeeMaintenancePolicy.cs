using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static readonly MemberToolRetirementReport EmptyMaintenance = new(0, 0, 0, 0, 0, 0, 0, 0);

    [Fact]
    public Task EmployeeMaintenancePolicyIsAbsentOnOrdinaryCaptureHosts() =>
        WithEmployeeListStatusAsync(async card =>
        {
            Assert.Null(card.WriterServices.GetService<MemberToolMaintenanceGate>());
            Assert.Null(card.WriterServices.GetService<MemberToolRetirement>());
            Assert.Null(card.WriterServices.GetService<MemberToolObservationCapacity>());
            Assert.True(await card.Db.Database.SqlQueryRaw<bool>("""
                SELECT to_regclass('public."SyntheticEmployeeObservationSlots"') IS NULL
                   AND to_regclass('public."SyntheticEmployeeObservationWorkers"') IS NULL AS "Value"
                """).SingleAsync());
            await ReadActionsAsync(card);
        }, reviewSeconds: 5);

    [Fact]
    public Task EmployeeMaintenancePolicyRequiresAnExplicitLifetime() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadReviewAgeObservationAsync(card);
            Assert.NotNull(before.PreviousId);
            await AssertMaintenanceUnavailableAsync(card, before);
            AssertToolObservationReviewAgeSlots(before, await ReadReviewAgeObservationAsync(card));
        }, latest: MaintenanceReplacement, maintenance: true);

    [Fact]
    public Task EmployeeMaintenancePolicyRejectsUnknownInstallationPolicyAndSchemaDrift() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var db = card.Db;
            var service = card.Retirement;
            var org = before.OrganizationId;
            var keys = new[] { before.ActivationId };
            Assert.Equal(1, (await service.PreviewAsync(org, keys, default)).DueCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RetireBatchAsync(Guid.NewGuid(), keys, 1, default));
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE "SyntheticEmployeeMaintenance" SET "ReviewSeconds" = "ReviewSeconds" + 1
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE "SyntheticEmployeeMaintenance" SET "ReviewSeconds" = "ReviewSeconds" - 1;
                INSERT INTO "SyntheticEmployeeMaintenance"
                    SELECT gen_random_uuid(), "OrganizationId", "ReviewSeconds" FROM "SyntheticEmployeeMaintenance"
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM "SyntheticEmployeeMaintenance" WHERE "InstallationId" = {card.MaintenanceGate.InstallationId}
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "SyntheticEmployeeMaintenance" SET "InstallationId" = {card.MaintenanceGate.InstallationId}
                """);
            Assert.Equal(1, (await service.PreviewAsync(org, keys, default)).DueCount);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TRIGGER record_member_tool_snapshot_times ON "MemberToolObservations" RENAME TO unexpected_history_trigger
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TRIGGER unexpected_history_trigger ON "MemberToolObservations" RENAME TO record_member_tool_snapshot_times;
                INSERT INTO "__EFMigrationsHistory" VALUES ('synthetic_future_maintenance_history','10.0.0')
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            await db.Database.ExecuteSqlRawAsync("""
                DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = 'synthetic_future_maintenance_history';
                DROP TABLE "SyntheticEmployeeMaintenance"
                """);
            await AssertMaintenanceUnavailableAsync(card, before);
            AssertToolObservationReviewAgeSlots(before, await ReadReviewAgeObservationAsync(card));
        });

    [Fact]
    public Task EmployeeMaintenancePolicyRequiresBoundedInputsAndBothClocks() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadReviewAgeObservationAsync(card);
            Assert.NotNull(before.PreviousId);
            var org = before.OrganizationId;
            var keys = new[] { before.ActivationId };
            var operatorService = card.Retirement;
            foreach (var invalid in new Guid[][] { [], [Guid.Empty], [keys[0], keys[0]],
                         Enumerable.Range(0, 33).Select(_ => Guid.NewGuid()).ToArray() })
                await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                    operatorService.PreviewAsync(org, invalid, default));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                operatorService.RetireBatchAsync(Guid.Empty, keys, 1, default));
            foreach (var n in new[] { -1, 0, 9 })
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                    operatorService.RetireBatchAsync(org, keys, n, default));
            var missing = Enumerable.Range(0, 32).Select(_ => Guid.NewGuid()).ToArray();
            Assert.Equal(EmptyMaintenance, await operatorService.PreviewAsync(org, missing, default));
            Assert.Equal(EmptyMaintenance, await operatorService.RetireBatchAsync(org, missing, 8, default));
            // Moving only the application clock beyond the deadline cannot authorize removal.
            card.Clock.Now = before.PreviousCapturedAt!.Value.AddMinutes(5);
            Assert.Equal(EmptyMaintenance, await operatorService.RetireBatchAsync(org, keys, 1, default));
            card.Clock.Now = DateTimeOffset.MaxValue;
            await AssertMaintenanceUnavailableAsync(card, before);
            AssertToolObservationReviewAgeSlots(before, await ReadReviewAgeObservationAsync(card));
        }, latest: MaintenanceReplacement, reviewSeconds: 120, maintenance: true);

    [Fact]
    public Task EmployeeMaintenancePolicyDoesNotInferAgeOrTrustCopiedOwnership() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var db = card.Db;
            var keys = new[] { before.ActivationId };
            var org = before.OrganizationId;
            var now = card.Clock.Now;
            card.Clock.Now = now.AddTicks(-1);
            Assert.Equal(EmptyMaintenance, await card.Retirement.RetireBatchAsync(org, keys, 1, default));
            card.Clock.Now = before.PreviousCapturedAt!.Value.AddTicks(-1);
            var unknown = EmptyMaintenance with { UnknownCount = 1, UnknownBytes = before.Previous!.Length };
            Assert.Equal(unknown, await card.Retirement.RetireBatchAsync(org, keys, 1, default));
            card.Clock.Now = now;
            Assert.Equal(1, (await card.Retirement.PreviewAsync(org, keys, default)).DueCount);

            // A legacy predecessor with no authenticated acceptance date. The trigger
            // leaves a replaced ID undated outside a valid pending-to-current transition.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberToolObservations" SET "PreviousId" = {Guid.NewGuid()}
                WHERE "ActivationId" = {before.ActivationId}
                """);
            var legacy = await ReadReviewAgeObservationAsync(card);
            Assert.Null(legacy.PreviousCapturedAt);
            Assert.Equal(unknown, await card.Retirement.PreviewAsync(org, keys, default));
            Assert.Equal(unknown, await card.Retirement.RetireBatchAsync(org, keys, 1, default));
            AssertToolObservationReviewAgeSlots(legacy, await ReadReviewAgeObservationAsync(card));

            await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberToolObservations" SET "OrganizationId" = {Guid.NewGuid()}
                WHERE "ActivationId" = {before.ActivationId}
                """);
            var mismatch = EmptyMaintenance with { MismatchCount = 1 };
            Assert.Equal(mismatch, await card.Retirement.PreviewAsync(org, keys, default));
            Assert.Equal(mismatch, await card.Retirement.RetireBatchAsync(org, keys, 1, default));
            Assert.Equal(legacy.Previous, (await ReadReviewAgeObservationAsync(card)).Previous);
        });

    [Fact]
    public Task EmployeeMaintenancePolicyDoesNotChangeAWithdrawnGrantOrReopenAccess() =>
        WithDueObservationAsync(async (card, before) =>
        {
            // Even a deadline immediately after capture must see an existing
            // owner session. Check the stored time independently of CI speed.
            var signedIn = await card.Db.AuthSessions.Where(s => s.Id == card.ViewerSession)
                .Select(s => s.CreatedAt).SingleAsync();
            Assert.True(signedIn <= card.CompletedAt);
            await card.Withdraw();
            var state = await card.Db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == before.ActivationId);
            Assert.NotNull(state.RevokedAt);
            Assert.NotEqual(before.ActivationVersion, state.Version);
            var response = await RetireObservationAsync(card, before);
            Assert.Equal(1, response.RetiredCount);
            Assert.Equal(before.Previous!.LongLength, response.RetiredBytes);
            var after = await card.Db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == before.ActivationId);
            Assert.Equal((state.Version, state.RevokedAt), (after.Version, after.RevokedAt));
            using var detail = await card.GetAsync();
            Assert.Equal(System.Net.HttpStatusCode.NotFound, detail.StatusCode);
            Assert.Equal(before.SnapshotId, (await ReadReviewAgeObservationAsync(card)).SnapshotId);
        });

    [Fact]
    public Task EmployeeMaintenancePolicyRollsBackUnexpectedChangesToTheCurrentRecord() =>
        WithDueObservationAsync(async (card, before) =>
        {
            // Rehearse schema drift after both expected triggers have run. The
            // version IDs remain the same but the current date is accidentally lost.
            await card.Db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION synthetic_capture_drift() RETURNS trigger LANGUAGE plpgsql AS $drift$
                BEGIN
                    NEW."SnapshotCapturedAt" := NULL;
                    RETURN NEW;
                END
                $drift$;
                CREATE TRIGGER zz_synthetic_capture_drift BEFORE UPDATE ON "MemberToolObservations"
                    FOR EACH ROW WHEN (OLD."PreviousId" IS NOT NULL AND NEW."PreviousId" IS NULL)
                    EXECUTE FUNCTION synthetic_capture_drift();
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RetireObservationAsync(card, before));
            var after = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            AssertToolObservationReviewAgeSlots(before, after);
            Assert.Equal((before.Status, before.Revision), (after.Status, after.Revision));
        });

    private static async Task AssertMaintenanceUnavailableAsync(EmployeeListCard card, MemberToolObservation before)
    {
        var keys = new[] { before.ActivationId };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            card.Retirement.PreviewAsync(before.OrganizationId, keys, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            card.Retirement.RetireBatchAsync(before.OrganizationId, keys, 1, default));
    }
}
