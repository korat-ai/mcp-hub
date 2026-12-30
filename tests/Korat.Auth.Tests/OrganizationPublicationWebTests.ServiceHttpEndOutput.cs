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
            await e.Writing.WaitAsync(ct);
            Assert.True(e.Stream.SendChange());
            var turn = PushTurn(e.Probe, e.Session);
            while (turn.CurrentCount > 0) await Task.Delay(1, ct);

            e.Probe.ListTools(e.Session, 11);
            await e.Ended.WaitAsync(ct);
            e.Probe.AssertEmpty();
            e.Release();

            Assert.True(await write.WaitAsync(ct));
            Assert.Equal(42, (await e.Probe.ReadFrame(peer, e.Session.AgentConnectionId))["id"]!.GetValue<int>());
        });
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
                // The output check comes after the one of the ping itself.
                authority.Hold = () => transport.Sent.Contains("ping");
                await PassUntilThePingAsync(opening, clock, probe);
                try
                {
                    await authority.Held.Task.WaitAsync(probe.Token);
                    probe.ListTools(session, 11);
                    await ExpectEndAsync(probe, session);
                    Assert.False(authority.Returned.Task.IsCompleted);
                }
                finally { authority.Resume.TrySetResult(); }
                await authority.Returned.Task.WaitAsync(probe.Token);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "GET", "GET", "ping", "tools/list"],
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    // The answer to the hub's ping is that the session is gone, while a reply is being written.
    [Fact]
    public Task ServiceHttpEndedPingLetsAStartedReplyFinish() =>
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
                await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), probe.Token);
                probe.ListTools(session, 11);
                try
                {
                    var write = await writing.Task.WaitAsync(probe.Token);
                    await PassUntilThePingAsync(opening, clock, probe);
                    while (!transport.Sent.Contains("ping")) await Task.Delay(1, probe.Token);
                    await AssertNotCancelledAsync(write);
                    probe.AssertEmpty();
                }
                finally { release.TrySetResult(); }
                Assert.Equal(11, (await probe.ReadFrame(session))["id"]?.GetValue<int>());
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                probe.AssertEmpty();
            }, beforePublish: async (_, message, ct) =>
            {
                if (message.Frame is null || !transport.Sent.Contains("tools/list")) return;
                writing.TrySetResult(ct);
                await release.Task;
            });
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
            var writing = NewStopSignal();
            var release = NewStopSignal();
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list",
                getResponse: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
                pingResponse: async ct =>
                {
                    pinged.TrySetResult(ct);
                    await answer.Task.WaitAsync(ct);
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
                    answer.TrySetResult();
                    while (!loop.IsCompleted) await Task.Delay(1, ct);
                    Assert.False(ping.IsCancellationRequested);
                }
                finally
                {
                    spread.Set();
                    answer.TrySetResult();
                    release.TrySetResult();
                }
                await ExpectEndAsync(probe, session);
                await execution.Stopped.WaitAsync(ct);
                await using var db = await opening.Databases.CreateDbContextAsync();
                var row = await db.Set<MemberHttpExecution>().SingleAsync(ct);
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
            var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            await WithNotificationProxyAsync(opening, authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    await StartListeningAsync(probe, session, stream);
                    var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                    authority.Hold = () => true;
                    try
                    {
                        Assert.True(stream.SendChange());
                        await authority.Held.Task.WaitAsync(probe.Token);
                        probe.ListTools(session, 11);
                        await ExpectEndAsync(probe, session);
                        await stopped.WaitAsync(probe.Token);
                        Assert.False(authority.Returned.Task.IsCompleted);
                    }
                    finally { authority.Resume.TrySetResult(); }
                    await authority.Returned.Task.WaitAsync(probe.Token);
                    Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                    probe.AssertEmpty();
                });
        });

    private sealed record EndedSharedConnection(NotificationProbe Probe, RelaySession Session, IdleNotificationStream Stream,
        Task<CancellationToken> Writing, Task Ended, Action Release);

    /// <summary>Holds up one write to the app, and checks the end of the session after the scenario.</summary>
    private static Task WithEndedSharedConnectionAsync(bool owner, Func<GatewayToNodeMessage, bool> held,
        Func<EndedSharedConnection, Task> run, string endedOn = "tools/list") =>
        WithApprovedOpeningAsync(async opening =>
        {
            RelaySession session;
            if (owner)
            {
                session = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
                await ReceiveAsync(Receiver(opening, session.Id, enabled: false), session);
            }
            else session = await OpenHttpDispatchSessionAsync(opening);
            var stream = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: endedOn);
            var writing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = NewStopSignal();
            await WithNotificationProxyAsync(opening, opening.Authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    await StartListeningAsync(probe, session, stream);
                    var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                    var ended = NewStopSignal();
                    await using var registration = NotificationLifetime(probe, session).Register(() => ended.TrySetResult());
                    try
                    {
                        await run(new(probe, session, stream, writing.Task, ended.Task, () => release.TrySetResult()));
                        await ExpectEndAsync(probe, session, reply: endedOn == "tools/list");
                    }
                    finally { release.TrySetResult(); }
                    await stopped.WaitAsync(probe.Token);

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
                }, localConnection: session.AgentConnectionId);
        });

    private static async Task StartListeningAsync(NotificationProbe probe, RelaySession session, IdleNotificationStream stream)
    {
        probe.Initialize(session, 10);
        Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
        probe.Initialized(session);
        await stream.WaitForReadAsync(probe.Token);
    }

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

    private static async Task ExpectEndAsync(NotificationProbe probe, RelaySession session, bool reply = true)
    {
        if (reply)
        {
            var last = await probe.ReadFrame(session);
            Assert.Equal(11, last["id"]?.GetValue<int>());
            Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
        }
        await probe.ExpectCloseSentAsync(session, "upstream_session_ended");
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
