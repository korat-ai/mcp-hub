using System.Collections.Concurrent;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableFact]
    public Task ActionTransferWithdrawInsideCallbackDrainsOnlyOriginalRegistration() =>
        CheckCallbackWithdrawalAsync(new IdleNotificationClock(DateTimeOffset.UtcNow));

    private static Task CheckCallbackWithdrawalAsync(IdleNotificationClock clock) =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            await clock.WaitForTimerAsync(MemberDispatchProtocol.RenewAfter, ct);
            var offer = QueuedOffer(await QueuedTicketAsync(source), 561);
            var original = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            var beforeWithdrawal = NewStopSignal();
            var withdraw = NewStopSignal();
            var closed = NewStopSignal();
            var resume = NewStopSignal();
            var replacementWriter = new ReplacementActionWriter();
            var address = new ConnectionId(offer.Evidence.ConnectionId);
            var replacementId = Guid.NewGuid();
            SessionRoutingTable.AgentStreamRegistration? replacement = null;
            var replacementTarget = source.Receiver.TransferTarget! with { ReceiverId = replacementId };
            queue.BeforeReplyReturn = async reply =>
            {
                Assert.Equal(offer, reply.Dispatch);
                beforeWithdrawal.TrySetResult();
                await withdraw.Task.WaitAsync(ct);
                await source.Card.Withdraw();
                // Reuse the address with a distinct in-memory receiver. It has
                // no persisted authority for the old activation or packet.
                replacement = wire.Recipient.BeginMemberStreamRegistration(address, replacementWriter, ct,
                    source.Receiver with
                    {
                        TransferTarget = replacementTarget,
                        ConfirmAsync = _ => Task.CompletedTask,
                        AdmitFrameAsync = (_, _) => Task.FromResult(false)
                    });
                await replacement.Registered.WaitAsync(ct);
                Assert.True(replacement.TryBindBackend(offer.Evidence.SessionId));
                await wire.ReceiverConnection.PingAsync(ct);

                // The callback must resolve unregister to its original entry,
                // even after the address is owned by a newer subscription.
                await wire.Recipient.UnregisterAgentStreamAsync(address).WaitAsync(ct);
                Assert.False(original.IsActive);
                Assert.True(replacement.IsActive);
                closed.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return true;
            };

            MemberReplyPacket packet;
            try
            {
                await queue.SendAsync(offer);
                packet = await wire.ReadPacketAsync(ct);
                await beforeWithdrawal.Task.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "invoked");
                withdraw.TrySetResult();
                await closed.Task.WaitAsync(ct);
                Assert.False(original.Cleanup.IsCompleted);
                var stop = await source.Card.Db.Set<MemberReceiverStop>().AsNoTracking()
                    .SingleAsync(r => r.ReceiverId == offer.ReceiverId, ct);
                Assert.NotNull(stop.StartedAt);
                Assert.Null(stop.DrainedAt);
                Assert.Empty(queue.ReturnedReplies);
                Assert.True(Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(replacement).IsActive);
            }
            finally
            {
                withdraw.TrySetResult();
                resume.TrySetResult();
            }

            await queue.ReplyAsync(561, allowed: true);
            await original.Cleanup.WaitAsync(ct);
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "returned");
            var transfer = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, transfer, "returned", "returned");
            var drained = await source.Card.Db.Set<MemberReceiverStop>().AsNoTracking()
                .SingleAsync(r => r.ReceiverId == offer.ReceiverId, ct);
            Assert.NotNull(drained.DrainedAt);
            Assert.True(replacement!.IsActive);

            // Neither replaying to the old subscription nor addressing the old
            // packet to the replacement confers a new receiver identity.
            try
            {
                await wire.PublishPacketAsync(packet, ct);
                Assert.Equal(packet.TransferId, (await wire.ReadPacketAsync(ct)).TransferId);
                await wire.SenderConnection.PublishAsync(NatsSubjects.MemberReply(replacementId),
                    packet.Encode(), cancellationToken: ct);
                await wire.SenderConnection.PingAsync(ct);
                Assert.True(replacement.IsActive);
                await AssertStartedAsync(source, offer);
                Assert.Single(queue.OfferedReplies);
                Assert.Single(queue.ReturnedReplies);
                Assert.Empty(replacementWriter.Typed);
                Assert.Empty(replacementWriter.Ordinary);
                queue.AssertNoOrdinaryReply();

                // The replay above deliberately reused the old session id to
                // isolate receiver identity. A new backend has its own id.
                replacement.UnbindBackend(offer.Evidence.SessionId);
                var next = SessionId.New();
                Assert.True(replacement.TryBindBackend(next.Value));
                var notice = new TaskCompletionSource<GatewayToNodeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var observation = await wire.Observer.SubscribeConnectionAsync(address, (message, _) =>
                {
                    notice.TrySetResult(message);
                    return Task.CompletedTask;
                }, ct);
                clock.Advance(MemberDispatchProtocol.RenewAfter);
                var close = Assert.IsType<CloseSession>((await notice.Task.WaitAsync(ct)).CloseSession);
                Assert.Equal(offer.Evidence.SessionId, close.SessionId);
                Assert.Equal("upstream_notifications_unavailable", close.Reason);

                // Same sender, subject and ordered reader. Wait for the actual
                // write, so broker receipt alone cannot satisfy the assertion.
                var marker = new GatewayToNodeMessage
                {
                    PayloadLimitExceeded = new PayloadLimitExceeded { SessionId = next.Value, LimitName = "per_message_limit" }
                };
                Assert.True(await wire.Sender.SendToConnectionAsync(address, marker, ct));
                await replacementWriter.Written.Task.WaitAsync(ct);
                Assert.Equal(marker, Assert.Single(replacementWriter.Ordinary));
                Assert.Empty(replacementWriter.Typed);
                Assert.True(replacement.IsActive);
                queue.AssertNoOrdinaryReply();
            }
            finally
            {
                replacement.Close();
                await replacement.Cleanup.WaitAsync(ct);
            }
        }, notificationClock: clock);

    [Fact]
    public Task ActionTransferLocalCallbackUnregisterDoesNotCloseReplacement() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 563);
            var original = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            var routes = source.WorkerRoutes;
            var address = new ConnectionId(offer.Evidence.ConnectionId);
            var replacementSession = SessionId.New();
            var replacementId = Guid.NewGuid();
            var replacementWriter = new ReplacementActionWriter();
            SessionRoutingTable.AgentStreamRegistration? replacement = null;
            var invoked = NewStopSignal();
            var replace = NewStopSignal();
            var unregistered = NewStopSignal();
            var resume = NewStopSignal();
            queue.BeforeReplyReturn = async reply =>
            {
                Assert.Equal(offer, reply.Dispatch);
                invoked.TrySetResult();
                try
                {
                    await replace.Task.WaitAsync(ct);
                    replacement = routes.BeginMemberStreamRegistration(address, replacementWriter, ct,
                        source.Receiver with
                        {
                            TransferTarget = source.Receiver.TransferTarget! with { ReceiverId = replacementId },
                            ConfirmAsync = _ => Task.CompletedTask,
                            AdmitFrameAsync = (session, _) => Task.FromResult(session == replacementSession.Value)
                        });
                    await replacement.Registered.WaitAsync(ct);
                    Assert.True(replacement.TryBindBackend(replacementSession.Value));
                    await routes.UnregisterAgentStreamAsync(address).WaitAsync(ct);
                    unregistered.TrySetResult();
                    await resume.Task.WaitAsync(ct);
                    return true;
                }
                catch (Exception ex)
                {
                    unregistered.TrySetException(ex);
                    throw;
                }
            };

            try
            {
                try
                {
                    await queue.SendAsync(offer);
                    await invoked.Task.WaitAsync(ct);
                    await WaitForTransferStageAsync(source, offer.AttemptId, "local", "invoked");
                    replace.TrySetResult();
                    await unregistered.Task.WaitAsync(ct);
                    Assert.False(original.IsActive);
                    Assert.False(original.Cleanup.IsCompleted);
                    Assert.True(Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(replacement).IsActive);
                    Assert.Equal(offer, Assert.Single(queue.OfferedReplies).Dispatch);
                    Assert.Empty(queue.ReturnedReplies);
                    Assert.Empty(replacementWriter.Typed);
                }
                finally
                {
                    replace.TrySetResult();
                    resume.TrySetResult();
                }

                await queue.ReplyAsync(563, allowed: true);
                await original.Cleanup.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "local", "returned");
                Assert.Equal(offer, Assert.Single(queue.ReturnedReplies).Dispatch);
                Assert.Empty(replacementWriter.Typed);

                // The replacement owns a different receiver and session.
                // Check the same local typed routing path with a synthetic
                // refusal belonging to it, and a stale refusal from the old one.
                var next = offer with
                {
                    AttemptId = Guid.NewGuid(),
                    ReceiverId = replacementId,
                    RequestId = 564,
                    Evidence = offer.Evidence with { SessionId = replacementSession.Value }
                };
                var charged = 0;
                async Task<MemberReplyOutcome> Refuse(MemberActionReply reply) =>
                    await routes.PushActionReplyAsync(new SessionId(reply.Dispatch.Evidence.SessionId), address,
                        reply, null, _ => Task.FromResult(true), long.MaxValue, () => charged++, ct);

                Assert.Equal(MemberReplyOutcome.Rejected, await Refuse(MemberActionReply.Refused(offer)));
                Assert.Equal(0, charged);
                Assert.Empty(replacementWriter.Typed);
                Assert.Equal(MemberReplyOutcome.Delivered, await Refuse(MemberActionReply.Refused(next)));
                var delivered = Assert.Single(replacementWriter.Typed);
                Assert.True(delivered.IsRefusal);
                Assert.Equal(next, delivered.Dispatch);
                Assert.Equal(1, charged);
                Assert.Empty(replacementWriter.Ordinary);
                Assert.True(replacement!.IsActive);
                queue.AssertReceived(source, 563);
                queue.AssertNoOrdinaryReply();
            }
            finally
            {
                if (replacement is not null)
                {
                    replacement.Close();
                    await replacement.Cleanup.WaitAsync(ct);
                }
            }
        });

    [SkippableFact]
    public Task ActionTransferNewLocalRoutePreventsPublicationWithoutFallback()
    {
        var gate = new ActionTransferCommitGate("publication");
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 565);
            var original = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            var address = new ConnectionId(offer.Evidence.ConnectionId);
            var replacementWriter = new ReplacementActionWriter();
            SessionRoutingTable.AgentStreamRegistration? local = null;
            var freshEntered = NewStopSignal();
            var freshResume = NewStopSignal();
            gate.Attempt = offer.AttemptId;
            queue.HoldResponse = async (id, token) =>
            {
                if (id != 566) return;
                freshEntered.TrySetResult();
                await freshResume.Task.WaitAsync(token);
            };
            try
            {
                await queue.SendAsync(offer);
                await gate.Committed.Task.WaitAsync(ct);
                var pending = await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "pending");
                var reserved = await WaitForActionTransferAsync(source, offer.AttemptId, _ => true);
                Assert.Equal(pending.ReservationId, reserved.PublicationId);
                Assert.Null(pending.InvokedAt);
                Assert.Null(reserved.ClaimedAt);
                Assert.Null(reserved.FinishedAt);
                Assert.True(original.IsActive);

                // The publisher selected and reserved the remote path. Install
                // a matching typed writer locally before the actual publish.
                // It could accept these bytes if the sender chose the route again.
                // Its cleanup must not confirm the real remote receiver's drain.
                local = wire.Sender.BeginMemberStreamRegistration(address, replacementWriter, ct,
                    source.Receiver with { ConfirmAsync = _ => Task.CompletedTask });
                await local.Registered.WaitAsync(ct);
                Assert.True(local.TryBindBackend(offer.Evidence.SessionId));
                Assert.True(local.IsActive);
                Assert.True(original.IsActive);
                gate.Resume.TrySetResult();

                var skipped = await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "skipped");
                var withheld = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
                Assert.Equal(pending.ReservationId, skipped.ReservationId);
                Assert.Equal(reserved.AttemptId, withheld.AttemptId);
                Assert.Null(skipped.InvokedAt);
                Assert.NotNull(skipped.FinishedAt);
                Assert.True(withheld.Withheld);
                Assert.Null(withheld.ClaimedAt);
                Assert.Null(withheld.ActionClaimId);
                Assert.NotNull(withheld.ActionFinishId);
                Assert.Single(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                    .Where(r => r.AttemptId == offer.AttemptId).ToArrayAsync(ct));
                await AssertStartedAsync(source, offer);

                // The skipped publication charged no bytes. Repeating that
                // attempt must not create a refusal on the new local route.
                await queue.SendAsync(offer);
                var fresh = QueuedOffer(await QueuedTicketAsync(source), 566);
                await queue.SendAsync(fresh);
                await freshEntered.Task.WaitAsync(ct);
                // The next FIFO item reached the source. Keep the local
                // replacement active until all handling of the first has ended.
                Assert.Empty(replacementWriter.Typed);
                Assert.Empty(replacementWriter.Ordinary);
                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();
                wire.AssertNoPacket();

                local.Close();
                await local.Cleanup.WaitAsync(ct);
                Assert.True(original.IsActive);
                freshResume.TrySetResult();
                var packet = await wire.ReadPacketAsync(ct);
                Assert.Equal(fresh, packet.Reply.Dispatch);
                await queue.ReplyAsync(566, allowed: true);
                await WaitForTransferStageAsync(source, fresh.AttemptId, "publication", "returned");
                await WaitForTransferStageAsync(source, fresh.AttemptId, "receiver", "returned");
                var returned = await WaitForActionTransferAsync(source, fresh.AttemptId, r => r.FinishedAt.HasValue);
                Assert.False(returned.Withheld);
                await AssertTransferBindingAsync(source, packet, returned, "returned", "returned");
                Assert.Equal(fresh, Assert.Single(queue.OfferedReplies).Dispatch);
                Assert.Equal(fresh, Assert.Single(queue.ReturnedReplies).Dispatch);
                Assert.Empty(replacementWriter.Typed);
                Assert.Empty(replacementWriter.Ordinary);
                queue.AssertReceived(source, 565, 566);
                queue.AssertNoOrdinaryReply();
                wire.AssertNoPacket();
            }
            finally
            {
                gate.Resume.TrySetResult();
                freshResume.TrySetResult();
                if (local is not null)
                {
                    local.Close();
                    await local.Cleanup.WaitAsync(ct);
                }
            }
        }, sourceInterceptor: gate);
    }

    private sealed class ReplacementActionWriter : IAsyncStreamWriter<GatewayToNodeMessage>, IMemberActionReplyWriter
    {
        internal ConcurrentQueue<MemberActionReply> Typed { get; } = new();
        internal TaskCompletionSource Written { get; } = NewStopSignal();
        internal ConcurrentQueue<GatewayToNodeMessage> Ordinary { get; } = new();
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, CancellationToken.None);

        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct)
        {
            Ordinary.Enqueue(message);
            Written.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<bool> WriteReplyAsync(MemberActionReply reply)
        {
            Typed.Enqueue(reply);
            return Task.FromResult(true);
        }
    }

    [SkippableFact]
    public Task ActionTransferASecondCompanyCanReturnWhileFirstReceiverWaits() =>
        NatsRecipientIntegrationTests.WithBrokerAsync(url => WithQueuedEmployeesAsync(async (first, _, _, other) =>
        {
            await WithActionTransferConnectionAsync(url, first, async (source, queue, wire) =>
            {
                var ct = source.Token;
                var ticket = await QueuedTicketAsync(source);
                var offer = QueuedOffer(ticket, 571);
                var entered = NewStopSignal();
                var resume = NewStopSignal();
                queue.BeforeReplyAdmission = async token =>
                {
                    if (entered.TrySetResult()) await resume.Task.WaitAsync(token);
                };
                try
                {
                    await queue.SendAsync(offer);
                    var packet = await wire.ReadPacketAsync(ct);
                    await entered.Task.WaitAsync(ct);
                    await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                    await RemoveOutputActionAsync(source);
                    AssertReaderWithheld(await source.SelectAsync());

                    await WithActionTransferConnectionAsync(url, other, async (independent, otherQueue, otherWire) =>
                    {
                        var otherTicket = await QueuedTicketAsync(independent);
                        var otherOffer = QueuedOffer(otherTicket, 571);
                        Assert.NotEqual(offer.Evidence.GrantId, otherOffer.Evidence.GrantId);
                        await otherQueue.SendAsync(otherOffer);
                        var otherPacket = await otherWire.ReadPacketAsync(independent.Token);
                        Assert.NotEqual(packet.TransferId, otherPacket.TransferId);
                        Assert.Equal(otherOffer, otherPacket.Reply.Dispatch);
                        await otherQueue.ReplyAsync(571, allowed: true);
                        var starts = independent.Card.Db.Set<MemberActionStart>().AsNoTracking();
                        var originalStart = await starts.SingleAsync(r => r.AttemptId == offer.AttemptId, ct);
                        var independentStart = await starts.SingleAsync(r => r.AttemptId == otherOffer.AttemptId, independent.Token);
                        Assert.NotEqual(originalStart.OrganizationId, independentStart.OrganizationId);
                        var settled = await WaitForActionTransferAsync(independent, otherOffer.AttemptId, r => r.FinishedAt.HasValue);
                        await WaitForTransferStageAsync(independent, otherOffer.AttemptId, "publication", "returned");
                        await WaitForTransferStageAsync(independent, otherOffer.AttemptId, "receiver", "returned");
                        await AssertTransferBindingAsync(independent, otherPacket, settled, "returned", "returned");
                        Assert.Equal(otherOffer, Assert.Single(otherQueue.ReturnedReplies).Dispatch);
                        otherQueue.AssertReceived(independent, 571);
                        otherQueue.AssertNoOrdinaryReply();
                    });
                    Assert.Empty(queue.OfferedReplies);
                }
                finally { resume.TrySetResult(); }

                var withheld = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
                Assert.True(withheld.Withheld);
                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertReceived(source, 571);
                await source.AllowAsync();
                queue.BeforeReplyAdmission = null;
                await ReadFreshAsync(source, queue, 572);
                Assert.Equal(572, (await wire.ReadPacketAsync(ct)).Reply.Dispatch.RequestId);
                Assert.Single(queue.ReturnedReplies);
                queue.AssertNoOrdinaryReply();
            });
        }));
}
