using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record CapacityOrder(string Name, bool OperatorFirst, bool SameGrant);
    private static readonly CapacityOrder[] CapacityOrders =
    [
        new("capacity.same-recorder", false, true),
        new("capacity.same-operator", true, true),
        new("capacity.distinct-recorder", false, false),
        new("capacity.distinct-operator", true, false)
    ];
    private sealed record CapacityPlan(BudgetPlan Host, Guid Worker, string Connection);

    private static async Task RunCapacityOperatorAsync(CapacityOrder order)
    {
        var key = order.Name;
        var plan = JsonSerializer.Deserialize<CapacityPlan>(await AwaitSignalAsync(key + ".plan", 65))!;
        await using var host = ConnectObservationHost(plan.Host, CapacitySeconds, "employee-operator", plan.Worker);
        var scope = new MemberToolScope(plan.Host.Pin, plan.Host.Consumer, plan.Host.Session, Guid.NewGuid());
        Signal(key + ".ready", "ready");
        Assert.Equal("start", await AwaitSignalAsync(key + ".start"));
        await ReadCapacityParticipantAsync(order, host, scope, plan.Connection, order.OperatorFirst);
        Signal(key + ".result", "listed");
        if (!order.OperatorFirst)
        {
            Assert.Equal("again", await AwaitSignalAsync(key + ".retry"));
            await ReadCapacityCatalogAsync(host, scope, plan.Connection, true);
            Assert.Equal(MemberToolStatus.Current,
                (await host.GetRequiredService<MemberToolObserver>().ReadAsync(scope, default)).Status);
            Signal(key + ".fresh", "current");
        }
        Assert.Equal("checked", await AwaitSignalAsync(key + ".checked"));
    }

    private static async Task ReadCapacityParticipantAsync(CapacityOrder order, IServiceProvider host,
        MemberToolScope scope, string connection, bool first)
    {
        var key = order.Name;
        // These markers are driven by the live reader, independently of slot
        // rows and of the per-grant evidence that a later Begin can supersede.
        var entered = key + (first ? ".first-active" : ".second-active");
        async Task WaitBetweenPages(CancellationToken ct)
        {
            Assert.True(File.Exists(Handshake(key + ".first-active")));
            Assert.False(File.Exists(Handshake(key + ".second-active")));
            if (first)
            {
                Signal(key + ".between", "waiting");
                Assert.Equal("continue", await AwaitSignalAsync(key + ".continue").WaitAsync(ct));
            }
            else Assert.False(File.Exists(Handshake(key + ".continue")));
        }
        await ReadCapacityCatalogAsync(host, scope, connection, first, WaitBetweenPages,
            () => Signal(entered, "active"), verifyRead: !first);
        var reading = await host.GetRequiredService<MemberToolObserver>().ReadAsync(scope, default);
        Assert.Equal(first && !order.SameGrant ? MemberToolStatus.Current : MemberToolStatus.Unavailable, reading.Status);
    }

    private static Task RunCapacityOrderAsync(CapacityOrder order) =>
        WithWriterPairAsync(order.SameGrant, capacity: true, async pair =>
        {
            var key = order.Name;
            var db = pair.Database;
            var services = pair.Setup.Services;
            var gate = services.GetRequiredService<MemberToolMaintenanceGate>();
            await BindMaintenanceInstallationAsync(db, services, pair.Organization);
            var operatorId = Guid.NewGuid();
            await RegisterEmployeeWorkerAsync(db, gate.InstallationId, operatorId);
            var local = pair.Local.NewScope();
            var neighbor = pair.Neighbor.NewScope();
            var remote = pair.Remote.NewScope();
            var observer = services.GetRequiredService<MemberToolObserver>();
            foreach (var scope in new[] { local, remote, neighbor }.DistinctBy(s => s.Pin.ActivationId))
            {
                var pending = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                try
                {
                    var saved = await observer.CompleteAsync(scope, pending.Revision, ObserveDefinitions(EmployeeListDefinition), default);
                    Assert.Equal(MemberToolStatus.Current, saved.Status);
                }
                finally { await observer.FinishObservationAsync(scope, pending); }
            }
            var held = order.OperatorFirst ? remote : local;
            var skipped = order.OperatorFirst ? local : remote;
            var firstWorker = order.OperatorFirst ? operatorId : gate.ObservationWorkerId!.Value;
            var used = await AssertEmployeeBudgetAsync(db, pair.Organization);
            var neighborUsed = await AssertEmployeeBudgetAsync(db, pair.OtherOrganization);
            var oldNeighbor = await ReadToolObservationCompletionAsync(db, neighbor);
            var oldSkipped = await ReadToolObservationCompletionAsync(db, skipped);
            var audit = new AuditVerifier(services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var prior = await audit.VerifyAsync();
            Assert.True(prior.Ok && prior.CheckedCount > 0);
            var independent = await CaptureBudgetOwnerIndependentStateAsync(db);
            var bytes = MemberToolSnapshot.Create(ObserveDefinitions(CapacityListing), null).Encode().LongLength;
            var plan = new BudgetPlan(db.Database.GetDbConnection().Database, Environment.ProcessId, gate.InstallationId,
                pair.Clock.Now, remote.Pin, remote.Consumer, remote.SessionId);
            Signal(key + ".plan", JsonSerializer.Serialize(new CapacityPlan(plan, operatorId, pair.Remote.ConnectionId)));
            Assert.Equal("ready", await AwaitSignalAsync(key + ".ready"));
            Task Here() => ReadCapacityParticipantAsync(order, services, local, pair.Local.ConnectionId, !order.OperatorFirst);
            async Task There()
            {
                Signal(key + ".start", "start");
                Assert.Equal("listed", await AwaitSignalAsync(key + ".result"));
            }
            var first = order.OperatorFirst ? There() : Here();
            async Task CheckHolderAsync()
            {
                Assert.False(first.IsCompleted);
                Assert.True(File.Exists(Handshake(key + ".first-active")));
                Assert.False(File.Exists(Handshake(key + ".second-active")));
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, pair.Organization));
                Assert.True(await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM public."SyntheticEmployeeObservationSlots"
                        WHERE "OrganizationId" = {pair.Organization} AND "WorkerId" = {firstWorker}
                        AND "ActivationId" = {held.Pin.ActivationId}) AS "Value"
                    """).SingleAsync());
                Assert.Equal(used, await AssertEmployeeBudgetAsync(db, pair.Organization));
                await AssertNoBudgetLocksAsync(db);
                await AssertNoHeldSlotAsync(db);
                // Idle pool connections are expected. Neither writer may leave
                // an open transaction (including idle in transaction) across pages.
                Assert.False(await db.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_stat_activity
                        WHERE datname = current_database() AND pid <> pg_backend_pid()
                          AND application_name IN ('employee-recorder', 'employee-operator')
                          AND xact_start IS NOT NULL) AS "Value"
                    """).SingleAsync());
            }
            try
            {
                Assert.Equal("waiting", await AwaitSignalAsync(key + ".between"));
                await CheckHolderAsync();
                if (order.OperatorFirst) await Here();
                else await There();
                await CheckHolderAsync();
                AssertToolObservationReviewAgeSlots(oldSkipped, await ReadToolObservationCompletionAsync(db, skipped));
                await AssertEmployeeBudgetDecisionAsync(db, skipped.Pin.ActivationId, oldSkipped.Revision, "saved");
                Assert.True(await db.Set<MemberToolReadHead>().AsNoTracking()
                    .AnyAsync(h => h.ActivationId == skipped.Pin.ActivationId));

                var activeInB = false;
                await ReadCapacityCatalogAsync(services, neighbor, pair.Neighbor.ConnectionId, true, async _ =>
                {
                    await CheckHolderAsync();
                    Assert.Equal(1, await ActiveEmployeeObservationsAsync(db, pair.OtherOrganization));
                }, () => activeInB = true);
                Assert.True(activeInB);
                var updated = await ReadToolObservationCompletionAsync(db, neighbor);
                Assert.Equal(oldNeighbor.SnapshotId, updated.PreviousId);
                Assert.Equal(updated.SnapshotId, (await observer.ReadAsync(neighbor, default)).SnapshotId);
                Assert.Equal(neighborUsed + bytes, await AssertEmployeeBudgetAsync(db, pair.OtherOrganization));
                Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.OtherOrganization));
                await CheckHolderAsync();
            }
            finally { Signal(key + ".continue", "continue"); }
            await first;
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.Organization));
            Assert.Equal(used + (order.SameGrant ? 0 : bytes), await AssertEmployeeBudgetAsync(db, pair.Organization));
            AssertToolObservationReviewAgeSlots(oldSkipped, await ReadToolObservationCompletionAsync(db, skipped));
            if (order.OperatorFirst)
            {
                await ReadCapacityCatalogAsync(services, local, pair.Local.ConnectionId, true);
                Assert.Equal(MemberToolStatus.Current, (await observer.ReadAsync(local, default)).Status);
            }
            else
            {
                Signal(key + ".retry", "again");
                Assert.Equal("current", await AwaitSignalAsync(key + ".fresh"));
            }
            var final = await ReadToolObservationCompletionAsync(db, skipped);
            Assert.Equal(oldSkipped.SnapshotId, final.PreviousId);
            Assert.NotEqual(oldSkipped.SnapshotId, final.SnapshotId);
            await AssertEmployeeBudgetDecisionAsync(db, skipped.Pin.ActivationId, final.Revision, "saved");
            Assert.Equal(used + (order.SameGrant ? bytes : 2 * bytes), await AssertEmployeeBudgetAsync(db, pair.Organization));
            Assert.Equal(neighborUsed + bytes, await AssertEmployeeBudgetAsync(db, pair.OtherOrganization));
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.Organization));
            Assert.Equal(prior, await audit.VerifyAsync());
            Assert.Equal(independent, await CaptureBudgetOwnerIndependentStateAsync(db));
            Signal(key + ".checked", "checked");
            Signal(key, "isolated-fresh");
        });
}
