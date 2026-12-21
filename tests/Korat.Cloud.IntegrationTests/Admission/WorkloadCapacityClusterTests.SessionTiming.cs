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

    private sealed record TimingReserve(CapacityRequest Request, CancellationToken Token);
    private sealed record TimingPermit(Guid Worker, Guid Permit, CancellationToken Token, bool CancelledAtEntry);

    private sealed class SessionTimingHarness
    {
        public AdmissionClock Clock { get; } = new();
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
        private int _callbacks;
        public int Callbacks => Volatile.Read(ref _callbacks);
        public Func<CancellationToken, Task<CapacityReply>> OnReserve { get; set; }
        public Func<CancellationToken, Task<bool>> OnStart { get; set; } = _ => Task.FromResult(true);
        public Func<CancellationToken, Task<bool>> OnFinish { get; set; } = _ => Task.FromResult(true);

        public SessionTimingHarness(TimeSpan? sessionLifetime = null, TimeSpan? leaseLifetime = null)
        {
            var limits = SessionLimits with { Lifetime = sessionLifetime ?? SessionLimits.Lifetime };
            Local = new(Policy.Organization, LocalBudget, LocalBudget, TimeSpan.FromMinutes(5),
                leaseLifetime ?? TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), Clock, limits);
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
            var factory = TimingProxy<IGrainFactory>((method, args) =>
                method.Name == nameof(IGrainFactory.GetGrain) && method.IsGenericMethod
                    && method.GetGenericArguments()[0] == typeof(IWorkloadCapacityGrain)
                    && args?[0] is Guid organization && organization == Policy.Organization.Value
                    && args[1] is "customer-facing"
                    ? grain : throw new NotSupportedException(method.Name));
            _admission = new(Local, factory, Worker, new(1, 1), Clock);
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
            _admission.RunSessionAsync(Session, Route, operation, 1, 8, (target, _) =>
            {
                Interlocked.Increment(ref _callbacks);
                return ReplyTo(target, 7);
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
