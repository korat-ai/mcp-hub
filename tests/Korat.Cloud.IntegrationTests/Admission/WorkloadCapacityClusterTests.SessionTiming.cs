using System.Collections.Concurrent;
using System.Reflection;
using Korat.Cloud.Gateways.Admission;
using Orleans;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_reservation_reply_cannot_start_after_session_retirement(bool withdraw)
    {
        var timing = new SessionTimingHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<CapacityReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        timing.OnReserve = _ =>
        {
            entered.TrySetResult();
            return delayed.Task;
        };
        var pending = timing.Run(Call);
        try
        {
            await AssertEnteredAsync(entered, pending);
            timing.Retire(withdraw);
            // The successful reservation can reach us even after cancellation.
            delayed.TrySetResult(timing.Reserved());
            var result = await pending.WaitAsync(Watchdog);
            Assert.Contains(result.Decision, new[] { Denied, Unavailable });
            Assert.True(result.Response.IsEmpty);
            Assert.Single(timing.Reserves);
            Assert.Empty(timing.Starts);
            Assert.Equal(0, timing.Callbacks);
        }
        finally
        {
            delayed.TrySetResult(timing.Reserved());
            await pending.WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task Closing_withdrawing_or_expiring_a_session_cancels_a_reserve_even_without_a_reply()
    {
        var scenarios = new[]
        {
            (Timing: new SessionTimingHarness(), Retire: (Action<SessionTimingHarness>)(t => t.Retire(false))),
            (Timing: new SessionTimingHarness(), Retire: (Action<SessionTimingHarness>)(t => t.Retire(true))),
            (Timing: new SessionTimingHarness(sessionLifetime: TimeSpan.FromSeconds(2)),
                Retire: (Action<SessionTimingHarness>)(t => t.Clock.AdvanceTo(2))),
            (Timing: new SessionTimingHarness(leaseLifetime: TimeSpan.FromSeconds(2)),
                Retire: (Action<SessionTimingHarness>)(t => t.Clock.AdvanceTo(2)))
        };
        // Manual clocks never elapse the ten-second RPC timeout. The close,
        // withdrawal, session deadline and local lease deadline must signal the
        // RPC's actual token while its response is still outstanding.
        await Task.WhenAll(scenarios.Select(scenario => CheckAsync(scenario.Timing, scenario.Retire)));

        async Task CheckAsync(SessionTimingHarness timing, Action<SessionTimingHarness> retire)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource<CapacityReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration registration = default;
            timing.OnReserve = token =>
            {
                registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                return delayed.Task;
            };
            var pending = timing.Run(Call);
            try
            {
                await AssertEnteredAsync(entered, pending);
                retire(timing);
                await cancelled.Task.WaitAsync(Watchdog);
                Assert.False(delayed.Task.IsCompleted);
                Assert.True(Assert.Single(timing.Reserves).Token.IsCancellationRequested);
                Assert.Empty(timing.Starts);
                var result = await pending.WaitAsync(Watchdog);
                Assert.Contains(result.Decision, new[] { Denied, Unavailable });
                Assert.True(result.Response.IsEmpty);
                Assert.Equal(0, timing.Callbacks);
            }
            finally
            {
                delayed.TrySetResult(timing.Reserved());
                await pending.WaitAsync(Watchdog);
                registration.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_retired_after_confirmed_start_requires_confirmed_cleanup(bool confirmCleanup)
    {
        var timing = new SessionTimingHarness();
        var closed = false;
        timing.OnStart = _ =>
        {
            // The fake coordinator has committed Start. The session closes
            // before the successful response reaches the dispatch boundary.
            closed = timing.Local.CloseSession(timing.Session);
            return Task.FromResult(true);
        };
        timing.OnFinish = _ => Task.FromResult(confirmCleanup);

        var result = await timing.Run(Call).WaitAsync(Watchdog);
        Assert.True(closed);
        AssertWithheld(confirmCleanup ? Denied : Indeterminate, result);
        AssertTimingCleanup(timing);
        Assert.Equal(0, timing.Callbacks);
    }

    [Fact]
    public async Task A_rejected_pending_subscribe_releases_the_claim_and_can_be_retried()
    {
        var timing = new SessionTimingHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<CapacityReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        timing.OnReserve = _ =>
        {
            entered.TrySetResult();
            return delayed.Task;
        };
        var pending = timing.Run(Subscribe);
        try
        {
            await AssertEnteredAsync(entered, pending);
            // A subscription has been reserved but has not been confirmed yet.
            AssertWithheld(Denied, await timing.Run(Subscribe).WaitAsync(Watchdog));
            Assert.Single(timing.Reserves);
            Assert.Equal(0, timing.Callbacks);
            delayed.TrySetResult(new(Denied));
            AssertWithheld(Denied, await pending.WaitAsync(Watchdog));
            Assert.Empty(timing.Starts);
            Assert.Empty(timing.Finishes);
            Assert.Equal(0, timing.Callbacks);
        }
        finally
        {
            delayed.TrySetResult(new(Denied));
            await pending.WaitAsync(Watchdog);
        }

        timing.OnReserve = _ => Task.FromResult(timing.Reserved());
        AssertSessionPayload(await timing.Run(Subscribe).WaitAsync(Watchdog), 7);
        AssertWithheld(Denied, await timing.Run(Subscribe).WaitAsync(Watchdog));
        Assert.Equal(2, timing.Reserves.Count);
        Assert.Single(timing.Starts);
        Assert.Single(timing.Finishes);
        Assert.Equal(1, timing.Callbacks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Admission_deadline_inside_local_dispatch_withholds_call_and_releases_subscription_claim(
        bool subscribe, bool delayTimer)
    {
        var timing = new SessionTimingHarness();
        timing.CoordinatorClock.DelayTimerCallbacks = delayTimer;
        var advancedInsideGate = false;
        var admissionCancelledAtCutoff = false;
        timing.OnStart = token =>
        {
            // Arm only the gate's clock, after the coordinator has committed
            // Start. The coordinator's earlier deadline reads still see time 0.
            timing.LocalClock.BeforeNextTimestamp = () =>
            {
                timing.Clock.AdvanceTo(10);
                advancedInsideGate = true;
                admissionCancelledAtCutoff = token.IsCancellationRequested;
            };
            return Task.FromResult(true);
        };

        var result = await (subscribe ? timing.Run(Subscribe) : timing.RunLegacy()).WaitAsync(Watchdog);
        Assert.True(advancedInsideGate);
        Assert.Equal(TimeSpan.FromSeconds(10).Ticks, timing.Clock.GetTimestamp());
        // In the delayed-timer case only the elapsed deadline can block the handoff.
        Assert.Equal(!delayTimer, admissionCancelledAtCutoff);
        AssertWithheld(Denied, result);
        Assert.Equal(0, timing.Callbacks);
        AssertTimingCleanup(timing);

        if (subscribe)
        {
            timing.OnStart = _ => Task.FromResult(true);
            timing.CoordinatorClock.DelayTimerCallbacks = false;
            AssertSessionPayload(await timing.Run(Subscribe).WaitAsync(Watchdog), 7);
            Assert.Equal(1, timing.Callbacks);
            Assert.Equal(2, timing.Reserves.Count);
            Assert.Equal(2, timing.Starts.Count);
            Assert.Equal(2, timing.Finishes.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worker_dispatched_before_the_admission_deadline_can_finish_after_it(bool subscribe)
    {
        var timing = new SessionTimingHarness();
        var enteredAt = -1L;
        var workerCancelledAtCutoff = true;
        timing.OnDispatch = token =>
        {
            enteredAt = timing.Clock.GetTimestamp();
            timing.Clock.AdvanceTo(10);
            workerCancelledAtCutoff = token.IsCancellationRequested;
            return Task.CompletedTask;
        };

        var result = await (subscribe ? timing.Run(Subscribe) : timing.RunLegacy()).WaitAsync(Watchdog);
        Assert.Equal(0L, enteredAt);
        Assert.Equal(TimeSpan.FromSeconds(10).Ticks, timing.Clock.GetTimestamp());
        Assert.False(workerCancelledAtCutoff);
        AssertSessionPayload(result, 7);
        Assert.Equal(1, timing.Callbacks);
        AssertTimingCleanup(timing);
    }

    private static void AssertTimingCleanup(SessionTimingHarness timing)
    {
        Assert.Single(timing.Reserves);
        var start = Assert.Single(timing.Starts);
        var finish = Assert.Single(timing.Finishes);
        Assert.Equal(timing.Worker, start.Worker);
        Assert.Equal(timing.Worker, finish.Worker);
        Assert.Equal(timing.Permit, start.Permit);
        Assert.Equal(timing.Permit, finish.Permit);
        Assert.True(finish.Token.CanBeCanceled);
        Assert.False(finish.CancelledAtEntry);
        Assert.NotEqual(start.Token, finish.Token);
    }

    // Give the gate its own timestamp hook and keep all timestamps and alarms
    // on the same manual clock. Optionally model a timer callback that has not
    // yet been scheduled even though the clock has reached its due time.
    private sealed class ForwardingTimingClock(AdmissionClock clock) : TimeProvider
    {
        public Action? BeforeNextTimestamp { get; set; }
        public bool DelayTimerCallbacks { get; set; }
        public DateTimeOffset? FixedUtc { get; set; }
        public override long TimestampFrequency => clock.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => FixedUtc ?? clock.GetUtcNow();
        public override long GetTimestamp()
        {
            var hook = BeforeNextTimestamp;
            BeforeNextTimestamp = null;
            hook?.Invoke();
            return clock.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            clock.CreateTimer(value =>
            {
                if (!DelayTimerCallbacks) callback(value);
            }, state, dueTime, period);
    }

    private sealed record TimingReserve(CapacityRequest Request, CancellationToken Token);
    private sealed record TimingPermit(Guid Worker, Guid Permit, CancellationToken Token, bool CancelledAtEntry);

    private sealed class SessionTimingHarness
    {
        public AdmissionClock Clock { get; } = new();
        public ForwardingTimingClock LocalClock { get; }
        public ForwardingTimingClock CoordinatorClock { get; }
        public WorkloadPolicy Policy { get; } = CreatePolicy();
        public LocalWorkloadAdmission Local { get; }
        public WorkloadSession Session { get; }
        public WorkloadRoute Route { get; }
        public Guid Worker { get; } = Guid.NewGuid();
        public Guid Permit { get; } = Guid.NewGuid();
        public ConcurrentQueue<TimingReserve> Reserves { get; } = new();
        public ConcurrentQueue<TimingPermit> Starts { get; } = new();
        public ConcurrentQueue<TimingPermit> Finishes { get; } = new();
        private readonly CoordinatedWorkloadAdmission _admission;
        public CoordinatedWorkloadAdmission Admission => _admission;
        public IGrainFactory Factory { get; }
        private int _callbacks;
        public int Callbacks => Volatile.Read(ref _callbacks);
        public Func<CancellationToken, Task<CapacityReply>> OnReserve { get; set; }
        public Func<CancellationToken, Task<bool>> OnStart { get; set; } = _ => Task.FromResult(true);
        public Func<CancellationToken, Task<bool>> OnFinish { get; set; } = _ => Task.FromResult(true);
        public Func<CancellationToken, Task> OnDispatch { get; set; } = _ => Task.CompletedTask;

        public SessionTimingHarness(TimeSpan? sessionLifetime = null, TimeSpan? leaseLifetime = null)
        {
            LocalClock = new(Clock);
            CoordinatorClock = new(Clock);
            var limits = SessionLimits with { Lifetime = sessionLifetime ?? SessionLimits.Lifetime };
            Local = new(Policy.Organization, LocalBudget, LocalBudget, TimeSpan.FromMinutes(5),
                leaseLifetime ?? TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), LocalClock, limits);
            Assert.True(Local.Install(Policy));
            Route = Policy.Grants[0].Route;
            Assert.Equal(Admitted, Local.OpenSession(Route, out var session));
            Assert.NotNull(session);
            Session = session!;
            OnReserve = _ => Task.FromResult(Reserved());

            var grain = TimingProxy<IWorkloadCapacityGrain>((method, args) => method.Name switch
            {
                nameof(IWorkloadCapacityGrain.ReserveAsync) => Reserve((CapacityRequest)args![0]!, (CancellationToken)args[1]!),
                nameof(IWorkloadCapacityGrain.StartAsync) => Start((Guid)args![0]!, (Guid)args[1]!, (CancellationToken)args[2]!),
                nameof(IWorkloadCapacityGrain.FinishAsync) => Finish((Guid)args![0]!, (Guid)args[1]!, (CancellationToken)args[2]!),
                _ => throw new NotSupportedException(method.Name)
            });
            Factory = TimingProxy<IGrainFactory>((method, args) =>
                method.Name == nameof(IGrainFactory.GetGrain) && method.IsGenericMethod
                    && method.GetGenericArguments()[0] == typeof(IWorkloadCapacityGrain)
                    && args?[0] is Guid organization && organization == Policy.Organization.Value
                    && args[1] is "customer-facing"
                    ? grain : throw new NotSupportedException(method.Name));
            _admission = new(Local, Factory, Worker, new(1, 1), CoordinatorClock);
        }

        public CapacityReply Reserved() => new(Admitted, Permit, Clock.GetUtcNow().AddMinutes(2).ToUnixTimeMilliseconds());

        public void Retire(bool withdraw)
        {
            if (withdraw)
                Assert.True(Local.Install(Policy with { Revision = 2, Grants = Policy.Grants.RemoveAt(0) }));
            else
                Assert.True(Local.CloseSession(Session));
        }

        public Task<WorkloadResult> Run(WorkloadSessionOperation operation) =>
            _admission.RunSessionAsync(Session, Route, operation, 1, 8, async (target, token) =>
            {
                Interlocked.Increment(ref _callbacks);
                await OnDispatch(token);
                return new(target, new byte[] { 7 });
            });

        public Task<WorkloadResult> RunLegacy() =>
            _admission.RunAsync(Route, 1, 8, async (partition, token) =>
            {
                Interlocked.Increment(ref _callbacks);
                await OnDispatch(token);
                return new(partition, new byte[] { 7 });
            });

        private Task<CapacityReply> Reserve(CapacityRequest request, CancellationToken token)
        {
            Reserves.Enqueue(new(request, token));
            return OnReserve(token);
        }

        private Task<bool> Start(Guid worker, Guid permit, CancellationToken token)
        {
            Starts.Enqueue(new(worker, permit, token, token.IsCancellationRequested));
            return OnStart(token);
        }

        private Task<bool> Finish(Guid worker, Guid permit, CancellationToken token)
        {
            Finishes.Enqueue(new(worker, permit, token, token.IsCancellationRequested));
            return OnFinish(token);
        }
    }

    private static T TimingProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, SessionTimingProxy>();
        ((SessionTimingProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class SessionTimingProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }
}
