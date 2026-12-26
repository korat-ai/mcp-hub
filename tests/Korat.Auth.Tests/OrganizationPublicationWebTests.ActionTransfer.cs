using System.Data;
using System.Data.Common;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionTransferEditBeforePublicationDoesNotSendOrFallback(bool sourceError)
    {
        var gate = new BeforeActionPublication();
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var original = await QueuedTicketAsync(source);
            var offer = QueuedOffer(original, 501);
            await using var probes = await wire.SenderConnection.SubscribeCoreAsync<byte[]>(
                NatsSubjects.MemberReplyReady(offer.ReceiverId), cancellationToken: ct);
            await wire.SenderConnection.PingAsync(ct);
            if (sourceError) source.Transport.OverrideCallError = _ => SourceActionError();
            queue.HoldResponse = (id, _) =>
            {
                if (id == 501) gate.Arm();
                return Task.CompletedTask;
            };
            try
            {
                await queue.SendAsync(offer);
                await gate.Waiting.Task.WaitAsync(ct);
                // The worker has accepted the reply, selected the remote
                // route and completed its readiness round trip. Stop before
                // the publication transaction takes its first decision lock.
                var probe = await probes.Msgs.ReadAsync(ct);
                Assert.NotEmpty(probe.ReplyTo!);
                await AssertStartedAsync(source, offer);
                Assert.False(await source.Card.Db.Set<MemberActionOutput>().AnyAsync(
                    r => r.AttemptId == offer.AttemptId, ct));
                wire.AssertNoPacket();

                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                await source.AllowAsync();
                var restored = await QueuedTicketAsync(source);
                Assert.NotEqual(original.Revision, restored.Revision);
                Assert.Equal(original.Selection!.Generation, restored.Selection!.Generation);
                Assert.Empty(queue.OfferedReplies);
            }
            finally { gate.Resume.TrySetResult(); }

            // A later FIFO item reaching the receiver proves that handling
            // the first result is complete. Both use the real broker path.
            var next = QueuedOffer(await QueuedTicketAsync(source), 502);
            await queue.SendAsync(next);
            var packet = await wire.ReadPacketAsync(ct);
            Assert.Equal(next, packet.Reply.Dispatch);
            AssertTransferResponse(await queue.ReadReplyAsync(502, refusal: false), sourceError);
            var settled = await WaitForActionTransferAsync(source, next.AttemptId, r => r.FinishedAt.HasValue);
            Assert.False(settled.Withheld);
            Assert.Equal(next, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Equal(next, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertReceived(source, 501, 502);
            queue.AssertNoOrdinaryReply();

            Assert.False(await source.Card.Db.Set<MemberTransferAttempt>().AnyAsync(r => r.ActionId == offer.AttemptId &&
                r.ClaimedAt != null, ct));
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AnyAsync(r => r.AttemptId == offer.AttemptId &&
                r.InvokedAt != null, ct));
            wire.AssertNoPacket();
        }, sourceInterceptor: gate);
    }

    private sealed class BeforeActionPublication : DbCommandInterceptor
    {
        private int _armed;
        internal TaskCompletionSource Waiting { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();
        internal void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            // The earlier CanReturnAsync snapshot uses repeatable read.
            if (command.Transaction?.IsolationLevel == IsolationLevel.ReadCommitted &&
                command.CommandText.StartsWith("SET LOCAL lock_timeout", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Waiting.TrySetResult();
                await Resume.Task.WaitAsync(ct);
            }
            return result;
        }
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ActionTransferPublicationMayReturnButReceiverWithholdsAfterPolicyEdit(bool sourceError, bool restore)
        => WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 511);
            var entered = NewStopSignal();
            var resume = NewStopSignal();
            if (sourceError) source.Transport.OverrideCallError = _ => SourceActionError();
            queue.BeforeReplyAdmission = async token =>
            {
                if (entered.TrySetResult()) await resume.Task.WaitAsync(token);
            };

            MemberReplyPacket packet;
            try
            {
                await queue.SendAsync(offer);
                packet = await wire.ReadPacketAsync(ct);
                Assert.Equal(offer, packet.Reply.Dispatch);
                AssertTransferReply(packet.Reply, sourceError);
                await entered.Task.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                var attempt = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ClaimedAt.HasValue);
                Assert.Null(attempt.FinishedAt);
                Assert.NotNull(attempt.ActionClaimId);
                await AssertTransferBindingAsync(source, packet, attempt, "returned", receiverState: null);
                await AssertStartedAsync(source, offer);
                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                if (restore) await source.AllowAsync();
                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoOrdinaryReply();
            }
            finally { resume.TrySetResult(); }

            var withheld = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            Assert.True(withheld.Withheld);
            Assert.NotNull(withheld.ActionFinishId);
            Assert.Empty(queue.OfferedReplies);
            Assert.Empty(queue.ReturnedReplies);
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
            if (!restore) await source.AllowAsync();
            queue.BeforeReplyAdmission = null;
            source.Transport.OverrideCallError = null;
            await ReadFreshAsync(source, queue, 512);
            var fresh = await wire.ReadPacketAsync(ct);
            Assert.Equal(512, fresh.Reply.Dispatch.RequestId);
            queue.AssertReceived(source, 511, 512);
            Assert.Equal(fresh.Reply.Dispatch, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Equal(fresh.Reply.Dispatch, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionTransferTypedReceiverInvokedBeforeEditMayReturnAfterEdit(bool sourceError) =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 521);
            var invoked = NewStopSignal();
            var resume = NewStopSignal();
            if (sourceError) source.Transport.OverrideCallError = _ => SourceActionError();
            queue.BeforeReplyReturn = async reply =>
            {
                Assert.Equal(offer, reply.Dispatch);
                AssertTransferReply(reply, sourceError);
                invoked.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return true;
            };

            MemberReplyPacket packet;
            try
            {
                await queue.SendAsync(offer);
                packet = await wire.ReadPacketAsync(ct);
                Assert.Equal(offer, packet.Reply.Dispatch);
                await invoked.Task.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "invoked");
                var claimed = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ClaimedAt.HasValue);
                Assert.Null(claimed.FinishedAt);
                await AssertTransferBindingAsync(source, packet, claimed, "returned", "invoked");
                Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                    offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
                Assert.False(await MemberActionStart.HasPendingForChangeAsync(source.Card.Db,
                    offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                Assert.Single(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoOrdinaryReply();
            }
            finally { resume.TrySetResult(); }

            var output = await queue.ReadReplyAsync(521, refusal: false);
            AssertTransferResponse(output, sourceError);
            var returned = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            Assert.False(returned.Withheld);
            Assert.NotNull(returned.ActionFinishId);
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "returned");
            await AssertTransferBindingAsync(source, packet, returned, "returned", "returned");
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));

            queue.BeforeReplyReturn = null;
            source.Transport.OverrideCallError = null;
            await source.AllowAsync();
            await ReadFreshAsync(source, queue, 522);
            Assert.Equal(522, (await wire.ReadPacketAsync(ct)).Reply.Dispatch.RequestId);
            queue.AssertReceived(source, 521, 522);
            Assert.Equal(2, queue.OfferedReplies.Count);
            Assert.Equal(2, queue.ReturnedReplies.Count);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        });

    [SkippableTheory]
    [InlineData("ordinary")]
    [InlineData("unbound")]
    public Task ActionTransferIncompatibleRemotePeerCannotReceiveRestrictedReply(string target) =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 531);
            if (target == "unbound") queue.ReplyRegistration!.UnbindBackend(first.Evidence.SessionId);
            var next = QueuedOffer(ticket, 532);
            await queue.SendAsync(first);
            await queue.SendAsync(next);
            await AssertStartedAsync(source, first);
            await AssertStartedAsync(source, next);
            queue.AssertReceived(source, 531, 532);
            Assert.Empty(queue.OfferedReplies);
            Assert.Empty(queue.ReturnedReplies);
            Assert.False(await source.Card.Db.Set<MemberTransferAttempt>().AnyAsync(r =>
                r.ActionId == first.AttemptId && (r.ClaimedAt != null || !r.Withheld), ct));
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AnyAsync(r =>
                r.AttemptId == first.AttemptId && r.InvokedAt != null, ct));
            await wire.SenderConnection.PingAsync(ct);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, replyTarget: target == "ordinary" ? "ordinary" : "typed");

    [SkippableFact]
    public Task ActionTransferExactAndAlteredPacketsCannotRepeatCallback() =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var first = QueuedOffer(await QueuedTicketAsync(source), 541);
            await queue.SendAsync(first);
            var packet = await wire.ReadPacketAsync(ct);
            await queue.ReplyAsync(541, allowed: true);
            await WaitForActionTransferAsync(source, first.AttemptId, r => r.FinishedAt.HasValue);

            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = first.RequestId,
                ["error"] = SourceActionError()
            };
            var changed = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(first, new HttpMcpMessage(response)));
            await wire.PublishPacketAsync(packet, ct);
            await wire.PublishPacketAsync(packet with { Reply = changed }, ct);
            await wire.PublishPacketAsync(packet with { TransferId = Guid.NewGuid() }, ct);
            for (var i = 0; i < 3; i++) await wire.ReadPacketAsync(ct);

            // Publish another legitimate result after the repeated packets on
            // the same subject. The original recipient processes them in order.
            await ReadFreshAsync(source, queue, 542);
            var fresh = await wire.ReadPacketAsync(ct);
            Assert.Equal(542, fresh.Reply.Dispatch.RequestId);
            var settled = await WaitForActionTransferAsync(source, first.AttemptId, r => r.FinishedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            Assert.Equal(2, await source.Card.Db.Set<MemberTransferAttempt>()
                .CountAsync(r => r.ActionId == first.AttemptId || r.ActionId == fresh.Reply.Dispatch.AttemptId, ct));
            Assert.Equal(new long[] { 541, 542 }, queue.OfferedReplies.Select(r => r.Dispatch.RequestId));
            Assert.Equal(new long[] { 541, 542 }, queue.ReturnedReplies.Select(r => r.Dispatch.RequestId));
            queue.AssertReceived(source, 541, 542);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        });

    [SkippableFact]
    public Task ActionTransferFaultedReceiverCannotRepeatOrSettleFromPublisherReturn() =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 591);
            queue.BeforeReplyReturn = reply => reply.Dispatch == offer
                ? Task.FromException<bool>(new IOException("Synthetic interrupted typed receiver."))
                : Task.FromResult(true);
            await queue.SendAsync(offer);
            var packet = await wire.ReadPacketAsync(ct);
            Assert.Equal(offer, packet.Reply.Dispatch);
            await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "invoked");
            // The publisher has finished, but the receiver callback failed.
            // The persisted claim is still a removal obligation.
            var first = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ClaimedAt.HasValue);
            Assert.Null(first.FinishedAt);
            Assert.Null(first.ActionFinishId);
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));

            await wire.PublishPacketAsync(packet, ct);
            Assert.Equal(packet.TransferId, (await wire.ReadPacketAsync(ct)).TransferId);
            await queue.SendAsync(offer);
            // The next valid callback must not settle the original attempt or
            // cause the failed typed callback to be invoked a second time.
            await ReadFreshAsync(source, queue, 592);
            var fresh = await wire.ReadPacketAsync(ct);
            Assert.Equal(592, fresh.Reply.Dispatch.RequestId);
            await WaitForActionTransferAsync(source, fresh.Reply.Dispatch.AttemptId, r => r.FinishedAt.HasValue);
            first = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ClaimedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, first, "returned", "invoked");
            Assert.Null(first.FinishedAt);
            Assert.Equal(2, queue.OfferedReplies.Count);
            Assert.Equal(fresh.Reply.Dispatch, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertReceived(source, 591, 592);
            queue.AssertNoOrdinaryReply();
            await RemoveOutputActionAsync(source);
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
        });

    private static void AssertTransferReply(MemberActionReply reply, bool sourceError)
    {
        Assert.False(reply.IsRefusal);
        Assert.Equal((byte)'\n', reply.Bytes[reply.Bytes.Length - 1]);
        AssertTransferResponse(JsonNode.Parse(reply.Bytes.ToByteArray())!, sourceError);
    }

    private static void AssertTransferResponse(JsonNode output, bool sourceError)
    {
        if (sourceError)
        {
            Assert.Null(output["result"]);
            Assert.True(JsonNode.DeepEquals(SourceActionError(), output["error"]));
        }
        else
        {
            Assert.Null(output["error"]);
            AssertRunbookResult(output["result"]);
        }
    }
}
