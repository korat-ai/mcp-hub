using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed class WorkloadCapacityDeadlineTests
{
    [Theory]
    [InlineData(120, 120, 119)] // renewed policy
    [InlineData(10, 120, 68)]   // original local lease
    [InlineData(120, 10, 68)]   // original shared permit
    public void Renewal_preserves_the_call_without_extending_execution(int localSeconds, int sharedSeconds, int end)
    {
        var clock = new Clock();
        var (gate, policy) = Create(clock, localSeconds);
        clock.AdvanceTo(58);
        var route = policy.Grants.Single().Route;
        Assert.Equal(WorkloadDecision.Admitted, gate.Admit(route, 1, 2, out var lease));
        using var stop = new CancellationTokenSource();
        Assert.True(gate.TryBind(lease!, stop, TimeSpan.FromSeconds(sharedSeconds)));

        clock.AdvanceTo(59);
        Assert.True(gate.Install(policy with { Revision = 2 }));
        clock.AdvanceTo(60); // The old policy alarm may have been queued before Install.
        Assert.False(stop.IsCancellationRequested);
        clock.AdvanceTo(end - 1);
        Assert.False(stop.IsCancellationRequested);
        clock.AdvanceTo(end);
        Assert.True(stop.IsCancellationRequested);
        Assert.False(gate.TryComplete(lease!, lease!.Partition, 1));
    }

    [Fact]
    public void Cancellation_at_handoff_consumes_the_lease_without_returning_a_result()
    {
        var clock = new Clock();
        var (gate, policy) = Create(clock, 120);
        var route = policy.Grants.Single().Route;
        Assert.Equal(WorkloadDecision.Admitted, gate.Admit(route, 1, 2, out var lease));
        using var stop = new CancellationTokenSource();
        Assert.True(gate.TryBind(lease!, stop, TimeSpan.FromMinutes(1)));
        stop.Cancel();
        Assert.False(gate.TryComplete(lease!, lease!.Partition, 1));
        Assert.Equal(WorkloadDecision.Admitted, gate.Admit(route, 1, 2, out var next));
        Assert.False(gate.TryComplete(lease, lease.Partition, 1));
        Assert.True(gate.TryComplete(next!, next!.Partition, 1));
    }

    [Fact]
    public void Withdrawal_between_admission_and_worker_start_cannot_bind_a_stale_lease()
    {
        var clock = new Clock();
        var (gate, policy) = Create(clock, 120);
        Assert.Equal(WorkloadDecision.Admitted, gate.Admit(policy.Grants.Single().Route, 1, 2, out var lease));
        gate.Invalidate();
        Assert.True(gate.Install(policy with { Revision = 2 }));
        using var stop = new CancellationTokenSource();
        Assert.False(gate.TryBind(lease!, stop, TimeSpan.FromMinutes(1)));
    }

    private static (LocalWorkloadAdmission, WorkloadPolicy) Create(Clock clock, int localSeconds)
    {
        var org = OrganizationId.New();
        var space = SpaceId.New();
        var job = Guid.NewGuid();
        var registration = new WorkloadRegistration(org, space, job, 1, "staff", UserId.New(), WorkloadTraffic.Internal);
        var caller = new VerifiedWorkload(org, space, job, 1, "staff", ConsumerId.New(), null, null);
        var grant = new WorkloadGrant(new(caller, McpServerId.New(), 1), GrantId.New(), 1,
            Guid.NewGuid(), Guid.NewGuid());
        var policy = new WorkloadPolicy(org, 1, [registration], [grant]);
        WorkloadLimit limit = new(1, 2, 10);
        WorkloadBudget budget = new(limit, limit, limit);
        var gate = new LocalWorkloadAdmission(org, budget, budget, TimeSpan.FromMinutes(1),
            TimeSpan.FromSeconds(localSeconds), TimeSpan.FromMinutes(1), clock);
        Assert.True(gate.Install(policy));
        return (gate, policy);
    }

    private sealed class Clock : TimeProvider
    {
        private long _now;
        private Alarm? _alarm;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;

        public void AdvanceTo(int second)
        {
            _now = TimeSpan.FromSeconds(second).Ticks;
            _alarm?.FireIfDue(_now);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Null(_alarm);
            _alarm = new Alarm(this, callback, state);
            _alarm.Change(dueTime, period);
            return _alarm;
        }

        private sealed class Alarm(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            private long _due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                _due = clock.GetTimestamp() + dueTime.Ticks;
                return true;
            }

            public void FireIfDue(long now)
            {
                if (now < _due) return;
                _due = long.MaxValue;
                callback(state);
            }

            public void Dispose() => _due = long.MaxValue;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
