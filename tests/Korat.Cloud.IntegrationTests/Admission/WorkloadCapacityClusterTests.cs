using System.Collections.Concurrent;
using System.Diagnostics;
using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.TestingHost;
using Xunit.Abstractions;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);
    private static readonly WorkloadLimit LocalLimit = new(256, 1024, 1024 * 1024);
    private static readonly WorkloadBudget LocalBudget = new(LocalLimit, LocalLimit, LocalLimit);

    [CapacityPostgresFact]
    public async Task Customer_bytes_span_workloads_and_pool_versions_change_independently()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var first = policy.Grants[0].Route;
        var other = policy.Grants[1].Route;
        var sameCustomer = other with { Caller = other.Caller with { Customer = first.Caller.Customer } };
        var grant = new WorkloadGrant(sameCustomer, GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
        policy = policy with { Grants = policy.Grants.Add(grant) };
        var pool = new CapacityPool(policy.Organization.Value, WorkloadTraffic.CustomerFacing);
        await db.ProvisionAsync(pool, LocalBudget with { PerCustomer = LocalLimit with { Bytes = 20 } },
            windowMs: 300_000, version: 2);
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var stale = CreateGateway(policy, factories[0]).Admission;
        var a = CreateGateway(policy, factories[0], customerVersion: 2).Admission;
        var b = CreateGateway(policy, factories[1], customerVersion: 2).Admission;

        AssertWithheld(Unavailable, await stale.RunAsync(first, 4, 6, Reply));
        AssertDelivered(await stale.RunAsync(policy.Grants[2].Route, 4, 6, Reply));
        AssertDelivered(await a.RunAsync(first, 4, 6, Reply));
        AssertWithheld(Overloaded, await b.RunAsync(sameCustomer, 4, 7, Reply));
        AssertDelivered(await b.RunAsync(sameCustomer, 4, 6, Reply));
        AssertDelivered(await a.RunAsync(other, 5, 15, Reply));
        AssertWithheld(Overloaded, await a.RunAsync(first, 0, 1, Reply));
        AssertDelivered(await a.RunAsync(policy.Grants[2].Route, 5, 15, Reply));
    }

    [CapacityPostgresFact]
    public async Task Two_silos_enforce_one_shared_capacity_and_preserve_other_pools()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var first = CreatePolicy();
        var second = CreatePolicy();
        await ProvisionAsync(db, first, WorkloadTraffic.CustomerFacing, 2);
        await ProvisionAsync(db, first, WorkloadTraffic.Internal, 2);
        await ProvisionAsync(db, second, WorkloadTraffic.CustomerFacing, 2);
        await ProvisionAsync(db, second, WorkloadTraffic.Internal, 2);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);

        var gateways = Enumerable.Range(0, 4)
            .Select(i => CreateGateway(first, factories[i % 2])).ToArray();
        var other = factories.Select(factory => CreateGateway(second, factory)).ToArray();
        await RunLoadAsync(first.Grants[0].Route, first.Grants[1].Route, first.Grants[2].Route,
            second.Grants[0].Route, WorkloadTraffic.CustomerFacing, "first phase");
        await RunLoadAsync(first.Grants[2].Route, first.Grants[3].Route, first.Grants[0].Route,
            second.Grants[2].Route, WorkloadTraffic.Internal, "warm cluster");

        async Task RunLoadAsync(WorkloadRoute hot, WorkloadRoute alternateHot, WorkloadRoute reserved,
            WorkloadRoute otherOrg, WorkloadTraffic traffic, string warmth)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var offers = new List<Task<WorkloadResult>>();
            var held = new List<Task<WorkloadResult>>();
            var latency = new ConcurrentBag<double>();
            var heldCallbacks = 0;
            var unexpectedCallbacks = 0;
            using var process = Process.GetCurrentProcess();
            var rssBefore = ReadRss();
            var elapsed = Stopwatch.StartNew();
            long rssUnderLoad = 0;
            const int burstCount = 48;

            try
            {
                // Hold work outside the grain, on independent gateways attached to each silo.
                await HoldAsync(gateways[0], hot);
                await HoldAsync(gateways[1], alternateHot);

                // Keep those two callbacks blocked until *every* rejected offer finishes.
                // The watchdog catches waiting/backpressure regressions; no latency SLO is asserted.
                var firstWave = Burst(0, burstCount / 2);
                var independentWork = Task.WhenAll(
                    HoldAsync(gateways[2], reserved),
                    HoldAsync(gateways[3], reserved),
                    HoldAsync(other[0], otherOrg),
                    HoldAsync(other[1], otherOrg));
                var secondWave = Burst(burstCount / 2, burstCount / 2);
                var burst = Task.WhenAll(firstWave.Concat(secondWave));
                await Task.WhenAll(burst, independentWork).WaitAsync(Watchdog);
                Assert.All(await burst, result =>
                {
                    Assert.Equal(Overloaded, result.Decision);
                    Assert.True(result.Response.IsEmpty);
                });
                Assert.Equal(0, Volatile.Read(ref unexpectedCallbacks));

                Assert.Equal(6, Volatile.Read(ref heldCallbacks));
                Assert.All(held, pending => Assert.False(pending.IsCompleted));
                rssUnderLoad = ReadRss();
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(offers).WaitAsync(Watchdog);
            }

            elapsed.Stop();
            var results = await Task.WhenAll(offers);
            Assert.Equal(6, results.Count(result => result.Decision == Admitted));
            Assert.Equal(burstCount, results.Count(result => result.Decision == Overloaded));
            Assert.All(await Task.WhenAll(held), AssertDelivered);
            Assert.Equal(offers.Count, latency.Count);
            var samples = latency.Order().ToArray();
            output.WriteLine(
                $"{traffic}, {warmth}: 2 silos, 6 gateways, offered={results.Length}, admitted=6, " +
                $"overloaded={burstCount} (hot admitted=2, reserve admitted=2, other org admitted=2), " +
                $"elapsed={elapsed.Elapsed.TotalMilliseconds:F1} ms, " +
                $"offered/s={results.Length / elapsed.Elapsed.TotalSeconds:F1}, " +
                $"admitted/s={6 / elapsed.Elapsed.TotalSeconds:F1}, decision ms " +
                $"p50={Percentile(.50):F2} p95={Percentile(.95):F2} p99={Percentile(.99):F2}");
            output.WriteLine($"Test process RSS MiB before={rssBefore / 1048576.0:F1}, " +
                $"under load={rssUnderLoad / 1048576.0:F1}, after={ReadRss() / 1048576.0:F1}; " +
                $"managed heap MiB={GC.GetTotalMemory(false) / 1048576.0:F1}");

            // A normal completion returns the slot to the same pool on another gateway.
            AssertDelivered(await gateways[3].Admission.RunAsync(hot, 1, 1, Reply));

            Task<WorkloadResult>[] Burst(int offset, int count) => Enumerable.Range(offset, count).Select(i =>
                Offer(gateways[i % gateways.Length], i % 2 == 0 ? hot : alternateHot, Unexpected)).ToArray();

            async Task HoldAsync(Gateway gateway, WorkloadRoute route)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = Offer(gateway, route, async (partition, ct) =>
                {
                    Interlocked.Increment(ref heldCallbacks);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    return new(partition, new byte[] { 7 });
                });
                held.Add(pending);
                await AssertEnteredAsync(entered, pending);
            }

            Task<WorkloadResponse> Unexpected(WorkloadPartition partition, CancellationToken ct)
            {
                Interlocked.Increment(ref unexpectedCallbacks);
                return Reply(partition, ct);
            }

            Task<WorkloadResult> Offer(Gateway gateway, WorkloadRoute route,
                Func<WorkloadPartition, CancellationToken, Task<WorkloadResponse>> dispatch)
            {
                var pending = MeasureAsync();
                offers.Add(pending);
                return pending;

                async Task<WorkloadResult> MeasureAsync()
                {
                    var started = Stopwatch.GetTimestamp();
                    var dispatched = false;
                    var result = await gateway.Admission.RunAsync(route, 1, 1, (partition, ct) =>
                    {
                        dispatched = true;
                        latency.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        return dispatch(partition, ct);
                    });
                    if (!dispatched)
                        latency.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return result;
                }
            }

            double Percentile(double fraction) => samples[(int)Math.Ceiling(samples.Length * fraction) - 1];
            long ReadRss()
            {
                process.Refresh();
                return process.WorkingSet64;
            }
        }
    }

    [CapacityPostgresFact]
    public async Task Withdrawal_does_not_free_running_work_and_unsafe_replies_are_withheld()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var first = CreateGateway(policy, factories[0]);
        var second = CreateGateway(policy, factories[1]);
        var hot = policy.Grants[0].Route;
        var otherRoute = policy.Grants[1].Route;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchToken = CancellationToken.None;
        var calls = 0;
        var pending = first.Admission.RunAsync(hot, 1, 1, async (partition, ct) =>
        {
            dispatchToken = ct;
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            // Model a backend that continues working even after cancellation.
            await release.Task;
            return new(partition, new byte[] { 7 });
        });

        try
        {
            await AssertEnteredAsync(entered, pending);
            Assert.True(first.Local.Install(policy with { Revision = 2, Grants = policy.Grants.RemoveAt(0) }));
            Assert.True(dispatchToken.IsCancellationRequested);
            AssertWithheld(Denied, await first.Admission.RunAsync(hot, 1, 1, Unexpected));
            AssertWithheld(Overloaded, await second.Admission.RunAsync(otherRoute, 1, 1, Unexpected));
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(Watchdog);
        }

        AssertWithheld(Denied, await pending);
        Assert.Equal(1, Volatile.Read(ref calls));

        AssertWithheld(Denied, await second.Admission.RunAsync(otherRoute, 1, 1, (partition, _) =>
        {
            var wrongRecipient = partition with { Grant = partition.Grant with { Binding = Guid.NewGuid() } };
            return Task.FromResult(new WorkloadResponse(wrongRecipient, new byte[] { 7 }));
        }));

        // An acknowledged stop can release capacity even after a disconnect.
        using var disconnected = new CancellationTokenSource();
        var observedDisconnect = false;
        AssertWithheld(Denied, await second.Admission.RunAsync(otherRoute, 1, 1, (partition, token) =>
        {
            disconnected.Cancel();
            observedDisconnect = token.IsCancellationRequested;
            return Task.FromResult(new WorkloadResponse(partition, new byte[] { 8 }, Stopped: true));
        }, disconnected.Token));
        Assert.True(observedDisconnect);
        AssertDelivered(await first.Admission.RunAsync(otherRoute, 1, 1, Reply));

        var failures = 0;
        AssertWithheld(Indeterminate, await second.Admission.RunAsync(otherRoute, 1, 1, (_, _) =>
        {
            Interlocked.Increment(ref failures);
            throw new InvalidOperationException("Synthetic dispatch failure.");
        }));
        Assert.Equal(1, Volatile.Read(ref failures));
        AssertWithheld(Overloaded, await first.Admission.RunAsync(otherRoute, 1, 1, Unexpected));
        var pool = new CapacityPool(policy.Organization.Value, WorkloadTraffic.CustomerFacing);
        Assert.True(await pool.Coordinator(factories[0]).FenceStoppedWorkerAsync(second.Worker, CancellationToken.None));
        var replacement = CreateGateway(policy, factories[1]);
        AssertDelivered(await replacement.Admission.RunAsync(otherRoute, 1, 1, Reply));

        var unprovisioned = CreatePolicy();
        var missingPool = CreateGateway(unprovisioned, factories[0]);
        AssertWithheld(Unavailable, await missingPool.Admission.RunAsync(unprovisioned.Grants[0].Route, 1, 1,
            Unexpected));
        Assert.Equal(1, Volatile.Read(ref calls));

        Task<WorkloadResponse> Unexpected(WorkloadPartition partition, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return Reply(partition, ct);
        }
    }

    [CapacityPostgresFact]
    public async Task Store_outage_withholds_the_result_and_a_new_cluster_honors_the_old_charge()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var route = policy.Grants[0].Route;
        var pool = new CapacityPool(policy.Organization.Value, WorkloadTraffic.CustomerFacing);
        // At most two charged operations in a window, only one running at once.
        await db.ProvisionAsync(pool, LocalBudget with
        {
            Total = new WorkloadLimit(1, 2, 20)
        }, windowMs: 300_000, leaseMs: 120_000);

        var executions = 0;
        Guid worker;
        await using (var old = BuildCluster(db))
        {
            await old.DeployAsync();
            var original = CreateGateway(policy, GetFactories(old, db)[0]);
            worker = original.Worker;
            var reply = await original.Admission.RunAsync(route, 4, 6, async (recipient, token) =>
            {
                Interlocked.Increment(ref executions);
                // Only this new disposable database is affected. Completion and
                // the next admission must both fail closed while storage is absent.
                await db.ExecuteAsync("ALTER SCHEMA workload_capacity RENAME TO offline_capacity");
                return await Reply(recipient, token);
            });
            AssertWithheld(Indeterminate, reply);
            AssertWithheld(Unavailable, await original.Admission.RunAsync(route, 4, 6, Count));
        }

        await db.ExecuteAsync("ALTER SCHEMA offline_capacity RENAME TO workload_capacity");
        await using var replacement = BuildCluster(db);
        await replacement.DeployAsync();
        var factories = GetFactories(replacement, db);
        var fresh = CreateGateway(policy, factories[1]);
        AssertWithheld(Overloaded, await fresh.Admission.RunAsync(route, 4, 6, Count));
        Assert.Equal(1, executions);
        Assert.True(await pool.Coordinator(factories[0]).FenceStoppedWorkerAsync(worker, CancellationToken.None));
        AssertDelivered(await fresh.Admission.RunAsync(route, 4, 6, Count));
        AssertWithheld(Overloaded, await fresh.Admission.RunAsync(route, 4, 6, Count));
        Assert.Equal(2, executions);

        Task<WorkloadResponse> Count(WorkloadPartition recipient, CancellationToken token)
        {
            Interlocked.Increment(ref executions);
            return Reply(recipient, token);
        }
    }

    private static InProcessTestCluster BuildCluster(CapacityDatabase db)
    {
        var builder = new InProcessTestClusterBuilder(initialSilosCount: 2);
        builder.Options.ConfigureFileLogging = false;
        // Match the application serializer on every silo and the client.
        builder.ConfigureHost(host => host.Services.AddSerializer(serializer =>
            serializer.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) =>
            silo.Services.AddSingleton<IDbContextFactory<KoratDbContext>>(db.Factory));
        return builder.Build();
    }

    private static IGrainFactory[] GetFactories(InProcessTestCluster cluster, CapacityDatabase db)
    {
        var silos = cluster.GetActiveSilos().ToArray();
        Assert.Equal(2, silos.Length);
        var factories = silos.Select(silo =>
        {
            Assert.Same(db.Factory, silo.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            return silo.ServiceProvider.GetRequiredService<IGrainFactory>();
        }).ToArray();
        Assert.NotSame(factories[0], factories[1]);
        return factories;
    }

    private static async Task AssertEnteredAsync(TaskCompletionSource entered, Task<WorkloadResult> pending)
    {
        var completed = await Task.WhenAny(entered.Task, pending).WaitAsync(Watchdog);
        if (completed == pending)
            Assert.Fail($"Expected callback entry, got {(await pending).Decision}.");
    }

    private static void AssertDelivered(WorkloadResult result)
    {
        Assert.Equal(Admitted, result.Decision);
        Assert.Equal(new byte[] { 7 }, result.Response.ToArray());
    }

    private static void AssertWithheld(WorkloadDecision expected, WorkloadResult result)
    {
        Assert.Equal(expected, result.Decision);
        Assert.True(result.Response.IsEmpty);
    }

    private static Task<WorkloadResponse> Reply(WorkloadPartition partition, CancellationToken ct) =>
        Task.FromResult(new WorkloadResponse(partition, new byte[] { 7 }));

    private static Task ProvisionAsync(CapacityDatabase db, WorkloadPolicy policy, WorkloadTraffic traffic,
        int concurrent) => db.ProvisionAsync(new CapacityPool(policy.Organization.Value, traffic),
        new WorkloadBudget(LocalLimit with { Concurrent = concurrent }, LocalLimit, LocalLimit),
        windowMs: 300_000, leaseMs: 120_000);

    private sealed record Gateway(LocalWorkloadAdmission Local, CoordinatedWorkloadAdmission Admission, Guid Worker);

    private static Gateway CreateGateway(WorkloadPolicy policy, IGrainFactory factory, long customerVersion = 1,
        WorkloadSessionLimits? sessionLimits = null, IWorkloadAuthority? authority = null)
    {
        var local = new LocalWorkloadAdmission(policy.Organization, LocalBudget, LocalBudget,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeProvider.System,
            sessionLimits, authority);
        Assert.True(local.Install(policy));
        var worker = Guid.NewGuid();
        return new(local, new CoordinatedWorkloadAdmission(local, factory, worker,
            new WorkloadBudgetVersions(1, customerVersion), TimeProvider.System), worker);
    }

    private static WorkloadPolicy CreatePolicy()
    {
        var org = OrganizationId.New();
        var space = SpaceId.New();
        var service = McpServerId.New();
        var consumer = ConsumerId.New();
        var publicA = Registration(WorkloadTraffic.CustomerFacing);
        var publicB = Registration(WorkloadTraffic.CustomerFacing);
        var staffA = Registration(WorkloadTraffic.Internal);
        var staffB = Registration(WorkloadTraffic.Internal);
        return new(org, 1, [publicA, publicB, staffA, staffB],
            [Grant(publicA, Guid.NewGuid()), Grant(publicB, Guid.NewGuid()), Grant(staffA, null), Grant(staffB, null)]);

        WorkloadRegistration Registration(WorkloadTraffic traffic) =>
            new(org, space, Guid.NewGuid(), 1, traffic.ToString(), UserId.New(), traffic);

        WorkloadGrant Grant(WorkloadRegistration registration, Guid? customer)
        {
            var caller = new VerifiedWorkload(org, space, registration.Workload, 1,
                registration.Audience, consumer, customer, null);
            return new(new(caller, service, 1), GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
        }
    }
}
