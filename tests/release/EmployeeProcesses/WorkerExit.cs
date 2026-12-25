using System.Diagnostics;
using System.Globalization;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task CheckWorkerExitAsync(EmployeeListCard card, MemberToolObservation before)
    {
        var db = card.Db;
        var prior = await CaptureMaintenanceOwnerStateAsync(db);
        Announce("exit", db, card.MaintenanceGate.InstallationId, before.OrganizationId, before.ActivationId,
            card.Clock.Now, RehearsalSeconds);
        var launch = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        launch.ArgumentList.Add(typeof(OrganizationPublicationWebTests).Assembly.Location);
        using var worker = Process.Start(launch) ?? throw new InvalidOperationException("Worker did not start.");
        var output = worker.StandardOutput.ReadToEndAsync();
        var errors = worker.StandardError.ReadToEndAsync();
        try
        {
            Assert.Equal("ready", await AwaitSignalAsync("exit.ready"));
            Signal("exit.start", "go");
            Assert.Equal(worker.Id.ToString(CultureInfo.InvariantCulture), await AwaitSignalAsync("exit.updated"));
            // A different connection sees the old committed values. It must also
            // see the live operator lock and skip the activation before worker exit.
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM pg_locks l
                    JOIN public."SyntheticEmployeeMaintenanceKeys" k ON k."Slot"::oid = l.objid
                    WHERE l.locktype = 'advisory' AND l.granted AND l.mode = 'ExclusiveLock'
                      AND l.classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND l.objsubid = 2
                      AND k."ActivationId" = {before.ActivationId}
                ) AS "Value"
                """).SingleAsync());
            await AssertRetirementBusyAsync(card, before);
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, card.Scope));
            Signal("exit.request", "stop");
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, worker.ExitCode);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync();
            await Task.WhenAll(output, errors);
        }

        // Process exit can precede PostgreSQL noticing the lost client.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
                AND classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND objsubid = 2
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())) AS "Value"
            """).SingleAsync(timeout.Token)) await Task.Delay(10, timeout.Token);
        AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, card.Scope));
        Assert.Equal(prior, await CaptureMaintenanceOwnerStateAsync(db));

        // The surviving process must prepare from its own fresh preview.
        await PrepareAsync("after-exit", card, before);
        Assert.Equal(1, (await StartBatchAsync("after-exit")).RetiredCount);
        Assert.Null((await ReadToolObservationCompletionAsync(db, card.Scope)).PreviousId);
        Assert.Equal(prior, await CaptureMaintenanceOwnerStateAsync(db));
        Assert.Equal(EmptyMaintenance, await RetireObservationAsync(card, before));
        await AssertNoHeldSlotAsync(db);
    }
}
