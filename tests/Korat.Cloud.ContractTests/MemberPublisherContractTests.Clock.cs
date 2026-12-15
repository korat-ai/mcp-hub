using System.Collections.Concurrent;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    public enum ClockChange { Monotonic, Utc, UtcRollback }

    private sealed class ManualClock : TimeProvider
    {
        private readonly ConcurrentQueue<OneShotTimer> _timers = new();
        private long _monotonicTicks;
        private long _utcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _monotonicTicks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _utcTicks));

        public void Advance(TimeSpan elapsed)
        {
            Advance(elapsed, ClockChange.Monotonic);
            Advance(elapsed, ClockChange.Utc);
        }

        public void Advance(TimeSpan elapsed, ClockChange change)
        {
            switch (change)
            {
                case ClockChange.Monotonic:
                    Interlocked.Add(ref _monotonicTicks, elapsed.Ticks);
                    break;
                case ClockChange.Utc:
                    Interlocked.Add(ref _utcTicks, elapsed.Ticks);
                    break;
                case ClockChange.UtcRollback:
                    Interlocked.Add(ref _utcTicks, -elapsed.Ticks);
                    break;
            }
        }

        public void FireDueTimers()
        {
            var now = GetTimestamp();
            foreach (var timer in _timers)
                if (timer.DueAt <= now) timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var dueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks;
            var timer = new OneShotTimer(callback, state, dueAt);
            _timers.Enqueue(timer);
            return timer;
        }
    }

    private sealed class OneShotTimer(TimerCallback callback, object? state, long dueAt) : ITimer
    {
        private int _active = 1;

        public long DueAt => dueAt;

        public void Fire()
        {
            if (Interlocked.Exchange(ref _active, 0) == 1) callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _active, 0);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
