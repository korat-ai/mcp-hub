using System.Net;
using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

// The server ends a session while a change that it sent before is still on its way to the app.
public sealed partial class OrganizationPublicationWebTests
{
    // Another session of the same app is being written to, so the change waits for its turn.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpEndedRequestTakesBackAChangeThatWaitsForItsTurn(bool owner)
    {
        var peer = SessionId.New();
        return WithEndedSharedConnectionAsync(owner, message => message.Frame?.SessionId == peer.Value, async e =>
        {
            var ct = e.Probe.Token;
            var write = e.Probe.WorkerRoutes.PushHttpCloudResponseAsync(peer, e.Session.AgentConnectionId,
                """{"jsonrpc":"2.0","id":42,"result":{}}"""u8.ToArray(), ct);
            var peerWriter = await e.Writing.WaitAsync(ct);
            Assert.True(e.Stream.SendChange());
            var turn = PushTurn(e.Probe, e.Session);
            while (turn.CurrentCount > 0) await Task.Delay(1, ct);

            e.Probe.ListTools(e.Session, 11);
            await e.Ended.WaitAsync(ct);
            Assert.False(peerWriter.IsCancellationRequested);
            e.Probe.AssertEmpty();
            e.Release();

            Assert.True(await write.WaitAsync(ct));
            Assert.Equal(42, (await e.Probe.ReadFrame(peer, e.Session.AgentConnectionId))["id"]!.GetValue<int>());
        });
    }

    // A long wait for a sibling's local writer must still expire for an employee's
    // notifications. Neither the app's POST reply nor its last reply may be lost.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpNotificationWaitIsBoundedWhileRepliesKeepTheirTurn(bool post)
    {
        var peer = SessionId.New();
        return WithEndedSharedConnectionAsync(false, message => message.Frame?.SessionId == peer.Value, async e =>
        {
            var ct = e.Probe.Token;
            async Task ReadResultAsync(int id)
            {
                var result = await e.Probe.ReadFrame(e.Session);
                Assert.Null(result["method"]);
                Assert.Equal(id, result["id"]!.GetValue<int>());
                AssertRunbookResult(result["result"]);
            }

            // Control on the same transport. The notification really is delivered when idle.
            if (post) e.Probe.ReadRunbook(e.Session, 61);
            else Assert.True(e.Stream.SendChange());
            Assert.Equal("notifications/tools/list_changed",
                (await e.Probe.ReadFrame(e.Session))["method"]?.GetValue<string>());
            if (post) await ReadResultAsync(61);
            else Assert.True(await e.Stream.WaitForReadAsync(ct));

            var sibling = e.Probe.WorkerRoutes.PushHttpCloudResponseAsync(peer, e.Session.AgentConnectionId,
                """{"jsonrpc":"2.0","id":42,"result":{}}"""u8.ToArray(), ct);
            var writing = await e.Writing.WaitAsync(ct);
            if (post) e.Probe.ReadRunbook(e.Session, 62);
            else Assert.True(e.Stream.SendChange());

            // Observe the change take and release its own turn *before* freeing the
            // shared writer. An unlimited wait here would block the whole session.
            var turn = PushTurn(e.Probe, e.Session);
            while (turn.CurrentCount > 0) await Task.Delay(1, ct);
            await turn.WaitAsync(ct);
            turn.Release();
            Assert.False(writing.IsCancellationRequested);
            Assert.False(sibling.IsCompleted);
            e.Probe.AssertEmpty();
            e.Release();

            Assert.True(await sibling.WaitAsync(ct));
            Assert.Equal(42, (await e.Probe.ReadFrame(peer, e.Session.AgentConnectionId))["id"]!.GetValue<int>());
            if (post) await ReadResultAsync(62);
            else Assert.True(await e.Stream.WaitForReadAsync(ct));
            e.Probe.ListTools(e.Session, 11);
        }, changeOnCall: post);
    }

    // A cancelled write can end the app's connection with all its sessions, so it has to finish.
    // The last reply waits behind it. Without a reply, the close does.
    [Theory]
    [InlineData(true, "tools/list")]
    [InlineData(false, "tools/list")]
    [InlineData(true, "notifications/roots/list_changed")]
    [InlineData(false, "notifications/roots/list_changed")]
    public Task ServiceHttpEndedRequestLetsAStartedChangeFinish(bool owner, string endedOn) =>
        WithEndedSharedConnectionAsync(owner, message => MethodOf(message) is not null, async e =>
        {
            Assert.True(e.Stream.SendChange());
            var write = await e.Writing.WaitAsync(e.Probe.Token);
            if (endedOn == "tools/list") e.Probe.ListTools(e.Session, 11);
            else e.Probe.Notify(e.Session, endedOn);
            await e.Ended.WaitAsync(e.Probe.Token);
            await AssertNotCancelledAsync(write);
            e.Probe.AssertEmpty();
            e.Release();
            Assert.Equal("notifications/tools/list_changed",
                (await e.Probe.ReadFrame(e.Session))["method"]?.GetValue<string>());
        }, endedOn);

    // The hub's own ping can bring a change, too. The app did not ask for that ping, so the change
    // is dropped like one of the stream.
    [Fact]
    public Task ServiceHttpEndedRequestTakesBackAChangeInsideAPing() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list", changeInPing: true,
                getResponse: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                await InitializeHttpStopSessionAsync(probe, session, 10);
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                // The output check comes after the one of the ping itself.
                authority.Hold = () => transport.Sent.Contains("ping");
                try
                {
                    await PassUntilThePingAsync(opening, clock, probe);
                    await authority.Held.Task.WaitAsync(probe.Token);
                    probe.ListTools(session, 11);
                    await ExpectEndAsync(opening, probe, session);
                    Assert.False(authority.Returned.Task.IsCompleted);
                }
                finally { authority.Resume.TrySetResult(); }
                await authority.Returned.Task.WaitAsync(probe.Token);
                await execution.Stopped.WaitAsync(probe.Token);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "GET", "GET", "ping", "tools/list"],
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    // The answer to the hub's ping is that the session is gone, while a reply is being written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpEndedPingLetsAStartedReplyFinish(bool local) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var writing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = NewStopSignal();
            using var transport = new NotificationsHttpTransport(endedOn: "ping",
                getResponse: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                await InitializeHttpStopSessionAsync(probe, session, 10);
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), probe.Token);
                var ended = NewStopSignal();
                await using var registration = NotificationLifetime(probe, session).Register(() => ended.TrySetResult());
                probe.ListTools(session, 11);
                try
                {
                    var write = await writing.Task.WaitAsync(probe.Token);
                    probe.ReadRunbook(session, 12);
                    await PassUntilThePingAsync(opening, clock, probe);
                    // Stop admission before the writer is released, even when the FIFO is nonempty.
                    await ended.Task.WaitAsync(probe.Token);
                    Assert.Equal("ping", transport.Sent.Last());
                    Assert.False(write.IsCancellationRequested);
                    Assert.False(execution.Stopped.IsCompleted);
                    probe.AssertEmpty();
                }
                finally { release.TrySetResult(); }
                var reply = await probe.ReadFrame(session);
                Assert.Equal(11, reply["id"]?.GetValue<int>());
                Assert.Null(reply["error"]);
                AssertRunbookToolList(reply["result"], qualified: false);
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                await execution.Stopped.WaitAsync(probe.Token);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list", "GET", "GET", "ping"],
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: async (_, message, ct) =>
            {
                if (message.Frame is null || !transport.Sent.Contains("tools/list")) return;
                writing.TrySetResult(ct);
                await release.Task;
            }, localConnection: local ? session.AgentConnectionId : null);
        });

    // The ping hears of the end a moment later and still gets its own answer. Whatever that is, the
    // work has stopped, and the record of this execution has to say so.
    [Theory]
    [InlineData("answer")]
    [InlineData("error")]
    [InlineData("broken")]
    [InlineData("ended")]
    public Task ServiceHttpEndedRequestConfirmsItsStopAfterALatePing(string outcome) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var pinged = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = NewStopSignal();
            var pingReturned = NewStopSignal();
            var writing = NewStopSignal();
            var release = NewStopSignal();
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list",
                getResponse: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
                pingResponse: async ct =>
                {
                    pinged.TrySetResult(ct);
                    await answer.Task.WaitAsync(ct);
                    pingReturned.TrySetResult();
                    return outcome switch
                    {
                        "error" => new(HttpStatusCode.InternalServerError),
                        "broken" => new(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) },
                        "ended" => new(HttpStatusCode.NotFound),
                        _ => null
                    };
                });
            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);
                await PassUntilThePingAsync(opening, clock, probe);
                var ping = await pinged.Task.WaitAsync(ct);
                var worker = HttpWorker(probe, session);
                Assert.Null(NotificationDeadline(worker));
                var loop = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var ended = NotificationLifetime(probe, session);
                using var spread = new ManualResetEventSlim();
                // The last registration runs first, so this one holds up that of the ping.
                await using var held = ended.Register(() => spread.Wait(ct));
                try
                {
                    probe.ListTools(session, 11);
                    await writing.Task.WaitAsync(ct);
                    Assert.True(ended.IsCancellationRequested);
                    Assert.False(execution.Stopped.IsCompleted);
                    await using (var pendingDb = await opening.Databases.CreateDbContextAsync())
                    {
                        var pendingRow = await pendingDb.Set<MemberHttpExecution>()
                            .SingleAsync(e => e.SessionId == session.Id.Value, ct);
                        Assert.Equal(execution.ExecutionId, pendingRow.ExecutionId);
                        Assert.Null(pendingRow.ConfirmedAt);
                    }
                    answer.TrySetResult();
                    await pingReturned.Task.WaitAsync(ct);
                    await loop.WaitAsync(ct);
                    Assert.Null(NotificationDeadline(worker));
                    Assert.False(ping.IsCancellationRequested);
                    Assert.False(execution.Stopped.IsCompleted);
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                }
                finally
                {
                    spread.Set();
                    answer.TrySetResult();
                    release.TrySetResult();
                }
                await ExpectEndAsync(opening, probe, session);
                await execution.Stopped.WaitAsync(ct);
                await using var db = await opening.Databases.CreateDbContextAsync();
                var row = await db.Set<MemberHttpExecution>().SingleAsync(e => e.SessionId == session.Id.Value, ct);
                Assert.Equal(execution.ExecutionId, row.ExecutionId);
                Assert.NotNull(row.ConfirmedAt);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "GET", "GET", "ping", "tools/list"],
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: async (_, message, ct) =>
            {
                if (message.Frame is null || !transport.Sent.Contains("tools/list")) return;
                writing.TrySetResult();
                await release.Task.WaitAsync(ct);
            });
        });

    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            throw new IOException("The connection was reset.");
    }

    [Fact]
    public Task ServiceHttpEndedRequestDoesNotWaitForThePermissionOfAChange() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            var cancelledBeforeReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var execution = probe.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                Assert.NotNull(execution);

                authority.Hold = () => true;
                try
                {
                    Assert.True(stream.SendChange());
                    var waiting = await authority.Held.Task.WaitAsync(ct);
                    Assert.False(waiting.IsCancellationRequested);
                    Assert.Equal(["initialize:10", "notifications/initialized", "GET"], transport.Sent.ToArray());
                    probe.AssertEmpty();

                    probe.ListTools(session, 11);
                    await stopped.WaitAsync(ct);
                    Assert.True(waiting.IsCancellationRequested);
                    Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                    Assert.False(authority.Returned.Task.IsCompleted);

                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    Assert.True(await cancelledBeforeReply.Task.WaitAsync(ct));
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.False(execution.Stopped.IsCompleted);
                    probe.AssertEmpty();
                }
                finally { authority.Resume.TrySetResult(); }

                await authority.Returned.Task.WaitAsync(ct);
                await execution.Stopped.WaitAsync(ct);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: (_, message, _) =>
            {
                if (message.Frame is { } frame && JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() == 11)
                    cancelledBeforeReply.TrySetResult(authority.Held.Task.IsCompletedSuccessfully &&
                        authority.Held.Task.Result.IsCancellationRequested);
                return Task.CompletedTask;
            });
        });

    private sealed record EndedSharedConnection(NotificationProbe Probe, RelaySession Session, IdleNotificationStream Stream,
        Task<CancellationToken> Writing, Task Ended, Action Release);

    /// <summary>Holds up one write to the app, and checks the end of the session after the scenario.</summary>
    private static Task WithEndedSharedConnectionAsync(bool owner, Func<GatewayToNodeMessage, bool> held,
        Func<EndedSharedConnection, Task> run, string endedOn = "tools/list", bool changeOnCall = false) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            var original = Receiver(opening, request.Id, enabled: false);
            var session = owner ? await ReceiveAsync(original, request) : await OpenHttpDispatchSessionAsync(opening);
            using var stream = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: endedOn) { ChangeOnCall = changeOnCall };
            var writing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = NewStopSignal();
            await WithNotificationProxyAsync(opening, opening.Authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    await InitializeHttpStopSessionAsync(probe, session, 10);
                    Assert.True(await stream.WaitForReadAsync(probe.Token));
                    var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                    var ended = NewStopSignal();
                    await using var registration = NotificationLifetime(probe, session).Register(() => ended.TrySetResult());
                    try
                    {
                        await run(new(probe, session, stream, writing.Task, ended.Task, () => release.TrySetResult()));
                        await ExpectEndAsync(opening, probe, session, reply: endedOn == "tools/list", expectMemberReceipt: !owner);
                    }
                    finally { release.TrySetResult(); }
                    await stopped.WaitAsync(probe.Token);
                    Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                    Assert.Equal(32, probe.AvailableNotificationSlots);

                    // The connection still serves the other sessions of this app.
                    var next = SessionId.New();
                    Assert.True(await probe.WorkerRoutes.PushHttpCloudResponseAsync(next, session.AgentConnectionId,
                        """{"jsonrpc":"2.0","id":43,"result":{}}"""u8.ToArray(), probe.Token));
                    Assert.Equal(43, (await probe.ReadFrame(next, session.AgentConnectionId))["id"]!.GetValue<int>());
                    probe.AssertEmpty();
                }, beforePublish: async (_, message, ct) =>
                {
                    if (!held(message)) return;
                    writing.TrySetResult(ct);
                    await release.Task;
                }, localConnection: session.AgentConnectionId,
                sessionFactory: id => owner && id == request.Id ? original : Receiver(opening, id));
        });

    // The third refused GET leads to the ping.
    private static async Task PassUntilThePingAsync(ApprovedOpening opening, IdleNotificationClock clock, NotificationProbe probe)
    {
        foreach (var pause in new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) })
        {
            await clock.WaitForTimerAsync(pause, probe.Token);
            opening.Clock.Now += pause;
            clock.Advance(pause);
        }
    }

    // Nothing shows that the worker leaves a write alone, so give a wrong cancellation a moment.
    private static async Task AssertNotCancelledAsync(CancellationToken write)
    {
        var cancelled = NewStopSignal();
        await using var registration = write.Register(() => cancelled.TrySetResult());
        await Task.WhenAny(cancelled.Task, Task.Delay(300));
        Assert.False(write.IsCancellationRequested);
    }

    private static async Task ExpectEndAsync(ApprovedOpening opening, NotificationProbe probe, RelaySession session,
        bool reply = true, bool expectMemberReceipt = true)
    {
        if (reply)
        {
            var last = await probe.ReadFrame(session);
            Assert.Equal(11, last["id"]?.GetValue<int>());
            Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
        }
        await probe.ExpectClosedAsync(opening, session, "upstream_session_ended", expectMemberReceipt);
    }

    private static string? MethodOf(GatewayToNodeMessage message) => message.Frame is { } frame
        ? JsonNode.Parse(frame.Ciphertext.ToByteArray())?["method"]?.GetValue<string>() : null;

    // Taken by a message right before it asks for its turn on the app's connection.
    private static SemaphoreSlim PushTurn(NotificationProbe probe, RelaySession session)
    {
        var worker = HttpWorker(probe, session);
        return Assert.IsType<SemaphoreSlim>(worker.GetType().GetProperty("PushGate")!.GetValue(worker));
    }
}
