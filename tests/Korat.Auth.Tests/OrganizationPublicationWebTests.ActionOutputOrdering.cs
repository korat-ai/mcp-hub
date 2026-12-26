using System.Data.Common;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("unchanged")]
    [InlineData("unbound")]
    [InlineData("observation")]
    [InlineData("lost-commit")]
    public Task ActionOutputReservationHoldsEditOnlyUntilInvocation(string change)
    {
        var gate = new OutputCommitPause();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var card = source.Card;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 431);
            var receiver = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(queue.ReplyRegistration);
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            gate.Attempt = offer.AttemptId;
            gate.LoseAcknowledgement = change == "lost-commit";
            await using var observer = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var rows = observer.Set<MemberActionOutput>().AsNoTracking().Where(r => r.AttemptId == offer.AttemptId);
            try
            {
                await queue.SendAsync(offer);
                await gate.Committed.Task.WaitAsync(ct);
                var row = await rows.SingleAsync(ct);
                Assert.Equal("pending", row.State);
                Assert.Null(row.InvokedAt);
                Assert.Null(row.FinishedAt);
                Assert.Empty(queue.OfferedReplies);
                queue.AssertReceived(source, 431);
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct));
                Assert.False(await observer.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == edit.OperationId, ct));
                Assert.Equal(offer.PolicyRevision, (await ReadActionPolicyRecordAsync(observer, card)).Revision);

                if (change == "unbound") receiver.UnbindBackend(offer.Evidence.SessionId);
                if (change == "observation")
                    await card.Observer.InvalidateAsync(card.Scope, card.Reads.Key.Revision, ct);
            }
            finally { gate.Resume.TrySetResult(); }

            var delivered = change == "unchanged";
            await WaitForOutputStateAsync(source, offer.AttemptId, delivered ? "returned" : "skipped");
            var terminal = await rows.SingleAsync(ct);
            Assert.Equal(delivered, terminal.InvokedAt.HasValue);
            Assert.NotNull(terminal.FinishedAt);
            if (change == "unbound")
            {
                // The original backend is no longer a target, even for a refusal.
                // A new FIFO item proves the previous worker decision is complete.
                await queue.SendAsync(QueuedOffer(await QueuedTicketAsync(source), 432));
                Assert.Empty(queue.OfferedReplies);
                queue.AssertReceived(source, 431, 432);
                queue.AssertNoOrdinaryReply();
                return;
            }

            await queue.ReplyAsync(431, allowed: delivered);
            var output = Assert.Single(queue.OfferedReplies);
            Assert.Equal(offer, output.Dispatch);
            Assert.Equal(delivered, terminal.Digest == output.Digest());
            if (change != "observation")
                Assert.False((await SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct)).Replayed);
            queue.AssertReceived(source, 431);
        }), pause: gate, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    private sealed class OutputCommitPause : DbTransactionInterceptor
    {
        internal Guid Attempt { get; set; }
        internal bool LoseAcknowledgement { get; set; }
        internal TaskCompletionSource Committed { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Attempt == Guid.Empty || eventData.Context is not { } db ||
                !db.ChangeTracker.Entries<MemberActionOutput>().Any(e => e.Entity.AttemptId == Attempt) ||
                !Committed.TrySetResult()) return;
            await Resume.Task.WaitAsync(cancellationToken);
            if (LoseAcknowledgement) throw new IOException("Synthetic output reservation acknowledgement lost.");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionOutputExactRetryCannotRepeatAResultOrFailedRefusal(bool refusal) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var offer = QueuedOffer(await QueuedTicketAsync(source), 439);
            if (refusal)
            {
                source.Transport.OverrideCallResponseId = 440;
                queue.BeforeReplyReturn = reply => reply.Dispatch == offer
                    ? throw new IOException("Synthetic interrupted refusal.")
                    : Task.FromResult(true);
            }
            await queue.SendAsync(offer);
            if (!refusal) await queue.ReplyAsync(439, allowed: true);
            await queue.SendAsync(offer);
            // The duplicate has left the FIFO. It can neither reissue the read
            // nor enter the callback, regardless of the original disposition.
            source.Transport.OverrideCallResponseId = null;
            await ReadFreshAsync(source, queue, 440);
            var first = Assert.Single(queue.OfferedReplies, r => r.Dispatch == offer);
            Assert.Equal(refusal, first.IsRefusal);
            Assert.Equal(2, queue.OfferedReplies.Count);
            Assert.Equal(refusal ? 1 : 2, queue.ReturnedReplies.Count);
            queue.AssertReceived(source, 439, 440);
            queue.AssertNoOrdinaryReply();
        });

    [Theory]
    [InlineData("throw")]
    [InlineData("fault")]
    [InlineData("decline")]
    public Task ActionOutputNoRetryAfterUncertainOrDeclinedCallback(string outcome) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var offer = QueuedOffer(await QueuedTicketAsync(source), 441);
            queue.BeforeReplyReturn = reply => reply.Dispatch != offer ? Task.FromResult(true) : outcome switch
            {
                "throw" => throw new IOException("Synthetic synchronous write failure."),
                "fault" => Task.FromException<bool>(new IOException("Synthetic interrupted write.")),
                _ => Task.FromResult(false)
            };
            await queue.SendAsync(offer);
            await queue.SendAsync(offer); // Exact retry must not produce a replacement refusal.
            await ReadFreshAsync(source, queue, 442);
            await WaitForOutputStateAsync(source, queue.OfferedReplies.Last().Dispatch.AttemptId, "returned");
            queue.AssertReceived(source, 441, 442);
            Assert.Equal(new long[] { 441, 442 }, queue.OfferedReplies.Select(r => r.Dispatch.RequestId));
            var only = Assert.Single(queue.OfferedReplies, r => r.Dispatch.AttemptId == offer.AttemptId);
            Assert.False(only.IsRefusal);
            Assert.Equal(442, Assert.Single(queue.ReturnedReplies).Dispatch.RequestId);
            Assert.Equal(outcome == "decline" ? 1 : 0, queue.DeniedReplies.Count);
            queue.AssertNoOrdinaryReply();
            var db = source.Card.Db;
            var row = await db.Set<MemberActionOutput>().AsNoTracking().SingleAsync(r => r.AttemptId == offer.AttemptId);
            Assert.Equal(outcome switch { "throw" => "uncertain", "fault" => "invoked", _ => "returned" }, row.State);
            var id = offer.Evidence.ActivationId;
            var grant = offer.Evidence.GrantId;
            Assert.False(await MemberActionStart.HasPendingForChangeAsync(db, id, grant, source.Token));
            Assert.Equal(outcome != "decline",
                await MemberActionStart.HasOutstandingForRemovalAsync(db, id, grant, source.Token));
            await RemoveOutputActionAsync(source);
        });
}
