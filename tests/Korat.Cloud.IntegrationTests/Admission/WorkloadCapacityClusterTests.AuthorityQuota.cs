using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [Fact]
    public Task Withdrawn_customer_preflight_preserves_the_last_shared_workload_request() =>
        AssertPreflightLeavesBudgetAsync(LocalLimit with { Requests = 1 }, Denied,
            () => Task.FromResult(false));

    [Fact]
    public Task Unavailable_customer_preflight_preserves_the_last_shared_workload_bytes() =>
        AssertPreflightLeavesBudgetAsync(LocalLimit with { Bytes = 2 }, Unavailable,
            () => Task.FromException<bool>(new IOException()));

    private static async Task AssertPreflightLeavesBudgetAsync(WorkloadLimit limit, WorkloadDecision expected,
        Func<Task<bool>> failedRead)
    {
        var timing = new SessionTimingHarness();
        var (policy, routeA, routeB) = SharedCustomerQuotaPolicy(timing);
        var withdraw = false;
        var failedChecks = 0;
        var gate = CreateQuotaGateway(timing, policy, limit, new TestAuthority(partition =>
        {
            if (!withdraw || partition.Grant.Route != routeA) return Task.FromResult(true);
            failedChecks++;
            return failedRead();
        }));
        var a = await OpenAuthoritySessionAsync(gate, routeA);
        var b = await OpenAuthoritySessionAsync(gate, routeB);
        var calls = 0;
        withdraw = true;

        AssertWithheld(expected, await a.Run(Call, Dispatch, responseLimit: 1).WaitAsync(Watchdog));
        Assert.Equal(1, failedChecks);
        Assert.Equal(0, calls);
        Assert.Empty(timing.Reserves);
        Assert.Empty(timing.Starts);
        Assert.Empty(timing.Finishes);

        // The still-approved recipient can spend the same workload's last quota
        // without refreshing or reopening its existing session.
        AssertSessionPayload(await b.Run(Call, Dispatch, responseLimit: 1).WaitAsync(Watchdog), 7);
        AssertWithheld(Overloaded, await b.Run(Call, Dispatch, responseLimit: 1).WaitAsync(Watchdog));
        Assert.Equal(1, calls);
        AssertSingleQuotaReservation(timing, routeB);

        Task<WorkloadSessionResponse> Dispatch(WorkloadSessionTarget target, CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return ReplyTo(target, 7);
        }
    }

    [Fact]
    public async Task Pending_authority_checks_bound_concurrency_and_commit_the_last_workload_budget_once()
    {
        var timing = new SessionTimingHarness();
        var (policy, routeA, routeB) = SharedCustomerQuotaPolicy(timing);
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var gate = CreateQuotaGateway(timing, policy, new(2, 1, 2), new TestAuthority(partition =>
        {
            if (!hold) return Task.FromResult(true);
            if (partition.Grant.Route == routeA && enteredA.TrySetResult()) return replyA.Task;
            if (partition.Grant.Route == routeB && enteredB.TrySetResult()) return replyB.Task;
            return Task.FromResult(true);
        }));
        var a = await OpenAuthoritySessionAsync(gate, routeA);
        var b = await OpenAuthoritySessionAsync(gate, routeB);
        var calls = 0;
        hold = true;

        var pendingA = a.Run(Call, Dispatch, responseLimit: 1);
        var pendingB = b.Run(Call, Dispatch, responseLimit: 1);
        try
        {
            await AssertEnteredAsync(enteredA, pendingA);
            await AssertEnteredAsync(enteredB, pendingB);
            Assert.False(pendingA.IsCompleted);
            Assert.False(pendingB.IsCompleted);
            // The two authority reads occupy both concurrency slots even
            // though neither has committed request or byte quota yet.
            var third = a.Run(Call, Dispatch, responseLimit: 1);
            Assert.True(third.IsCompleted);
            AssertWithheld(Overloaded, await third.WaitAsync(Watchdog));
            Assert.Empty(timing.Reserves);
            Assert.Equal(0, Volatile.Read(ref calls));
        }
        finally
        {
            replyA.TrySetResult(true);
            replyB.TrySetResult(true);
            await Task.WhenAll(pendingA, pendingB).WaitAsync(Watchdog);
        }

        var results = await Task.WhenAll(pendingA, pendingB).WaitAsync(Watchdog);
        var admitted = Assert.Single(results, result => result.Decision == Admitted);
        AssertSessionPayload(admitted, 7);
        AssertWithheld(Overloaded, Assert.Single(results, result => result.Decision != Admitted));
        var winner = ReferenceEquals(admitted, results[0]) ? routeA : routeB;
        Assert.Equal(1, Volatile.Read(ref calls));
        AssertSingleQuotaReservation(timing, winner);
        AssertWithheld(Overloaded, await b.Run(Call, Dispatch, responseLimit: 1).WaitAsync(Watchdog));
        Assert.Equal(1, Volatile.Read(ref calls));
        AssertSingleQuotaReservation(timing, winner);

        Task<WorkloadSessionResponse> Dispatch(WorkloadSessionTarget target, CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return ReplyTo(target, 7);
        }
    }

    private static (WorkloadPolicy Policy, WorkloadRoute RouteA, WorkloadRoute RouteB) SharedCustomerQuotaPolicy(
        SessionTimingHarness timing)
    {
        var policy = timing.Policy;
        var routeA = timing.Route;
        var routeB = routeA with { Caller = routeA.Caller with { Customer = Guid.NewGuid() } };
        var grantB = new WorkloadGrant(routeB, GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(routeA.Caller.Workload, routeB.Caller.Workload);
        Assert.NotEqual(routeA.Caller.Customer, routeB.Caller.Customer);
        return (policy with { Grants = policy.Grants.Add(grantB) }, routeA, routeB);
    }

    private static Gateway CreateQuotaGateway(SessionTimingHarness timing, WorkloadPolicy policy,
        WorkloadLimit limit, IWorkloadAuthority authority)
    {
        var local = new LocalWorkloadAdmission(policy.Organization, LocalBudget,
            LocalBudget with { PerWorkload = limit }, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(5), TimeProvider.System, SessionLimits, authority);
        Assert.True(local.Install(policy));
        var worker = Guid.NewGuid();
        return new(local, new CoordinatedWorkloadAdmission(local, timing.Factory, worker,
            new(1, 1), TimeProvider.System), worker);
    }

    private static void AssertSingleQuotaReservation(SessionTimingHarness timing, WorkloadRoute route)
    {
        var reserve = Assert.Single(timing.Reserves).Request;
        Assert.Equal(route.Caller.Workload, reserve.Workload);
        Assert.Equal(route.Caller.Customer, reserve.Customer);
        Assert.Equal(2L, reserve.Bytes);
        var start = Assert.Single(timing.Starts);
        var finish = Assert.Single(timing.Finishes);
        Assert.Equal((reserve.Worker, timing.Permit), (start.Worker, start.Permit));
        Assert.Equal((reserve.Worker, timing.Permit), (finish.Worker, finish.Permit));
    }
}
