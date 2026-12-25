using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task WaitForBudgetWritersAsync(KoratDbContext db, Guid org, BudgetRace race,
        Task first, Task second)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var holder = race.OperatorFirst ? "employee-operator" : "employee-recorder";
        var waiter = race.OperatorFirst ? "employee-recorder" : "employee-operator";
        while (!await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM public."SyntheticEmployeeBudgets" b
                JOIN pg_catalog.pg_locks h ON h.objid = b."Slot"::oid
                JOIN pg_catalog.pg_locks w USING (database, locktype, classid, objid, objsubid, mode)
                JOIN pg_catalog.pg_stat_activity ah ON ah.pid = h.pid
                JOIN pg_catalog.pg_stat_activity aw ON aw.pid = w.pid
                WHERE b."OrganizationId" = {org} AND h.granted AND NOT w.granted
                  AND ah.datname = current_database() AND aw.datname = current_database()
                  AND ah.application_name = {holder} AND aw.application_name = {waiter}
                  AND h.locktype = 'advisory' AND h.classid = {MemberToolMaintenanceSession.BudgetNamespace}::oid
                  AND h.objsubid = 2 AND h.mode = 'ExclusiveLock'
                  AND h.pid = ANY(pg_catalog.pg_blocking_pids(w.pid))) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            await Task.Delay(5, timeout.Token);
        }
    }

    private static async Task AssertNoBudgetLocksAsync(KoratDbContext db) =>
        Assert.False(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_locks WHERE locktype = 'advisory'
                AND database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
                AND classid = {MemberToolMaintenanceSession.BudgetNamespace}::oid AND objsubid = 2) AS "Value"
            """).SingleAsync());

    private static async Task CheckBudgetReplayAfterRetirementAsync(IServiceProvider services, KoratDbContext db,
        Guid org, MemberToolScope attempt, Guid revision, long limit, long extra)
    {
        // Retirement on the winning activation freed enough for the other
        // listing, even if its current slot rotates. Keep the original limit.
        var used = await AssertEmployeeBudgetAsync(db, org);
        Assert.True(used + extra <= limit);
        Assert.Equal(limit, await db.Database.SqlQuery<long>($"""
            SELECT "LimitBytes" AS "Value" FROM public."SyntheticEmployeeBudgets" WHERE "OrganizationId" = {org}
            """).SingleAsync());
        var refused = await ReadToolObservationCompletionAsync(db, attempt);
        Assert.Equal(attempt.SessionId, refused.SessionId);
        Assert.Equal(attempt.ObserverId, refused.ObserverId);
        var replay = await ObserveBudgetAsync(services, attempt, MemberToolOperation.Complete, revision, BudgetListing);
        Assert.Equal(MemberToolStatus.Unavailable, replay.Status);
        Assert.Equivalent(refused, await ReadToolObservationCompletionAsync(db, attempt), strict: true);
        await AssertEmployeeBudgetDecisionAsync(db, attempt.Pin.ActivationId, revision, "full");
        Assert.Equal(used, await AssertEmployeeBudgetAsync(db, org));

        var observer = services.GetRequiredService<MemberToolObserver>();
        var fresh = await observer.BeginAsync(attempt, default);
        Assert.Equal(MemberToolStatus.Pending, fresh.Status);
        Assert.NotEqual(revision, fresh.Revision);
        var saved = await observer.CompleteAsync(attempt, fresh.Revision, ObserveDefinitions(BudgetListing), default);
        Assert.Equal(MemberToolStatus.Current, saved.Status);
        var stored = await ReadToolObservationCompletionAsync(db, attempt);
        Assert.Equal(fresh.Revision, stored.Revision);
        Assert.Equal(saved.SnapshotId, stored.SnapshotId);
        Assert.Equal(extra, stored.Snapshot!.LongLength);
        await AssertEmployeeBudgetDecisionAsync(db, attempt.Pin.ActivationId, fresh.Revision, "saved");
        await AssertEmployeeBudgetAsync(db, org);
        await AssertNoHeldSlotAsync(db);
        await AssertNoBudgetLocksAsync(db);
    }

    private static async Task CheckBusyBudgetAsync(IServiceProvider services, KoratDbContext db, Guid org,
        MemberToolScope winner, ReviewClock clock)
    {
        var row = await ReadToolObservationCompletionAsync(db, winner);
        var expiry = row.PreviousCapturedAt!.Value.AddSeconds(RehearsalSeconds);
        clock.Now = expiry;
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(RehearsalSeconds + 3));
        while (true)
        {
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync(wait.Token);
            if (now >= expiry) break;
            await Task.Delay(expiry - now, wait.Token);
        }
        var service = services.GetRequiredService<MemberToolRetirement>();
        var keys = new[] { winner.Pin.ActivationId };
        var preview = await service.PreviewAsync(org, keys, default);
        Assert.Equal((1, row.Previous!.LongLength), (preview.DueCount, preview.DueBytes));
        var before = await AssertEmployeeBudgetAsync(db, org);
        // Hold only the organization key. A skip cannot come from a busy activation
        // or the in-memory gate, and must return before the holder releases.
        await using (var hold = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync($"""
                SELECT pg_catalog.pg_advisory_xact_lock({MemberToolMaintenanceSession.BudgetNamespace}, "Slot")
                    FROM public."SyntheticEmployeeBudgets" WHERE "OrganizationId" = {org}
                """);
            await AssertNoHeldSlotAsync(db);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var busy = await service.RetireBatchAsync(org, keys, 1, deadline.Token);
            Assert.Equal(preview with { BusyCount = 1 }, busy);
            AssertToolObservationReviewAgeSlots(row, await ReadToolObservationCompletionAsync(db, winner));
            Assert.Equal(before, await AssertEmployeeBudgetAsync(db, org));
            await hold.RollbackAsync();
        }
        var retired = await service.RetireBatchAsync(org, keys, 1, default);
        Assert.Equal(preview with { RetiredCount = 1, RetiredBytes = preview.DueBytes }, retired);
        Assert.Equal(before - preview.DueBytes, await AssertEmployeeBudgetAsync(db, org));
        Assert.Equal(EmptyMaintenance, await service.RetireBatchAsync(org, keys, 1, default));
        Assert.Equal(before - preview.DueBytes, await AssertEmployeeBudgetAsync(db, org));
    }
}
