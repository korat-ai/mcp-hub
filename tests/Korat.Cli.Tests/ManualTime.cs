using System.Threading.Channels;

namespace Korat.Cli.Tests;

/// <summary>A clock that stands still until the test lets a pause of the program pass.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly Channel<Pause> _pauses = Channel.CreateUnbounded<Pause>();
    private long _now = DateTimeOffset.UtcNow.Ticks;

    public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _now), TimeSpan.Zero);

    /// <summary>The next pause that the program begins. Until then it is still busy.</summary>
    public Task<Pause> NextPauseAsync() => _pauses.Reader.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline);

    public void Pass(Pause pause)
    {
        Volatile.Write(ref _now, _now + pause.Length.Ticks);
        pause.End();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var pause = new Pause(callback, state, dueTime);
        _pauses.Writer.TryWrite(pause);
        return pause;
    }

    internal sealed class Pause(TimerCallback callback, object? state, TimeSpan length) : ITimer
    {
        public TimeSpan Length => length;
        public void End() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => default;
    }
}
