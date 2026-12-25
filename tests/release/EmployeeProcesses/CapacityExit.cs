using System.Diagnostics;
using System.Text.Json;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const int CapacityExitReviewSeconds = 60;
    private sealed record CapacityExitPlan(BudgetPlan Host, Guid Worker);
    private sealed record CapacityExitReady(int Pid, Guid Revision);

    private static async Task CheckCapacityExitAsync(EmployeeListCard card)
    {
        var db = card.Db;
        var scope = card.Scope;
        var installation = card.MaintenanceGate.InstallationId;
        var childId = Guid.NewGuid();
        var survivorId = Assert.IsType<Guid>(card.MaintenanceGate.ObservationWorkerId);
        Assert.NotEqual(survivorId, childId);
        var prior = await ReadToolObservationCompletionAsync(db, scope);
        var org = prior.OrganizationId;
        Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, org));
        await RegisterEmployeeWorkerAsync(db, installation, childId);
        var independent = await CaptureBudgetOwnerIndependentStateAsync(db);
        var initialCharge = await AssertEmployeeBudgetAsync(db, org);
        var plan = new BudgetPlan(db.Database.GetDbConnection().Database, Environment.ProcessId,
            installation, card.Clock.Now, scope.Pin, scope.Consumer, scope.SessionId);
        Signal("capacity.exit-plan", JsonSerializer.Serialize(new CapacityExitPlan(plan, childId)));

        var launch = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        launch.ArgumentList.Add(typeof(OrganizationPublicationWebTests).Assembly.Location);
        launch.ArgumentList.Add("capacity-exit");
        using var worker = Process.Start(launch) ?? throw new InvalidOperationException("Worker did not start.");
        var output = worker.StandardOutput.ReadToEndAsync();
        var errors = worker.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task<Guid> OccupiedAttemptAsync() => db.Database.SqlQuery<Guid>($"""
            SELECT "AttemptId" AS "Value" FROM public."SyntheticEmployeeObservationSlots"
            WHERE "InstallationId" = {installation} AND "OrganizationId" = {org}
              AND "WorkerId" = {childId} AND "ActivationId" = {scope.Pin.ActivationId}
            """).SingleAsync(timeout.Token);

        try
        {
            var readyMessage = AwaitSignalAsync("capacity.exit-ready");
            var exited = worker.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(readyMessage, exited) == exited)
                Assert.Fail($"Capacity worker exited before opening an observation (exit code {worker.ExitCode}).");
            var ready = JsonSerializer.Deserialize<CapacityExitReady>(await readyMessage)!;
            Assert.Equal(worker.Id, ready.Pid);
            Assert.False(worker.HasExited);
            var attempt = await OccupiedAttemptAsync();
            Assert.NotEqual(Guid.Empty, attempt);
            Assert.Equal(ready.Revision, (await ReadToolObservationCompletionAsync(db, scope)).Revision);
            Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, org));
            Signal("capacity.exit-request", "stop");
            await exited;
            Assert.Equal(0, worker.ExitCode);
            Assert.Equal(attempt, await OccupiedAttemptAsync());
            Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, org));
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("stopped", await AwaitSignalAsync("capacity.exit-child"));
        Assert.Equal(initialCharge, await AssertEmployeeBudgetAsync(db, org));
        await MemberToolObservationCapacity.FenceStoppedWorkerAsync(db, installation, childId, timeout.Token);
        Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, org));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT count(*) FILTER (WHERE "WorkerId" = {childId} AND "StoppedAt" IS NOT NULL) = 1
               AND count(*) FILTER (WHERE "WorkerId" = {survivorId} AND "StoppedAt" IS NULL) = 1 AS "Value"
            FROM public."SyntheticEmployeeObservationWorkers" WHERE "InstallationId" = {installation}
            """).SingleAsync(timeout.Token));

        const string title = "Release rollback after worker exit";
        var store = new EfMetadataRepository(card.Opening.ReceiverDatabases, card.Opening.Authority);
        var target = HttpDispatchTarget.Capture(card.Opening.Target.Server);
        // A new backend incarnation mints its own identity and reads from the originally verified session.
        var freshScope = new MemberToolScope(scope.Pin, scope.Consumer, scope.SessionId, Guid.NewGuid());
        var watch = new MemberToolWatch(card.Observer, freshScope, _ =>
            Task.FromResult<MemberToolWorkerStamp?>(card.Reads.Stamp));
        var pages = 0;
        var backend = await MemberToolDefinitionTests.CreateBackendAsync(request =>
        {
            pages++;
            return MemberToolDefinitionTests.ResultEnvelope(request,
                $$$"""{"tools":[{"name":"synthetic_rollback","title":"{{{title}}}","inputSchema":{"type":"object"}}]}""");
        }, watch, scope.Pin.ServerId, scope.SessionId, async (_, _, ct) =>
        {
            var permit = await store.CheckHttpDispatchAsync(new(scope.SessionId),
                new(card.Reads.Key.ConnectionId), target, ct);
            return permit?.Invoke() == true;
        });
        var listing = await backend.ReadToolListingAsync(forMember: true, timeout.Token);
        Assert.Equal(title, Assert.Single(listing.Tools).Title);
        Assert.Equal(1, pages);
        Assert.NotNull(listing.Witness);
        var fresh = await card.Observer.ReadAsync(freshScope, timeout.Token);
        Assert.Equal(MemberToolStatus.Current, fresh.Status);
        Assert.NotEqual(prior.SnapshotId, fresh.SnapshotId);
        Assert.Equal(title, fresh.Snapshot!.DefinitionOf("synthetic_rollback")!.Value.GetProperty("title").GetString());
        await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, fresh.Revision, "saved");
        var retained = await ReadToolObservationCompletionAsync(db, freshScope);
        Assert.Equal(prior.SnapshotId, retained.PreviousId);
        Assert.Equal(initialCharge + retained.Snapshot!.LongLength, await AssertEmployeeBudgetAsync(db, org));
        Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, org));
        // Fencing intentionally changes worker enrollment. Access, execution and audit rows remain identical.
        static string[] OutsideWorkerRegistry(string[] rows) => rows
            .Where(row => !row.StartsWith("SyntheticEmployeeObservationWorkers:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(OutsideWorkerRegistry(independent),
            OutsideWorkerRegistry(await CaptureBudgetOwnerIndependentStateAsync(db)));
        Signal("capacity.exit-recorder", "fenced-fresh");
    }
}
