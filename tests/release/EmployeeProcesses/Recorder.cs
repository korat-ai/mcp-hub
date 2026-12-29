using System.Diagnostics;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static readonly string[] Orders =
        ["cleanup-begin", "cleanup-complete", "recorder-begin", "recorder-complete", "reservation"];
    private const int RehearsalSeconds = 10;

    private static void Announce(string name, KoratDbContext db, Guid installation, Guid org,
        Guid activation, DateTimeOffset now, int lifetime) =>
        Signal(name + ".plan", JsonSerializer.Serialize(new Plan(db.Database.GetDbConnection().Database,
            installation, org, activation, now, lifetime, Environment.ProcessId)));

    private static async Task PrepareAsync(string name, EmployeeListCard card, MemberToolObservation before)
    {
        Announce(name, card.Db, card.MaintenanceGate.InstallationId, before.OrganizationId, before.ActivationId,
            card.Clock.Now, RehearsalSeconds);
        Assert.Equal("ready", await AwaitSignalAsync(name + ".ready"));
    }

    private static async Task<MemberToolRetirementReport> StartBatchAsync(string name)
    {
        Signal(name + ".start", "go");
        var outcome = await AwaitSignalAsync(name + ".result");
        if (outcome == "timeout") throw new InvalidOperationException("Worker timed out.");
        return JsonSerializer.Deserialize<MemberToolRetirementReport>(outcome)!;
    }

    [Fact]
    public async Task EmployeeProcessRecorder()
    {
        RequireProcessFixture();
        foreach (var name in Orders)
            await WithDueObservationAsync((card, before) => CheckOrderingAsync(name, card, before),
                RehearsalSeconds, TimeSpan.FromSeconds(7));
        await WithDueObservationAsync(CheckCancelledBatchAsync, RehearsalSeconds, TimeSpan.FromSeconds(7));
        await RunMaintenanceOrganizationsAsync(async (db, installation, org, activation, now, seconds) =>
        {
            Announce("neighbor", db, installation, org, activation, now, seconds);
            Assert.Equal("ready", await AwaitSignalAsync("neighbor.ready"));
            return await StartBatchAsync("neighbor");
        });
        int attempts = 0;
        await RunEmployeeMaintenanceSiblingAsync(async (_, db, installation, org, activation, now, seconds) =>
        {
            var name = ++attempts == 1 ? "lost" : "recover";
            Announce(name, db, installation, org, activation, now, seconds);
            Assert.Equal("ready", await AwaitSignalAsync(name + ".ready"));
            return await StartBatchAsync(name);
        });
        Assert.Equal(2, attempts);
        await WithDueObservationAsync(CheckWorkerExitAsync, RehearsalSeconds, TimeSpan.FromSeconds(7));
        foreach (var race in BudgetRaces) await RunBudgetRaceAsync(race);
        Signal("budget.recorder", "verified");
        foreach (var order in CapacityOrders) await RunCapacityOrderAsync(order);
        Signal("capacity.recorder", "verified");
        await WithEmployeeListStatusAsync(CheckCapacityExitAsync, reviewSeconds: CapacityExitReviewSeconds,
            maintenance: true, budget: true, capacity: true);
        await MeasureDiscoveryAsync(3);
        await CheckWriterExitAsync();
    }

    private static async Task CheckOrderingAsync(string name, EmployeeListCard card, MemberToolObservation before)
    {
        var first = name.StartsWith("cleanup-", StringComparison.Ordinal);
        var completing = name.EndsWith("-complete", StringComparison.Ordinal);
        var revision = completing ? await BeginMaintenanceListingAsync(card) : Guid.Empty;
        var db = card.Db;
        if (first) await InstallRetirementPauseAsync(db);
        await PrepareAsync(name, card, before);
        // Preview returned its connection to the operator's pool. This reader
        // belongs to the recorder's distinct pool in the same database.
        Assert.True(await db.Database.SqlQueryRaw<bool>("""
            SELECT current_setting('application_name') = 'employee-recorder' AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_stat_activity
                WHERE datname = current_database() AND application_name = 'employee-operator'
                  AND state = 'idle' AND pid <> pg_backend_pid()
            ) AS "Value"
            """).SingleAsync());
        Task<MemberToolReading> recording;
        Task<MemberToolRetirementReport> batch;
        await using (var hold = await db.Database.BeginTransactionAsync())
        {
            if (first)
            {
                await HoldRetirementPauseAsync(db);
                batch = StartBatchAsync(name);
                await WaitForMaintenanceBlockAsync(db, batch);
                // The second operator sees busy instead of joining the row wait.
                await AssertRetirementBusyAsync(card, before);
                recording = RecordMaintenanceStepAsync(card, revision);
                await WaitForSharedSessionAsync(db, before.ActivationId, recording, batch);
                Assert.Equal(0, card.MaintenanceGate.WaitingObserverCount);
                Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
            }
            else
            {
                if (name == "reservation")
                    await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberToolReadHeads" IN SHARE MODE""");
                else
                    await db.Database.ExecuteSqlAsync($"""
                        SELECT 1 FROM "MemberToolObservations" WHERE "ActivationId" = {before.ActivationId} FOR UPDATE
                        """);
                recording = RecordMaintenanceStepAsync(card, revision);
                await WaitForMaintenanceBlockAsync(db, recording);
                // The session waiting on our reservation or observation lock must
                // itself own the shared lock, even on the second transaction.
                Assert.True(await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_locks l
                        JOIN public."SyntheticEmployeeMaintenanceKeys" k ON k."Slot"::oid = l.objid
                        WHERE l.locktype = 'advisory' AND l.granted AND l.mode = 'ShareLock'
                          AND l.classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND l.objsubid = 2
                          AND k."ActivationId" = {before.ActivationId}
                          AND pg_backend_pid() = ANY(pg_blocking_pids(l.pid))
                    ) AS "Value"
                    """).SingleAsync());
                batch = StartBatchAsync(name);
                var skipped = await batch;
                Assert.Equal((1, 1, 0, 0L),
                    (skipped.DueCount, skipped.BusyCount, skipped.RetiredCount, skipped.RetiredBytes));
                AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, card.Scope));
            }
            Assert.False(recording.IsCompleted);
            await hold.RollbackAsync();
        }
        var result = await batch;
        if (first)
        {
            Assert.Equal((1, 0, before.Previous!.LongLength),
                (result.RetiredCount, result.BusyCount, result.RetiredBytes));
        }
        await AssertMaintenanceReplacementAsync(card, before, await recording, completing);
        Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
        await AssertNoHeldSlotAsync(db);
    }

    private static async Task WaitForSharedSessionAsync(KoratDbContext db, Guid activation, Task writer, Task batch)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM pg_locks holder
                JOIN public."SyntheticEmployeeMaintenanceKeys" k ON k."Slot"::oid = holder.objid
                JOIN pg_locks reader ON reader.locktype = 'advisory' AND reader.classid = holder.classid
                  AND reader.objid = holder.objid AND reader.objsubid = holder.objsubid
                WHERE holder.locktype = 'advisory' AND holder.mode = 'ExclusiveLock' AND holder.granted
                  AND holder.classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND holder.objsubid = 2
                  AND k."ActivationId" = {activation} AND reader.mode = 'ShareLock' AND NOT reader.granted
                  AND pg_backend_pid() = ANY(pg_blocking_pids(holder.pid))
                  AND holder.pid = ANY(pg_blocking_pids(reader.pid))
            ) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            Assert.False(writer.IsCompleted);
            Assert.False(batch.IsCompleted);
            await Task.Delay(5, timeout.Token);
        }
    }

    private static async Task AssertNoHeldSlotAsync(KoratDbContext db) =>
        Assert.False(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                AND classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND objsubid = 2) AS "Value"
            """).SingleAsync());

    private static async Task CheckCancelledBatchAsync(EmployeeListCard card, MemberToolObservation before)
    {
        var superseded = await BeginMaintenanceListingAsync(card);
        var current = await BeginMaintenanceListingAsync(card);
        var db = card.Db;
        var pending = await ReadToolObservationCompletionAsync(db, card.Scope);
        await InstallRetirementPauseAsync(db);
        await PrepareAsync("cancel", card, before);
        await using (var hold = await db.Database.BeginTransactionAsync())
        {
            await HoldRetirementPauseAsync(db);
            Signal("cancel.start", "go");
            var reply = AwaitSignalAsync("cancel.result");
            await WaitForMaintenanceBlockAsync(db, reply);
            Signal("cancel.request", "cancel");
            Assert.Equal("cancelled", await reply);
            await hold.RollbackAsync();
        }
        await AssertNoHeldSlotAsync(db);
        AssertToolObservationReviewAgeSlots(pending, await ReadToolObservationCompletionAsync(db, card.Scope));
        await PrepareAsync("retry", card, before);
        Assert.Equal(1, (await StartBatchAsync("retry")).RetiredCount);
        var late = await RecordMaintenanceStepAsync(card, superseded);
        Assert.Equal(MemberToolStatus.Unavailable, late.Status);
        await AssertMaintenanceReplacementAsync(card, before, await RecordMaintenanceStepAsync(card, current), true);
    }
}
