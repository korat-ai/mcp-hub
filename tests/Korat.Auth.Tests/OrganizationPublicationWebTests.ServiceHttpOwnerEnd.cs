using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpOwnerReceivesFinalReplyDuringNotificationDrain() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            var original = Receiver(opening, request.Id, enabled: false);
            var owner = await ReceiveAsync(original, request);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var drain = NewStopSignal();
            using var stream = new IdleNotificationStream(drain.Task);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                Task stopped;
                try
                {
                    await InitializeHttpStopSessionAsync(probe, owner, 10);
                    Assert.True(await stream.WaitForReadAsync(ct));
                    stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(owner));
                    Assert.Equal(31, probe.AvailableNotificationSlots);

                    probe.ListTools(owner, 11);
                    await stream.Cancelled.Task.WaitAsync(ct);
                    Assert.False(stopped.IsCompleted);
                    Assert.Equal(31, probe.AvailableNotificationSlots);

                    var last = await probe.ReadFrame(owner);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, owner, "upstream_session_ended", expectMemberReceipt: false);
                    Assert.Equal(SessionStatus.Closed, (await original.GetAsync()).Status);
                    Assert.False(stopped.IsCompleted);
                    Assert.Equal(31, probe.AvailableNotificationSlots);
                    Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                }
                finally { drain.TrySetResult(); }

                await stopped.WaitAsync(ct);
                Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                Assert.Equal(32, probe.AvailableNotificationSlots);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            }, sessionFactory: id => id == owner.Id ? original : throw new InvalidOperationException($"Unexpected session {id}"));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ServiceHttpFinalReplyLeavesTheAdmittedLocalWriteAlone(bool owner) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            var original = Receiver(opening, request.Id, enabled: false);
            var session = owner ? await ReceiveAsync(original, request) : await OpenHttpDispatchSessionAsync(opening);
            using var stream = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            var admitted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = NewStopSignal();
            var ended = NewStopSignal();

            await WithNotificationProxyAsync(opening, opening.Authority, transport,
                new IdleNotificationClock(opening.Clock.Now), async probe =>
                {
                    var ct = probe.Token;
                    await InitializeHttpStopSessionAsync(probe, session, 10);
                    Assert.True(await stream.WaitForReadAsync(ct));
                    using var cancelled = stream.ReadToken.Register(() => ended.TrySetResult());
                    try
                    {
                        Assert.True(stream.SendChange());
                        var writer = await admitted.Task.WaitAsync(ct);
                        probe.ListTools(session, 11);
                        await ended.Task.WaitAsync(ct);
                        // A cancellation here could tear down the agent's entire shared RPC.
                        Assert.False(writer.IsCancellationRequested);
                        probe.AssertEmpty();
                    }
                    finally { release.TrySetResult(); }

                    var notification = await probe.ReadFrame(session);
                    Assert.Equal("notifications/tools/list_changed", notification["method"]!.GetValue<string>());
                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended", expectMemberReceipt: !owner);

                    // A frame for a different session must still reach this same local registration.
                    var peer = SessionId.New();
                    Assert.True(await probe.WorkerRoutes.PushHttpCloudResponseAsync(peer, session.AgentConnectionId,
                        """{"jsonrpc":"2.0","id":42,"result":{}}"""u8.ToArray(), ct));
                    Assert.Equal(42, (await probe.ReadFrame(peer, session.AgentConnectionId))["id"]!.GetValue<int>());
                    probe.AssertEmpty();
                }, beforePublish: async (_, message, token) =>
                {
                    if (message.Frame is not { } frame ||
                        JsonNode.Parse(frame.Ciphertext.ToByteArray())?["method"] is null) return;
                    admitted.TrySetResult(token);
                    await release.Task;
                }, localConnection: session.AgentConnectionId,
                sessionFactory: id => owner && id == request.Id ? original : Receiver(opening, id));
        });
}
