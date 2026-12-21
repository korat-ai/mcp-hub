using Korat.Cloud.Gateways.Admission;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [CapacityPostgresFact]
    public async Task Shared_withdrawal_fences_reservation_dispatch_and_final_delivery()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var writer = new PostgresWorkloadAuthority(db.Factory);
        foreach (var boundary in new[] { "reserve", "dispatch", "deliver" })
        {
            var timing = new SessionTimingHarness();
            var policy = timing.Policy;
            Assert.True(await writer.PublishAsync(policy, 0));
            var gate = CreateGateway(policy, timing.Factory, sessionLimits: SessionLimits,
                authority: new PostgresWorkloadAuthority(db.Factory));
            var calls = 0;
            Task<bool> Withdraw(CancellationToken ct) => writer.PublishAsync(
                policy with { Revision = 2, Grants = policy.Grants.RemoveAt(0) }, policy.Revision, ct);
            if (boundary == "reserve") Assert.True(await Withdraw(default));
            if (boundary == "dispatch") timing.OnStart = Withdraw;
            if (boundary == "deliver") timing.OnFinish = Withdraw;

            var result = await gate.Admission.RunAsync(timing.Route, 1, 1, (recipient, token) =>
            {
                calls++;
                return Reply(recipient, token);
            });
            AssertWithheld(Denied, result);
            Assert.Equal(boundary == "deliver" ? 1 : 0, calls);
            if (boundary == "reserve")
            {
                Assert.Empty(timing.Reserves);
                Assert.Empty(timing.Starts);
                Assert.Empty(timing.Finishes);
            }
            else
            {
                Assert.Single(timing.Reserves);
                var start = Assert.Single(timing.Starts);
                var finish = Assert.Single(timing.Finishes);
                Assert.Equal((gate.Worker, timing.Permit), (start.Worker, start.Permit));
                Assert.Equal((start.Worker, start.Permit), (finish.Worker, finish.Permit));
            }
        }
    }

    [CapacityPostgresFact]
    public async Task Authority_outage_during_finish_withholds_a_cache_hit_and_requires_fresh_policy()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var timing = new SessionTimingHarness();
        var policy = timing.Policy;
        var writer = new PostgresWorkloadAuthority(db.Factory);
        Assert.True(await writer.PublishAsync(policy, 0));
        var gate = CreateGateway(policy, timing.Factory, sessionLimits: SessionLimits,
            authority: new PostgresWorkloadAuthority(db.Factory));
        Assert.Equal(Unavailable, gate.Local.OpenSession(timing.Route, out _));
        Assert.Equal(Unavailable, gate.Local.Admit(timing.Route, 1, 1, out _));
        var session = await OpenAuthoritySessionAsync(gate, timing.Route);
        AssertSessionPayload(await session.Run(Discover, (target, _) => ReplyTo(target, 9)), 9);
        timing.OnFinish = async _ =>
        {
            await db.ExecuteAsync("ALTER SCHEMA workload_authority RENAME TO authority_offline");
            return true;
        };
        AssertWithheld(Unavailable, await session.Run(Discover, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(2, timing.Finishes.Count);
        timing.OnFinish = _ => Task.FromResult(true);
        await db.ExecuteAsync("ALTER SCHEMA authority_offline RENAME TO workload_authority");
        AssertWithheld(Denied, await session.Run(Call, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(Denied, (await gate.Local.OpenSessionAsync(timing.Route)).Decision);
        Assert.False(gate.Local.Install(policy));
        var fresh = policy with { Revision = policy.Revision + 1 };
        Assert.True(await writer.PublishAsync(fresh, policy.Revision));
        Assert.True(gate.Local.Install(fresh));
        var replacement = await OpenAuthoritySessionAsync(gate, timing.Route);
        AssertSessionPayload(await replacement.Run(Discover, (target, _) => ReplyTo(target, 10)), 10);
        AssertWithheld(Denied, await session.Run(Discover, (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task Late_authority_replies_never_reopen_a_session_or_retire_a_replacement()
    {
        foreach (var granted in new[] { true, false })
        {
            var timing = new SessionTimingHarness();
            var policy = timing.Policy;
            var old = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = CreateGateway(policy, timing.Factory, sessionLimits: SessionLimits, authority:
                new TestAuthority(partition => partition.PolicyRevision == policy.Revision ? old.Task : Task.FromResult(true)));
            var pending = gate.Local.OpenSessionAsync(timing.Route);
            Assert.False(pending.IsCompleted);
            var updated = policy.Grants[0] with { Generation = policy.Grants[0].Generation + 1 };
            Assert.True(gate.Local.Install(policy with { Revision = 2, Grants = policy.Grants.SetItem(0, updated) }));
            var replacement = await OpenAuthoritySessionAsync(gate, timing.Route);
            old.SetResult(granted);
            var late = await pending.WaitAsync(Watchdog);
            Assert.Equal(Denied, late.Decision);
            Assert.Null(late.Session);
            AssertSessionPayload(await replacement.Run(Call, (target, _) => ReplyTo(target, 4)), 4);
        }
    }

    [Fact]
    public async Task Authority_read_deadline_rejects_a_late_approval_even_when_the_reader_ignores_cancellation()
    {
        var clock = new AdmissionClock();
        var policy = CreatePolicy();
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new LocalWorkloadAdmission(policy.Organization, LocalBudget, LocalBudget,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), clock,
            SessionLimits, new TestAuthority(_ => held.Task));
        Assert.True(gate.Install(policy));
        var route = policy.Grants[0].Route;
        var pending = gate.OpenSessionAsync(route);
        Assert.False(pending.IsCompleted);
        clock.AdvanceTo(2);
        var opened = await pending.WaitAsync(Watchdog);
        Assert.Equal(Unavailable, opened.Decision);
        Assert.Null(opened.Session);
        held.SetResult(true);
        Assert.Equal(Denied, (await gate.OpenSessionAsync(route)).Decision);
    }

    [Fact]
    public async Task A_delayed_approval_spends_the_current_customer_window_and_cancellation_spends_nothing()
    {
        var timing = new SessionTimingHarness();
        var policy = timing.Policy;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = LocalBudget with { PerCustomer = LocalLimit with { Requests = 1, Bytes = 2 } };
        var gate = new LocalWorkloadAdmission(policy.Organization, LocalBudget, budget,
            TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), timing.Clock,
            authority: new TestAuthority(_ => ready.Task));
        Assert.True(gate.Install(policy));
        var adapter = new CoordinatedWorkloadAdmission(gate, timing.Factory, timing.Worker, new(1, 1), timing.Clock);
        Task<WorkloadResult> Attempt(CancellationToken token = default) =>
            adapter.RunAsync(timing.Route, 1, 1, Reply, token);

        using var cancel = new CancellationTokenSource();
        var cancelled = Attempt(cancel.Token);
        Assert.False(cancelled.IsCompleted);
        cancel.Cancel();
        AssertWithheld(Denied, await cancelled.WaitAsync(Watchdog));
        var crossing = Attempt();
        Assert.False(crossing.IsCompleted);
        Assert.Empty(timing.Reserves);
        timing.Clock.AdvanceTo(1);
        ready.SetResult(true);
        AssertDelivered(await crossing.WaitAsync(Watchdog));
        AssertWithheld(Overloaded, await Attempt());
        Assert.Single(timing.Reserves);
        timing.Clock.AdvanceTo(2);
        AssertDelivered(await Attempt());
        Assert.Equal(2, timing.Reserves.Count);
    }

    [Fact]
    public async Task A_reused_worker_buffer_cannot_change_a_reply_during_final_checks()
    {
        var timing = new SessionTimingHarness();
        var gate = CreateGateway(timing.Policy, timing.Factory, authority: new TestAuthority(_ => Task.FromResult(true)));
        var shared = new byte[] { 7 };
        timing.OnFinish = _ =>
        {
            shared[0] = 9;
            return Task.FromResult(true);
        };
        var result = await gate.Admission.RunAsync(timing.Route, 1, 1,
            (recipient, _) => Task.FromResult(new WorkloadResponse(recipient, shared)));
        Assert.Equal(9, shared[0]);
        AssertDelivered(result);
    }

    [Fact]
    public async Task Lost_authority_signals_stop_but_an_unconfirmed_worker_keeps_its_charge()
    {
        var timing = new SessionTimingHarness();
        var authorityLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource<WorkloadResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = CreateGateway(timing.Policy, timing.Factory, authority: new TestAuthority(_ =>
            authorityLost.Task.IsCompleted ? throw new IOException() : Task.FromResult(true)));
        var calls = 0;
        var pending = gate.Admission.RunAsync(timing.Route, 1, 1, async (_, token) =>
        {
            calls++;
            using var registration = token.Register(() => stopped.TrySetResult());
            authorityLost.SetResult();
            return await receipt.Task;
        });
        try
        {
            await AssertEnteredAsync(stopped, pending);
            Assert.False(pending.IsCompleted);
            Assert.Empty(timing.Finishes);
        }
        finally
        {
            receipt.TrySetException(new IOException());
        }
        AssertWithheld(Indeterminate, await pending.WaitAsync(Watchdog));
        Assert.Single(timing.Starts);
        Assert.Empty(timing.Finishes);
        Assert.Equal(1, calls);
    }

    private sealed class TestAuthority(Func<WorkloadPartition, Task<bool>> check) : IWorkloadAuthority
    {
        public Task<bool> IsCurrentAsync(WorkloadPartition partition, CancellationToken ct) => check(partition);
    }
}
