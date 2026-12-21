namespace Korat.Cloud.IntegrationTests.Admission;

// Manual time for deterministic ordering of timer ticks and local admission calls.
internal sealed class AdmissionClock : TimeProvider
{
    private long _now;
    private readonly HashSet<Alarm> _alarms = [];
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _now;

    public void AdvanceTo(int second)
    {
        _now = TimeSpan.FromSeconds(second).Ticks;
        foreach (var alarm in _alarms.ToArray()) alarm.FireIfDue(_now);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var alarm = new Alarm(this, callback, state);
        _alarms.Add(alarm);
        alarm.Change(dueTime, period);
        return alarm;
    }

    private sealed class Alarm(AdmissionClock clock, TimerCallback callback, object? state) : ITimer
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

        public void Dispose()
        {
            _due = long.MaxValue;
            clock._alarms.Remove(this);
        }

        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
