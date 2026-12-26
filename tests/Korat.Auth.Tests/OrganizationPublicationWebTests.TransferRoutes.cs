using System.Data.Common;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public void ActionTransferRetainsUnchargedAttemptsAtCapacityWithoutEviction()
    {
        var attempts = new HttpMcpProxyGrain.ActionAttempts(2);
        var withheld = Guid.NewGuid();
        var offered = Guid.NewGuid();
        var later = Guid.NewGuid();
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.New, attempts.Begin(withheld));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.Duplicate, attempts.Begin(withheld));
        Assert.Throws<InvalidOperationException>(() => attempts.Charge(withheld));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.New, attempts.Begin(offered));
        Assert.Throws<InvalidOperationException>(() => attempts.Charge(withheld));
        attempts.Charge(offered);
        Assert.Throws<InvalidOperationException>(() => attempts.Charge(offered));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.Full, attempts.Begin(later));
        Assert.Throws<InvalidOperationException>(() => attempts.Charge(later));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.Duplicate, attempts.Begin(withheld));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.Duplicate, attempts.Begin(offered));
        Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.Full, attempts.Begin(later));
    }

    [SkippableTheory]
    [InlineData("publication")]
    [InlineData("receiver")]
    public Task ActionTransferLostReturnLeavesOnlyTheOriginalObligation(string stage)
    {
        var fault = new MissingOutputReturn();
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var original = QueuedOffer(await QueuedTicketAsync(source), 611);
            fault.Attempt = original.AttemptId;
            await queue.SendAsync(original);
            var first = await wire.ReadPacketAsync(ct);
            Assert.Equal(original, first.Reply.Dispatch);
            await queue.ReplyAsync(611, true);
            // Repeating the same offer must not repair the lost record by
            // reading the source again or replacing the original response.
            await queue.SendAsync(original);
            await ReadFreshAsync(source, queue, 612);
            var second = await wire.ReadPacketAsync(ct);
            Assert.Equal(612, second.Reply.Dispatch.RequestId);
            await WaitForActionTransferAsync(source, second.Reply.Dispatch.AttemptId, r => r.FinishedAt.HasValue);
            await WaitForTransferStageAsync(source, second.Reply.Dispatch.AttemptId, "publication", "returned");
            Assert.Equal(2, fault.Lost);

            var row = await WaitForActionTransferAsync(source, original.AttemptId, _ => true);
            await AssertTransferBindingAsync(source, first, row,
                stage == "publication" ? "invoked" : "returned",
                stage == "receiver" ? "invoked" : "returned");
            Assert.Equal(stage == "publication", row.FinishedAt.HasValue);
            Assert.Equal(stage == "publication", row.ActionFinishId.HasValue);
            var db = source.Card.Db;
            var evidence = original.Evidence;
            Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, evidence.ActivationId, evidence.GrantId, ct));
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(db, evidence.ActivationId, evidence.GrantId, ct));
            queue.AssertReceived(source, 611, 612);
            Assert.Equal(new long[] { 611, 612 }, queue.OfferedReplies.Select(r => r.Dispatch.RequestId));
            Assert.Equal(2, queue.ReturnedReplies.Count);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, sourceInterceptor: stage == "publication" ? fault : null,
            receiverInterceptor: stage == "receiver" ? fault : null);
    }

    [SkippableTheory]
    [InlineData("publication")]
    [InlineData("receiver")]
    public Task ActionTransferMissingReservationReplyProvesSkipBeforeInvocation(string stage)
    {
        var loss = new MissingActionReservation(stage);
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var first = QueuedOffer(await QueuedTicketAsync(source), 621);
            loss.Attempt = first.AttemptId;
            await queue.SendAsync(first);
            var row = await WaitForActionTransferAsync(source, first.AttemptId, t => t.FinishedAt.HasValue);
            Assert.True(loss.Lost);
            Assert.True(row.Withheld);
            Assert.NotNull(row.ActionFinishId);
            Assert.Equal(stage == "receiver", row.ClaimedAt.HasValue);
            Assert.Equal(stage == "receiver", row.ActionClaimId.HasValue);
            var skipped = await WaitForTransferStageAsync(source, first.AttemptId, stage, "skipped");
            Assert.Null(skipped.InvokedAt);
            Assert.NotNull(skipped.FinishedAt);
            if (stage == "receiver")
            {
                var packet = await wire.ReadPacketAsync(ct);
                await WaitForTransferStageAsync(source, first.AttemptId, "publication", "returned");
                await AssertTransferBindingAsync(source, packet, row, "returned", "skipped");
            }
            else
                Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                    .AnyAsync(o => o.AttemptId == first.AttemptId && o.Stage == "receiver", ct));
            var evidence = first.Evidence;
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                evidence.ActivationId, evidence.GrantId, ct));
            Assert.Empty(queue.OfferedReplies);
            await ReadFreshAsync(source, queue, 622);
            var next = await wire.ReadPacketAsync(ct);
            Assert.Equal(622, next.Reply.Dispatch.RequestId);
            await WaitForActionTransferAsync(source, next.Reply.Dispatch.AttemptId, t => t.FinishedAt.HasValue);
            queue.AssertReceived(source, 621, 622);
            Assert.Equal(next.Reply.Dispatch, Assert.Single(queue.ReturnedReplies).Dispatch);
            Assert.Single(queue.OfferedReplies);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, sourceInterceptor: stage == "publication" ? loss : null,
            receiverInterceptor: stage == "receiver" ? loss : null);
    }

    private sealed class MissingActionReservation(string stage) : DbTransactionInterceptor
    {
        internal Guid Attempt { get; set; }
        internal bool Lost { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries<MemberActionOutput>()
                .Any(e => e.Entity.AttemptId == Attempt && e.Entity.Stage == stage && e.Entity.State == "pending"))
            {
                Lost = true;
                throw new IOException("Synthetic missing response after commit.");
            }
            return Task.CompletedTask;
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionTransferClosingDuringAdmissionWithholdsTheClaimedReply(bool withdraw) =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 651);
            var registration = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            var entered = NewStopSignal();
            var cancelled = NewStopSignal();
            queue.BeforeReplyAdmission = async token =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            };
            await queue.SendAsync(offer);
            var packet = await wire.ReadPacketAsync(ct);
            await entered.Task.WaitAsync(ct);
            var open = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ActionClaimId.HasValue);
            await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
            Assert.Null(open.FinishedAt);
            Assert.Empty(queue.OfferedReplies);

            // Close while the frame decision still owns this claim, before
            // any receiver reservation or writer invocation can exist.
            if (withdraw) await source.Card.Withdraw();
            await registration.CloseAsync().WaitAsync(ct);
            await cancelled.Task.WaitAsync(ct);
            await registration.Cleanup.WaitAsync(ct);
            if (withdraw)
            {
                var stop = await source.Card.Db.Set<MemberReceiverStop>().AsNoTracking()
                    .SingleAsync(r => r.ReceiverId == offer.ReceiverId, ct);
                Assert.NotNull(stop.DrainedAt);
            }
            var final = await WaitForActionTransferAsync(source, offer.AttemptId, _ => true);
            Assert.Equal(open.ActionClaimId, final.ActionClaimId);
            Assert.True(final.Withheld);
            Assert.NotNull(final.ActionFinishId);
            Assert.NotNull(final.FinishedAt);
            await AssertTransferBindingAsync(source, packet, final, "returned", receiverState: null);
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                offer.Evidence.ActivationId, offer.Evidence.GrantId, ct));
            queue.AssertReceived(source, 651);
            Assert.Empty(queue.OfferedReplies);
            Assert.Empty(queue.ReturnedReplies);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        });

    [SkippableFact]
    public Task ActionTransferMismatchedReceiptCannotTakeTheFirstClaim()
    {
        var beforeClaim = new BeforeFirstActionClaim();
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 641);
            beforeClaim.Attempt = offer.AttemptId;
            MemberReplyPacket packet;
            try
            {
                await queue.SendAsync(offer);
                packet = await wire.ReadPacketAsync(ct);
                await beforeClaim.Waiting.Task.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                var row = await WaitForActionTransferAsync(source, offer.AttemptId, _ => true);
                Assert.Null(row.ClaimedAt);
                var target = new MemberTransferTarget(row.Handle, row.ReceiverId);
                var altered = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(offer, new HttpMcpMessage(
                    new JsonObject { ["jsonrpc"] = "2.0", ["id"] = offer.RequestId, ["error"] = SourceActionError() })));
                Assert.NotEqual(row.ReplyDigest, altered.Digest());
                // Check an open reservation, when even a single incorrect claim
                // would permanently prevent the legitimate callback.
                foreach (var changed in new[]
                {
                    packet with { Reply = altered },
                    packet with { TransferId = Guid.NewGuid() },
                    packet with { SourceReservationId = Guid.NewGuid() },
                    packet with { PublicationId = Guid.NewGuid() }
                })
                {
                    var transfer = Assert.IsType<MemberActionTransfer>(MemberActionTransfer.Bind(changed, target));
                    Assert.Null(await wire.SourceStore.ClaimActionAsync(transfer, ct));
                }
                var unchanged = await WaitForActionTransferAsync(source, offer.AttemptId, _ => true);
                Assert.Null(unchanged.ActionClaimId);
                Assert.Null(unchanged.FinishedAt);
                Assert.Empty(queue.OfferedReplies);
            }
            finally { beforeClaim.Resume.TrySetResult(); }
            await queue.ReplyAsync(641, true);
            var settled = await WaitForActionTransferAsync(source, offer.AttemptId, t => t.FinishedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            queue.AssertReceived(source, 641);
            Assert.Equal(packet.Reply.Bytes, Assert.Single(queue.OfferedReplies).Bytes);
            Assert.Single(queue.ReturnedReplies);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, receiverInterceptor: beforeClaim);
    }

    private sealed class BeforeFirstActionClaim : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal TaskCompletionSource Waiting { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            if (HasAttempt(command, Attempt) &&
                command.CommandText.Contains("\"MemberTransferAttempts\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"MemberActionOutputs\"", StringComparison.Ordinal) &&
                Waiting.TrySetResult())
                await Resume.Task.WaitAsync(ct);
            return result;
        }
    }

    [SkippableFact]
    public Task ActionTransferPublicationExcludesLocalAndOrdinaryCompletion()
    {
        var gate = new ActionTransferCommitGate("publication");
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 631);
            gate.Attempt = first.AttemptId;
            MemberTransfer ordinary;
            try
            {
                await queue.SendAsync(first);
                await gate.Committed.Task.WaitAsync(ct);
                var t = await WaitForActionTransferAsync(source, first.AttemptId, _ => true);
                Assert.Null(t.ClaimedAt);
                ordinary = new MemberTransfer(t.AttemptId, new(t.Handle, t.ReceiverId), t.SessionId);
                Assert.False(await wire.SourceStore.ClaimAsync(ordinary, ct));
                Assert.False(await wire.SourceStore.FinishAsync(ordinary, MemberTransferOutcome.NotPublished, ct));
                Assert.Empty(queue.OfferedReplies);
                wire.AssertNoPacket();
            }
            finally { gate.Resume.TrySetResult(); }
            await queue.ReplyAsync(631, true);
            var packet = await wire.ReadPacketAsync(ct);
            var row = await WaitForActionTransferAsync(source, first.AttemptId, t => t.FinishedAt.HasValue);
            await WaitForTransferStageAsync(source, first.AttemptId, "publication", "returned");
            await AssertTransferBindingAsync(source, packet, row, "returned", "returned");
            // The old confirmation read must not accept a typed receipt,
            // even when all its identifiers and outcome happen to match.
            Assert.False(await wire.SourceStore.FinishAsync(ordinary, MemberTransferOutcome.Returned, ct));
            await using var scope = source.Card.WriterServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var permit = new MemberStartPermit(first, packet.SourceReservationId, ticket,
                () => !ct.IsCancellationRequested && DateTimeOffset.UtcNow < first.ExpiresAt);
            Assert.True(await store.ActionStartCurrentAsync(permit, true, ct));
            Assert.Null(await store.ReserveActionOutputAsync(permit, Guid.NewGuid(), packet.Reply.Digest(), ct));
            var db = source.Card.Db;
            Assert.Equal(2, await db.Set<MemberActionOutput>().CountAsync(o => o.AttemptId == first.AttemptId, ct));
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.AttemptId == first.AttemptId && o.Stage == "local", ct));
            queue.AssertReceived(source, 631);
            Assert.Single(queue.OfferedReplies);
            Assert.Single(queue.ReturnedReplies);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, sourceInterceptor: gate);
    }
}
