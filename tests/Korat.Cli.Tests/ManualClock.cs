using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Korat.Cli.Tests;

internal sealed class ManualClock(TimeSpan testDeadline) : TimeProvider
{
    private readonly Channel<ManualTimer> _timers = Channel.CreateUnbounded<ManualTimer>();
    private readonly ConcurrentQueue<ManualTimer> _scheduled = new();
    private long _ticks;
    private long _wallTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _wallTicks));

    public void Elapse(TimeSpan elapsed, bool monotonic = true, bool wall = true)
    {
        if (monotonic)
            Interlocked.Add(ref _ticks, elapsed.Ticks);
        if (wall)
            Interlocked.Add(ref _wallTicks, elapsed.Ticks);
    }

    public Task<ManualTimer> NextTimerAsync() => _timers.Reader.ReadAsync().AsTask().WaitAsync(testDeadline);

    public void FireDueTimers()
    {
        var now = GetTimestamp();
        foreach (var timer in _scheduled.ToArray())
        {
            if (timer.DueAt <= now)
                timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, period);
        var dueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks;
        var timer = new ManualTimer(callback, state, dueAt);
        _scheduled.Enqueue(timer);
        _timers.Writer.TryWrite(timer);
        return timer;
    }
}

internal sealed class ManualTimer(TimerCallback callback, object? state, long dueAt) : ITimer
{
    private int _active = 1;
    public long DueAt { get; } = dueAt;

    public void Fire()
    {
        if (Interlocked.Exchange(ref _active, 0) == 1)
            callback(state);
    }

    public bool Change(TimeSpan dueTime, TimeSpan period) =>
        throw new InvalidOperationException("Only one-shot timers are supported.");

    public void Dispose() => Interlocked.Exchange(ref _active, 0);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
