using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Relay.V1;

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
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpEndedRequestLetsAStartedChangeFinish(bool owner) =>
        WithEndedSharedConnectionAsync(owner, message => MethodOf(message) is not null, async e =>
        {
            Assert.True(e.Stream.SendChange());
            var write = await e.Writing.WaitAsync(e.Probe.Token);
            e.Probe.ListTools(e.Session, 11);
            await e.Ended.WaitAsync(e.Probe.Token);
            Assert.False(write.IsCancellationRequested);
            e.Probe.AssertEmpty();
            e.Release();
            Assert.Equal("notifications/tools/list_changed",
                (await e.Probe.ReadFrame(e.Session))["method"]?.GetValue<string>());
        });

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
        Func<EndedSharedConnection, Task> run) =>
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
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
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
                        await ExpectEndAsync(probe, session);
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

    private static async Task ExpectEndAsync(NotificationProbe probe, RelaySession session)
    {
        var last = await probe.ReadFrame(session);
        Assert.Equal(11, last["id"]?.GetValue<int>());
        Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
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
