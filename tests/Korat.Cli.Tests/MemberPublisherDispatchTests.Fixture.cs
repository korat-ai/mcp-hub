using System.Collections.Concurrent;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    private sealed class Fixture : ISessionBridgeGateway, IAsyncDisposable
    {
        private readonly Channel<MemberDispatchCheck> _checks = Channel.CreateUnbounded<MemberDispatchCheck>();
        private readonly Channel<MemberLeaseCheck> _leaseChecks = Channel.CreateUnbounded<MemberLeaseCheck>();
        private readonly Channel<ByteString> _writes = Channel.CreateUnbounded<ByteString>();
        private readonly Channel<RelayFrame> _replies = Channel.CreateUnbounded<RelayFrame>();
        private readonly Channel<MemberOutput> _memberOutputs = Channel.CreateUnbounded<MemberOutput>();
        private readonly Channel<string> _closed = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _disconnected = new();
        private readonly LocalIdentity _identity = new() { NodeId = NewId() };
        private int _checksSent;
        private int _unconfirmedExits;
        private int _leaseChecksSent;
        private int _writeCount;
        private IReadOnlyList<LocalMcpServer> _locals;

        public Fixture(string arguments = Arguments, bool useTestChild = false)
        {
            var local = Local(arguments);
            if (useTestChild) local.LaunchCommand = PublisherProcessExitTests.ChildPath;
            _locals = [local];
            Bridge = new SessionBridge(this,
                new Dictionary<string, McpServerSpec>
                {
                    [ServerId] = McpServerSpec.FromLocal(local)
                },
                launch: useTestChild ? null : spec =>
                {
                    BeforeLaunch?.Invoke();
                    if (ReturnNullOnLaunch) return null!;
                    var process = new RecordingProcess(spec, _writes.Writer, () => Interlocked.Increment(ref _writeCount));
                    Processes.Enqueue(process);
                    AfterLaunch?.Invoke(process);
                    return process;
                },
                clock: Clock,
                readServers: () => Locals,
                exitUnconfirmed: () => Interlocked.Increment(ref _unconfirmedExits));
        }

        public ConcurrentQueue<RecordingProcess> Processes { get; } = new();
        public ConcurrentQueue<MemberPublisherStopped> StopAttempts { get; } = new();
        public SessionBridge Bridge { get; }
        public ManualClock Clock { get; } = new();
        public int UnconfirmedExits => Volatile.Read(ref _unconfirmedExits);
        public int ChecksSent => Volatile.Read(ref _checksSent);
        public int LeaseChecksSent => Volatile.Read(ref _leaseChecksSent);
        public IOException? CheckFailure { get; set; }
        public IOException? LeaseCheckFailure { get; set; }
        public Func<string, Task>? CloseCompletion { get; set; }
        public Func<Task>? StopCompletion { get; set; }
        public Func<Action, Task>? WriteMemberOutput { get; set; }
        public bool ReturnNullOnLaunch { get; set; }
        public Action? BeforeLaunch { get; set; }
        public Action<RecordingProcess>? AfterLaunch { get; set; }
        public Action<MemberDispatchCheck>? BeforeCheck { get; set; }
        public CancellationToken Disconnected => _disconnected.Token;

        public IReadOnlyList<LocalMcpServer> Locals
        {
            get => Volatile.Read(ref _locals);
            set => Volatile.Write(ref _locals, value);
        }

        public Task DispatchAsync(bool serviceMode, GatewayToNodeMessage message) =>
            serviceMode
                ? ServiceCommand.DispatchMessageAsync(null!, Bridge, null!, _identity, message, default)
                : UpCommand.DispatchMessageAsync(Bridge, _identity, message, default);

        public Task OfferAsync(MemberDispatchOffer offer, CancellationToken cancellationToken = default) =>
            Bridge.HandleMemberOffer(offer, cancellationToken);

        public void Decide(MemberDispatchDecision decision) => Bridge.HandleMemberDecision(decision);

        public void Disconnect() => _disconnected.Cancel();

        public async Task AllowAsync(MemberDispatchOffer offer, bool requestStopReceipt = false)
        {
            var pending = OfferAsync(offer);
            var check = await NextCheckAsync(offer);
            Decide(Allow(check, FirstRequest, requestStopReceipt));
            await pending.WaitAsync(TestDeadline);
            Assert.Equal(FirstRequest, await NextWriteAsync());
        }

        public async Task<MemberDispatchCheck> NextCheckAsync(MemberDispatchOffer offer)
        {
            var check = await _checks.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);
            Assert.Equal(offer, check.Offer);
            return check;
        }

        public Task DeliverOrdinaryFrameAsync(string sessionId, ByteString bytes) => DispatchAsync(false, new()
        {
            Frame = new()
            {
                SessionId = sessionId,
                McpServerId = ServerId,
                Direction = "client_to_server",
                SequenceNumber = 1,
                Ciphertext = bytes
            }
        });

        public Task<ByteString> NextWriteAsync() => _writes.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);
        public Task<RelayFrame> NextReplyAsync() => _replies.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);
        public Task<MemberOutput> NextMemberOutputAsync(CancellationToken cancellationToken = default) =>
            cancellationToken.CanBeCanceled
                ? _memberOutputs.Reader.ReadAsync(cancellationToken).AsTask()
                : _memberOutputs.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);
        public Task<MemberLeaseCheck> NextLeaseCheckAsync() =>
            _leaseChecks.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);
        public Task<string> NextClosedAsync() => _closed.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);

        public void AssertNoReplies()
        {
            Assert.False(_memberOutputs.Reader.TryPeek(out _));
            Assert.False(_replies.Reader.TryPeek(out _));
        }

        public void AssertEffects(int launches, int writes)
        {
            Assert.Equal(launches, Processes.Count);
            Assert.Equal(writes, Volatile.Read(ref _writeCount));
        }

        public Task SendMemberDispatchCheckAsync(MemberDispatchCheck check, CancellationToken cancellationToken)
        {
            BeforeCheck?.Invoke(check);
            Interlocked.Increment(ref _checksSent);
            _checks.Writer.TryWrite(check.Clone());
            return CheckFailure is null ? Task.CompletedTask : Task.FromException(CheckFailure);
        }

        public Task SendMemberLeaseCheckAsync(MemberLeaseCheck check, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _leaseChecksSent);
            _leaseChecks.Writer.TryWrite(check.Clone());
            return LeaseCheckFailure is null ? Task.CompletedTask : Task.FromException(LeaseCheckFailure);
        }

        public Task SendMemberOutputAsync(MemberOutput output, Action beforeWrite, CancellationToken cancellationToken)
        {
            void Write()
            {
                beforeWrite();
                _memberOutputs.Writer.TryWrite(output.Clone());
            }

            if (WriteMemberOutput is { } writer)
                return writer(Write);

            cancellationToken.ThrowIfCancellationRequested();
            Write();
            return Task.CompletedTask;
        }

        public Task SendMemberPublisherStoppedAsync(MemberPublisherStopped stopped, CancellationToken cancellationToken)
        {
            StopAttempts.Enqueue(stopped.Clone());
            return StopCompletion?.Invoke() ?? Task.CompletedTask;
        }

        public Task SendCloseSessionAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
        {
            _closed.Writer.TryWrite(sessionId);
            return CloseCompletion?.Invoke(sessionId) ?? Task.CompletedTask;
        }

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default)
        {
            _replies.Writer.TryWrite(new RelayFrame
            {
                SessionId = sessionId,
                Ciphertext = ByteString.CopyFrom(ciphertext.Span),
                SequenceNumber = sequenceNumber,
                Direction = direction
            });
            return Task.CompletedTask;
        }

        public Task SendE2eKeyAnswerAsync(E2eKeyAnswer answer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected key exchange in a synthetic stdio test.");

        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected encrypted frame in a synthetic stdio test.");

        public async ValueTask DisposeAsync()
        {
            try
            {
                _disconnected.Cancel();
                await Bridge.DisposeAsync();
            }
            finally
            {
                _disconnected.Dispose();
            }
        }
    }

    private sealed class RecordingProcess(McpServerSpec spec, ChannelWriter<ByteString> writes, Action onWrite)
        : IMcpServerProcess
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;
        public McpServerSpec Spec { get; } = spec;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public ChannelReader<byte[]> StdoutChunks => _output.Reader;
        public Task WriteCompletion { get; set; } = Task.CompletedTask;
        public Action<CancellationToken>? OnStdinWrite { get; set; }
        public Func<Task>? OnDispose { get; set; }
        public Task Disposed => _disposed.Task;

        public void Emit(ByteString output) => Assert.True(_output.Writer.TryWrite(output.ToByteArray()));

        public void CompleteOutput() => Assert.True(_output.Writer.TryComplete());

        public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            onWrite();
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(0, DisposeCount);
            OnStdinWrite?.Invoke(cancellationToken);
            Assert.True(writes.TryWrite(ByteString.CopyFrom(bytes.Span)));
            return WriteCompletion;
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            try
            {
                if (OnDispose is { } dispose)
                    await dispose();
            }
            finally
            {
                _output.Writer.TryComplete();
                _disposed.TrySetResult();
            }
        }
    }

    private sealed class ManualClock : TimeProvider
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

        public Task<ManualTimer> NextTimerAsync() => _timers.Reader.ReadAsync().AsTask().WaitAsync(TestDeadline);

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

    private sealed class ManualTimer(TimerCallback callback, object? state, long dueAt) : ITimer
    {
        private int _active = 1;
        public long DueAt { get; } = dueAt;

        public void Fire()
        {
            if (Interlocked.Exchange(ref _active, 0) == 1)
                callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("The publisher's decision timeout is a one-shot timer.");

        public void Dispose() => Interlocked.Exchange(ref _active, 0);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
