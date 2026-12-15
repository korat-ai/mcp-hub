using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpStopSeparatesTwoWorkersForOneAddressIncludingAnEarlyDenial() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var independent = await InviteAsync(owner, space, colleague);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var second = await PublishForRenewalAsync(owner, reviewer, review, independent, source.Id.Value);
            Task RemoveAsync() => CloseRegisteredAssignmentAsync(owner, assignment);
            var opening = (await ApproveRegisteredRunbookAsync(writer, reader, client, owner,
                employee, publication, clock, RemoveAsync)).Opening;
            var other = (await ApproveRegisteredRunbookAsync(writer, reader, client, owner,
                colleague, second, clock, () => CloseRegisteredAssignmentAsync(owner, independent))).Opening;
            var session = await OpenHttpDispatchSessionAsync(opening);
            var survivor = await OpenHttpDispatchSessionAsync(other);
            Assert.Equal(session.McpServerId, survivor.McpServerId);
            Assert.Equal((employee.Id, colleague.Id), (opening.Pin.AccountId, other.Pin.AccountId));
            Assert.NotEqual(session.GrantId, survivor.GrantId);
            Assert.NotEqual(session.AgentConnectionId, survivor.AgentConnectionId);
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
                    await ReadHttpStopRunbookAsync(probe, survivor, 20);
                    var independentWorker = proxy.ObserveExecution(survivor.Id, survivor.AgentConnectionId);
                    Assert.NotNull(independentWorker);
                    probe.ReadRunbook(session, 11);
                    await first.Task.WaitAsync(ct);
                    var old = proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                    Assert.NotNull(old);
                    await RemoveAsync();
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
                    await ReadHttpStopRunbookAsync(probe, survivor, 21);
                    Assert.False(old.Stopped.IsCompleted);
                    releaseFirst.TrySetResult();
                    await old.Stopped.WaitAsync(ct);
                    var response = await probe.ReadFrame(session);
                    Assert.Equal(11, response["id"]!.GetValue<int>());
                    AssertRunbookResult(response["result"]);
                    Assert.False(late.Stopped.IsCompleted);
                    releaseDenied.TrySetResult();
                    await late.Stopped.WaitAsync(ct);
                    var rejection = await probe.ReadFrame(session);
                    Assert.Equal(12, rejection["id"]!.GetValue<int>());
                    Assert.Equal(-32000, rejection["error"]!["code"]!.GetValue<int>());
                    Assert.Null(rejection["result"]);
                    await ReadHttpStopRunbookAsync(probe, survivor, 22);
                    Assert.Same(independentWorker, proxy.ObserveExecution(survivor.Id, survivor.AgentConnectionId));
                    Assert.False(independentWorker.Stopped.IsCompleted);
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
