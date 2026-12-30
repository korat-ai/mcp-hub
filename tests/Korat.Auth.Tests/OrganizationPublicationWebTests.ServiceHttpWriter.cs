using Korat.Domain;
using Korat.Domain.Persistence;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ServiceHttpReplyKeepsItsTurnBehindAnotherSession(bool owner, bool ended) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            var original = Receiver(opening, request.Id, enabled: false);
            var session = owner ? await ReceiveAsync(original, request) : await OpenHttpDispatchSessionAsync(opening);
            var peer = SessionId.New();
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = NewStopSignal();
            var answered = NewStopSignal();
            using var stream = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream,
                beforePostResponse: (id, _) =>
                {
                    if (id == 11) answered.TrySetResult();
                    return Task.CompletedTask;
                }, endedOn: ended ? "tools/list" : null);

            var clock = new IdleNotificationClock(opening.Clock.Now);
            await WithNotificationProxyAsync(opening, opening.Authority, transport,
                clock, async probe =>
                {
                    var ct = probe.Token;
                    await InitializeHttpStopSessionAsync(probe, session, 10);
                    Assert.True(await stream.WaitForReadAsync(ct));
                    var write = probe.WorkerRoutes.PushHttpCloudResponseAsync(peer, session.AgentConnectionId,
                        """{"jsonrpc":"2.0","id":42,"result":{}}"""u8.ToArray(), ct);
                    try
                    {
                        var writing = await entered.Task.WaitAsync(ct);
                        probe.ListTools(session, 11);
                        await answered.Task.WaitAsync(ct);
                        if (ended) await stream.Cancelled.Task.WaitAsync(ct);
                        // The HTTP transport answers before the worker starts sending the reply.
                        var turn = PushTurn(probe, session);
                        while (turn.CurrentCount > 0) await Task.Delay(1, ct);
                        // Keep the sibling's actual write longer than one output permission check.
                        var hold = MemberDispatchProtocol.Lifetime + TimeSpan.FromSeconds(1);
                        await Task.Delay(hold, ct);
                        // Age any reply window started before the writer was free. Each half-step
                        // lets a live employee GET renew before its separate permission expires.
                        for (var step = 0; step < 2; step++)
                        {
                            clock.Advance(hold / 2);
                            if (!owner && !ended)
                                await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);
                        }
                        Assert.Equal(0, turn.CurrentCount);
                        if (!ended) probe.ListTools(session, 12);
                        Assert.False(writing.IsCancellationRequested);
                        probe.AssertEmpty();
                    }
                    finally { release.TrySetResult(); }

                    Assert.True(await write.WaitAsync(ct));
                    Assert.Equal(42, (await probe.ReadFrame(peer, session.AgentConnectionId))["id"]!.GetValue<int>());
                    var first = await probe.ReadFrame(session);
                    Assert.Equal(11, first["id"]!.GetValue<int>());
                    if (ended)
                    {
                        Assert.Equal("The MCP server ended this session.", first["error"]!["message"]!.GetValue<string>());
                        await probe.ExpectClosedAsync(opening, session, "upstream_session_ended", expectMemberReceipt: !owner);
                    }
                    else
                    {
                        Assert.NotNull(first["result"]);
                        var next = await probe.ReadFrame(session);
                        Assert.Equal(12, next["id"]!.GetValue<int>());
                        Assert.NotNull(next["result"]);
                    }
                    Assert.Equal(ended ? 1 : 2, transport.Sent.Count(m => m == "tools/list"));
                    Assert.Single(transport.Sent, m => m == "GET");
                    Assert.DoesNotContain("ping", transport.Sent);
                    probe.AssertEmpty();
                }, beforePublish: async (_, message, token) =>
                {
                    if (message.Frame?.SessionId != peer.Value) return;
                    entered.TrySetResult(token);
                    await release.Task.WaitAsync(token);
                }, localConnection: session.AgentConnectionId, scenarioTimeout: TimeSpan.FromSeconds(24),
                sessionFactory: id => owner && id == request.Id ? original : Receiver(opening, id));
        });
}
