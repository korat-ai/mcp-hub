using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableFact]
    public Task ActionTransferOverflowKeepsMissingReplyPendingAfterDrain() =>
        NatsRecipientIntegrationTests.WithBrokerAsync(url => WithQueuedEmployeesAsync(async (first, _, _, other) =>
        {
            await WithActionTransferConnectionAsync(url, first, async (source, queue, wire) =>
            {
                var ct = source.Token;
                var ticket = await QueuedTicketAsync(source);
                // Hold the callback, fill the 16 buffered slots, then publish one more.
                // A separate subscriber observes publication even if the receiver drops it.
                const int firstId = 600, capacity = 16, missingId = firstId + capacity + 1;
                var burst = Enumerable.Range(firstId, capacity + 2).Select(id => QueuedOffer(ticket, id)).ToArray();
                var entered = NewStopSignal();
                var resume = NewStopSignal();
                var dropped = new TaskCompletionSource<NatsMessageDroppedEventArgs>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                wire.ReceiverConnection.MessageDropped += (_, args) =>
                {
                    dropped.TrySetResult(args);
                    return ValueTask.CompletedTask;
                };
                queue.BeforeReplyReturn = async reply =>
                {
                    if (reply.Dispatch == burst[0])
                    {
                        entered.TrySetResult();
                        await resume.Task.WaitAsync(ct);
                    }
                    return true;
                };

                var packets = new List<MemberReplyPacket>();
                try
                {
                    foreach (var action in burst)
                    {
                        await queue.SendAsync(action);
                        var packet = await wire.ReadPacketAsync(ct);
                        Assert.Equal(action, packet.Reply.Dispatch);
                        packets.Add(packet);
                        if (action == burst[0]) await entered.Task.WaitAsync(ct);
                    }

                    var loss = await dropped.Task.WaitAsync(ct);
                    Assert.Equal(NatsSubjects.MemberReply(burst[^1].ReceiverId), loss.Subject);
                    Assert.True(Assert.IsType<byte[]>(loss.Data).AsSpan().SequenceEqual(packets[^1].Encode()));
                    await WaitForTransferStageAsync(source, burst[^1].AttemptId, "publication", "returned");

                    await VerifyOtherOrganizationAsync();
                    Assert.Equal(burst[0], Assert.Single(queue.OfferedReplies).Dispatch);
                    Assert.Empty(queue.ReturnedReplies);
                }
                finally { resume.TrySetResult(); }

                for (var id = firstId; id < missingId; id++) await queue.ReplyAsync(id, allowed: true);
                await WaitForActionTransferAsync(source, burst[^2].AttemptId, r => r.FinishedAt.HasValue);

                // A later reply can still be delivered. Close with that writer active
                // and one more reply in the same inbox, so drain has real work to do.
                var marker = QueuedOffer(ticket, missingId + 1);
                var tail = QueuedOffer(ticket, missingId + 2);
                var (last, buffered) = await CloseWithBufferedReplyAsync();
                await first.Withdraw().WaitAsync(ct);

                var expected = burst[..^1].Append(marker).ToArray();
                Assert.Equal(expected, queue.OfferedReplies.Select(r => r.Dispatch));
                Assert.Equal(expected, queue.ReturnedReplies.Select(r => r.Dispatch));
                queue.AssertReceived(source, Enumerable.Range(firstId, burst.Length + 2).ToArray());
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();
                wire.AssertNoPacket();

                var missing = packets[^1];
                var transfers = await first.Db.Set<MemberTransferAttempt>().AsNoTracking()
                    .Where(r => r.ReceiverId == marker.ReceiverId).ToDictionaryAsync(r => r.AttemptId, ct);
                // Setup also transfers ordinary discovery frames on this receiver.
                Assert.Equal(burst.Length + 2, transfers.Values.Count(r => r.ActionId.HasValue));
                Assert.Equal(missing.TransferId, Assert.Single(transfers.Values, r => r.FinishedAt is null).AttemptId);
                foreach (var packet in packets.SkipLast(1).Append(last))
                {
                    var row = transfers[packet.TransferId];
                    Assert.Equal(packet.Reply.Dispatch.AttemptId, row.ActionId);
                    Assert.NotNull(row.ActionClaimId);
                    Assert.NotNull(row.ActionFinishId);
                    Assert.NotNull(row.FinishedAt);
                    Assert.False(row.Withheld);
                }
                var withheld = transfers[buffered.TransferId];
                Assert.True(withheld.Withheld);
                Assert.NotNull(withheld.ActionClaimId);
                Assert.NotNull(withheld.ActionFinishId);
                Assert.NotNull(withheld.ClaimedAt);
                Assert.NotNull(withheld.FinishedAt);
                await AssertTransferBindingAsync(source, buffered, withheld, "returned", null);
                var pending = transfers[missing.TransferId];
                Assert.False(pending.Withheld);
                Assert.Null(pending.ClaimedAt);
                Assert.Null(pending.ActionClaimId);
                Assert.Null(pending.FinishedAt);
                Assert.Null(pending.ActionFinishId);
                await AssertTransferBindingAsync(source, missing, pending, "returned", null);
                await AssertStartedAsync(source, burst[^1]);

                // A fresh reader cannot infer receipt from successful publication or drain.
                var page = await new MemberOpeningRecovery(first.Opening.Databases)
                    .ReadAsync(ticket.Scope.Organization.Value, ticket.Scope.Pin.ActivationId, ticket.Scope.Pin.GrantId, ct: ct);
                Assert.NotNull(page);
                var item = Assert.Single(page.Items, i => i.Handle == pending.Handle);
                Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, item.Receiver);
                Assert.Equal(MemberOpeningRecovery.TransferHistory.Pending, item.Transfers);

                async Task VerifyOtherOrganizationAsync()
                {
                    // Same broker connection and receiving router, different registration.
                    await using var network = wire.ForPeer();
                    await WithInstalledConnectionAsync(other, async peer =>
                    {
                        await peer.AllowAsync();
                        var reads = peer.Queue;
                        var second = await QueuedTicketAsync(peer);
                        Assert.NotEqual(ticket.Scope.Organization, second.Scope.Organization);
                        var action = QueuedOffer(second, missingId);
                        await reads.SendAsync(action);
                        var packet = await network.ReadPacketAsync(peer.Token);
                        Assert.Equal(action, packet.Reply.Dispatch);
                        Assert.NotEqual(packets[^1].TransferId, packet.TransferId);
                        await reads.ReplyAsync(missingId, allowed: true);
                        var settled = await WaitForActionTransferAsync(peer, action.AttemptId, r => r.FinishedAt.HasValue);
                        await WaitForTransferStageAsync(peer, action.AttemptId, "publication", "returned");
                        await AssertTransferBindingAsync(peer, packet, settled, "returned", "returned");
                        Assert.Equal(action, Assert.Single(reads.ReturnedReplies).Dispatch);
                        reads.AssertReceived(peer, missingId);
                        reads.AssertNoOrdinaryReply();
                    }, queuedReads: true, replyTarget: "typed", network: network);
                }

                async Task<(MemberReplyPacket, MemberReplyPacket)> CloseWithBufferedReplyAsync()
                {
                    var writing = NewStopSignal();
                    var finish = NewStopSignal();
                    queue.BeforeReplyReturn = async reply =>
                    {
                        if (reply.Dispatch == marker)
                        {
                            writing.TrySetResult();
                            await finish.Task.WaitAsync(ct);
                        }
                        return true;
                    };
                    var registration = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
                    MemberReplyPacket activePacket, bufferedPacket;
                    Task closing;
                    try
                    {
                        await queue.SendAsync(marker);
                        activePacket = await wire.ReadPacketAsync(ct);
                        Assert.Equal(marker, activePacket.Reply.Dispatch);
                        await writing.Task.WaitAsync(ct);
                        await queue.SendAsync(tail);
                        bufferedPacket = await wire.ReadPacketAsync(ct);
                        Assert.Equal(tail, bufferedPacket.Reply.Dispatch);
                        await wire.ReceiverConnection.PingAsync(ct);
                        await WaitForTransferStageAsync(source, tail.AttemptId, "publication", "returned");
                        closing = registration.CloseAsync();
                        Assert.False(registration.IsActive);
                        Assert.False(registration.Cleanup.IsCompleted);
                    }
                    finally { finish.TrySetResult(); }
                    await queue.ReplyAsync(missingId + 1, allowed: true);
                    await closing.WaitAsync(ct);
                    await registration.Cleanup.WaitAsync(ct);
                    return (activePacket, bufferedPacket);
                }
            });
        }));
}
