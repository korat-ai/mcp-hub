using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpStopSeparatesTwoWorkersForOneAddressIncludingAnEarlyDenial() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var owner = await OpenOwnerHttpStopSessionAsync(opening);
            var first = NewStopSignal();
            var denied = NewStopSignal();
            var releaseFirst = NewStopSignal();
            var releaseDenied = NewStopSignal();
            var disposed = NewStopSignal();
            using var transport = new NotificationsHttpTransport(clientDisposed: index =>
            {
                if (index == 3) disposed.TrySetResult();
            });

            async Task HoldAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken _)
            {
                if (connection != session.AgentConnectionId || message.Frame is not { } frame) return;
                var reply = JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
                switch (reply["id"]!.GetValue<int>())
                {
                    case 11:
                        first.TrySetResult();
                        await releaseFirst.Task;
                        break;
                    case 12:
                        denied.TrySetResult();
                        await releaseDenied.Task;
                        break;
                }
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                var ct = probe.Token;
                var proxy = probe.Proxy;
                try
                {
                    await ReadHttpStopRunbookAsync(probe, owner, 20);
                    probe.ReadRunbook(session, 11);
                    await first.Task.WaitAsync(ct);
                    var old = proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                    Assert.NotNull(old);
                    await opening.Withdraw();
                    await Receiver(opening, session.Id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
                    await proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(ct);
                    Assert.Null(proxy.ObserveExecution(session.Id, session.AgentConnectionId));

                    // A frame already travelling to this grain can arrive after close.
                    // Its rejection is also output, even before a successful permission read.
                    var before = transport.Sent.ToArray();
                    probe.ReadRunbook(session, 12);
                    await denied.Task.WaitAsync(ct);
                    var late = proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                    Assert.NotNull(late);
                    Assert.NotEqual(old.ExecutionId, late.ExecutionId);
                    Assert.Equal(before, transport.Sent.ToArray());
                    await proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(ct);
                    await disposed.Task.WaitAsync(ct);
                    Assert.False(old.Stopped.IsCompleted);
                    releaseFirst.TrySetResult();
                    await old.Stopped.WaitAsync(ct);
                    var response = await probe.ReadFrame(session);
                    Assert.Equal(11, response["id"]!.GetValue<int>());
                    AssertRunbookResult(response["result"]);
                    await ReadHttpStopRunbookAsync(probe, owner, 21);
                    Assert.False(late.Stopped.IsCompleted);
                    releaseDenied.TrySetResult();
                    await late.Stopped.WaitAsync(ct);
                    var rejection = await probe.ReadFrame(session);
                    Assert.Equal(12, rejection["id"]!.GetValue<int>());
                    Assert.Equal(-32000, rejection["error"]!["code"]!.GetValue<int>());
                    Assert.Null(rejection["result"]);
                    probe.AssertEmpty();
                }
                finally
                {
                    releaseFirst.TrySetResult();
                    releaseDenied.TrySetResult();
                }
            }, beforePublish: HoldAsync);
        });
}
