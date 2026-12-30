using System.Collections.Concurrent;
using System.Threading.Channels;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpIdleDoesNotReturnCapacityUntilCancelledReaderUnwinds() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var finishRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stream = new IdleNotificationStream(finishRead.Task);
            var response = new TrackedNotificationResponse { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new("text/event-stream");
            using var transport = new NotificationsHttpTransport(getResponse: (_, _) =>
                Task.FromResult<HttpResponseMessage>(response));
            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                var available = probe.AvailableNotificationSlots;
                response.ObserveSlots = () => probe.AvailableNotificationSlots;
                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                await stream.WaitForReadAsync(ct);
                // FIFO barrier. Capture the actual reader before the session disappears.
                probe.ReadRunbook(employee, 11);
                var reply = await probe.ReadFrame(employee);
                Assert.Equal(11, reply["id"]!.GetValue<int>());
                Assert.Null(reply["error"]);
                AssertRunbookResult(reply["result"]);
                var reader = probe.NotificationCompletion(employee);
                Assert.NotNull(reader);
                try
                {
                    await opening.Withdraw();
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    await stream.Cancelled.Task.WaitAsync(ct);
                    await probe.ExpectClosedAsync(opening, employee);
                    Assert.False(stream.Released.Task.IsCompleted);
                    Assert.Null(response.SlotsAtDisposal);
                    Assert.False(reader.IsCompleted);
                    Assert.Equal(available - 1, probe.AvailableNotificationSlots);
                }
                finally { finishRead.TrySetResult(); }
                await reader.WaitAsync(ct);
                Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                Assert.Equal(available - 1, response.SlotsAtDisposal);
                Assert.Equal(available, probe.AvailableNotificationSlots);
                Assert.Equal(new[] { "initialize:10", "notifications/initialized", "GET", "tools/call" },
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    private sealed class TrackedNotificationResponse : HttpResponseMessage
    {
        public Func<int>? ObserveSlots { get; set; }
        public int? SlotsAtDisposal { get; private set; }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) SlotsAtDisposal ??= ObserveSlots?.Invoke();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpIdleWithdrawalCancelsPendingOutputBeforeHandoff(bool notification) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var stream = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream);
            var authority = new HeldOutputAuthority(opening.Authority);
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                await stream.WaitForReadAsync(ct);
                await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);

                // Only block the output check, after the request reached the
                // synthetic service. A silent lease renewal must still run.
                var execution = probe.Proxy.ObserveExecution(employee.Id, employee.AgentConnectionId);
                Assert.NotNull(execution);
                authority.Hold = () => notification || transport.Sent.Contains("tools/call");
                if (notification) Assert.True(stream.SendChange());
                else probe.ReadRunbook(employee, 11);
                try
                {
                    var waiting = await authority.Held.Task.WaitAsync(ct);
                    Assert.False(waiting.IsCancellationRequested);
                    await opening.Withdraw();
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    await probe.ExpectClosedAsync(opening, employee);
                    Assert.True(waiting.IsCancellationRequested);
                    await stream.Released.Task.WaitAsync(ct);
                    Assert.False(execution.Stopped.IsCompleted);
                }
                finally { authority.Resume.TrySetResult(); }
                await authority.Returned.Task.WaitAsync(ct);
                await execution.Stopped.WaitAsync(ct);
                clock.Advance(MemberDispatchProtocol.Lifetime);
                Assert.Equal(notification ? new[] { "initialize:10", "notifications/initialized", "GET" }
                    : ["initialize:10", "notifications/initialized", "GET", "tools/call"], transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    private sealed class HeldOutputAuthority(IMemberSessionAuthority inner) : IMemberSessionAuthority
    {
        public Func<bool>? Hold;
        public TaskCompletionSource<CancellationToken> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
            inner.CheckPublisherAsync(db, session, ct);

        public async Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct)
        {
            var permission = await inner.CheckAsync(db, session, opening, ct);
            if (Hold?.Invoke() == true && permission?.Invoke() == true && Held.TrySetResult(ct))
            {
                await Resume.Task; // Simulate a late, non-cooperative positive result.
                Returned.TrySetResult();
            }
            return permission;
        }
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("exception")]
    [InlineData("hung")]
    public Task ServiceHttpIdleGetStopsOnlyTheEmployeeOnFailedRenewal(string failure) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var authority = new IdleNotificationAuthority(opening.Authority, employee.Id, failure);
            var streams = new Dictionary<string, IdleNotificationStream>
            {
                ["upstream-10"] = new(), ["upstream-20"] = new(), ["upstream-30"] = new()
            };
            using var transport = new NotificationsHttpTransport(key => streams[key]);
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                async Task CheckRunbookAsync(RelaySession session, int id)
                {
                    probe.ReadRunbook(session, id);
                    var result = await probe.ReadFrame(session);
                    Assert.Equal(id, result["id"]!.GetValue<int>());
                    Assert.Null(result["error"]);
                    AssertRunbookResult(result["result"]);
                }
                async Task CheckChangedAsync(RelaySession session, IdleNotificationStream stream)
                {
                    Assert.True(stream.SendChange());
                    Assert.Equal("notifications/tools/list_changed", (await probe.ReadFrame(session))["method"]!.GetValue<string>());
                    await stream.WaitForReadAsync(ct);
                }
                async Task<IdleNotificationStream> SubscribeAsync(RelaySession session, int id)
                {
                    probe.Initialize(session, id);
                    var init = await probe.ReadFrame(session);
                    Assert.Equal(id, init["id"]!.GetValue<int>());
                    Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
                    probe.Initialized(session);
                    var stream = streams[$"upstream-{id}"];
                    await stream.WaitForReadAsync(ct);
                    await CheckChangedAsync(session, stream);
                    await CheckRunbookAsync(session, id + 1);
                    return stream;
                }

                var ownerStream = await SubscribeAsync(owner, 20);
                var employeeStream = await SubscribeAsync(employee, 10);
                Assert.Equal(1, authority.Checks);
                await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);
                if (failure == "withdraw")
                {
                    // Survive a healthy renewal first. Neither reader produces any further data.
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    // The old lease deadline and the next renewal have the same timestamp.
                    // Accept only a timer registered after the successful policy read.
                    await authority.Renewed.Task.WaitAsync(ct);
                    await clock.WaitForTimerAsync(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter, ct);
                    var checkpoint = clock.TimerCount;
                    authority.Resume.TrySetResult();
                    await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct, checkpoint);
                    Assert.Equal(2, authority.Checks);
                    await opening.Withdraw();
                    var (active, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
                    Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(active).Status);
                    Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                }
                Assert.False(employeeStream.Cancelled.Task.IsCompleted);
                Assert.False(employeeStream.Released.Task.IsCompleted);
                probe.AssertEmpty();
                string[] before = ["initialize:20", "notifications/initialized", "GET", "tools/call",
                    "initialize:10", "notifications/initialized", "GET", "tools/call"];
                Assert.Equal(before, transport.Sent.ToArray());
                try
                {
                    // No further dispatch, manual close, SSE event or EOF can drive this decision.
                    clock.Advance(MemberDispatchProtocol.RenewAfter);
                    if (failure != "withdraw")
                    {
                        await authority.FaultedRenewal.Task.WaitAsync(ct);
                        Assert.Equal(2, authority.Checks);
                    }
                    if (failure == "hung")
                    {
                        var remaining = MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter;
                        await clock.WaitForTimerAsync(remaining, ct);
                        clock.Advance(remaining);
                    }

                    await employeeStream.Cancelled.Task.WaitAsync(ct);
                    await employeeStream.Released.Task.WaitAsync(ct);
                    await probe.ExpectClosedAsync(opening, employee);
                    Assert.False(employeeStream.SendChange());
                    Assert.Equal(before, transport.Sent.ToArray());
                }
                finally
                {
                    // Even a late affirmative result must not revive a closed reader.
                    authority.Resume.TrySetResult();
                }

                var checksAtClose = authority.Checks;
                if (failure != "withdraw") Assert.Equal(2, checksAtClose);
                clock.Advance(MemberDispatchProtocol.Lifetime);
                Assert.False(ownerStream.Cancelled.Task.IsCompleted);
                Assert.False(ownerStream.Released.Task.IsCompleted);
                await CheckChangedAsync(owner, ownerStream);
                await CheckRunbookAsync(owner, 22);
                var (stillActive, _) = await ReadAdmissionReceiverAsync(opening, owner.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(stillActive).Status);
                Assert.Equal(before.Append("tools/call"), transport.Sent.ToArray());
                if (failure == "withdraw")
                {
                    var fresh = await OpenHttpDispatchSessionAsync(await opening.Reapprove());
                    Assert.NotEqual(employee.Id, fresh.Id);
                    Assert.NotEqual(employee.GrantId, fresh.GrantId);
                    await SubscribeAsync(fresh, 30);
                    Assert.Equal(before.Concat(["tools/call", "initialize:30", "notifications/initialized", "GET", "tools/call"]),
                        transport.Sent.ToArray());
                    var (old, sealedReceipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
                    Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(old).Status);
                    Assert.True(Assert.IsType<MemberSessionReceipt>(sealedReceipt).Sealed);
                }
                Assert.Equal(checksAtClose, authority.Checks);
                probe.AssertEmpty();
            });
        });

    private sealed class IdleNotificationAuthority(IMemberSessionAuthority inner, SessionId employee, string failure)
        : IMemberSessionAuthority
    {
        private int _checks;
        public int Checks => Volatile.Read(ref _checks);
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FaultedRenewal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct) =>
            inner.CheckAsync(db, session, opening, ct);

        public async Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct)
        {
            if (session.Id != employee || Interlocked.Increment(ref _checks) == 1)
                return await inner.CheckPublisherAsync(db, session, ct);
            if (failure == "withdraw")
            {
                var permission = await inner.CheckPublisherAsync(db, session, ct);
                if (permission is not null && Renewed.TrySetResult()) await Resume.Task.WaitAsync(ct);
                return permission;
            }

            FaultedRenewal.TrySetResult();
            if (failure == "hung")
            {
                await Resume.Task; // deliberately ignore cancellation
                return static () => true;
            }
            throw new NpgsqlException("Synthetic renewal read failure.");
        }
    }

    private sealed class IdleNotificationStream(Task? drain = null) : Stream
    {
        private readonly Channel<bool> _reads = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _events = Channel.CreateUnbounded<bool>();
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<bool> WaitForReadAsync(CancellationToken ct) => _reads.Reader.ReadAsync(ct);
        public bool SendChange() => _events.Writer.TryWrite(true);
        public CancellationToken ReadToken { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadToken = cancellationToken;
            _reads.Writer.TryWrite(true);
            try { await _events.Reader.ReadAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                if (drain is not null) await drain;
                throw;
            }
            ReadOnlySpan<byte> change = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n"u8;
            change.CopyTo(buffer.Span);
            return change.Length;
        }

        protected override void Dispose(bool disposing)
        {
            _events.Writer.TryComplete();
            Released.TrySetResult();
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class IdleNotificationClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks;
        private readonly ConcurrentQueue<Alarm> _alarms = new();
        private readonly Channel<bool> _scheduled = Channel.CreateUnbounded<bool>();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());

        public int TimerCount => _alarms.Count;
        public bool HasTimerAt(TimeSpan delay) => _alarms.Any(a => a.Active && a.Due == GetTimestamp() + delay.Ticks);
        public async Task WaitForTimerAsync(TimeSpan delay, CancellationToken ct, int checkpoint = 0)
        {
            var due = GetTimestamp() + delay.Ticks;
            while (!_alarms.Skip(checkpoint).Any(a => a.Active && a.Due == due))
                await _scheduled.Reader.ReadAsync(ct);
        }

        public void Advance(TimeSpan elapsed, bool fireTimers = true)
        {
            var now = Interlocked.Add(ref _ticks, elapsed.Ticks);
            if (!fireTimers) return;
            foreach (var alarm in _alarms)
                if (alarm.Due <= now) alarm.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks;
            var alarm = new Alarm(callback, state, due);
            _alarms.Enqueue(alarm);
            _scheduled.Writer.TryWrite(true);
            return alarm;
        }

        private sealed class Alarm(TimerCallback callback, object? state, long due) : ITimer
        {
            private int _active = 1;
            public long Due => due;
            public bool Active => Volatile.Read(ref _active) == 1;
            public void Fire()
            {
                if (Interlocked.Exchange(ref _active, 0) == 1) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _active, 0);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
