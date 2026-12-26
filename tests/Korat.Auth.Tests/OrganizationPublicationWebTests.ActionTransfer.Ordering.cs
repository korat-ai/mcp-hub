using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData("publication")]
    [InlineData("receiver")]
    public Task ActionTransferReservationOrdersTheEditUntilItsInvocation(string stage)
    {
        var gate = new ActionTransferCommitGate(stage);
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var card = source.Card;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 551);
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            gate.Attempt = offer.AttemptId;
            try
            {
                await queue.SendAsync(offer);
                await gate.Committed.Task.WaitAsync(ct);
                var row = await WaitForTransferStageAsync(source, offer.AttemptId, stage, "pending");
                Assert.Null(row.InvokedAt);
                Assert.Null(row.FinishedAt);
                if (stage == "receiver")
                    await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");

                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoOrdinaryReply();
                Assert.True(await MemberActionStart.HasPendingForChangeAsync(card.Db, offer.Evidence.ActivationId,
                    offer.Evidence.GrantId, ct));
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct));
                Assert.False(await card.Db.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == edit.OperationId, ct));
                Assert.Equal(offer.PolicyRevision, (await ReadActionPolicyRecordAsync(card.Db, card)).Revision);
                await AssertStartedAsync(source, offer);
            }
            finally { gate.Resume.TrySetResult(); }

            var packet = await wire.ReadPacketAsync(ct);
            Assert.Equal(offer, packet.Reply.Dispatch);
            await queue.ReplyAsync(551, allowed: true);
            await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "returned");
            var settled = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            Assert.False((await SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct)).Replayed);
            AssertReaderWithheld(await source.SelectAsync());
            queue.AssertReceived(source, 551);
            Assert.Single(queue.OfferedReplies);
            Assert.Single(queue.ReturnedReplies);
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, sourceInterceptor: stage == "publication" ? gate : null,
            receiverInterceptor: stage == "receiver" ? gate : null);
    }

    private sealed class ActionTransferCommitGate(string stage) : DbTransactionInterceptor
    {
        internal Guid Attempt { get; set; }
        internal TaskCompletionSource Committed { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken ct = default)
        {
            if (Attempt == Guid.Empty || eventData.Context is not { } db ||
                !db.ChangeTracker.Entries<MemberActionOutput>().Any(e => e.Entity.AttemptId == Attempt &&
                    e.Entity.Stage == stage && e.Entity.State == "pending") || !Committed.TrySetResult())
                return;
            await Resume.Task.WaitAsync(ct);
        }
    }
    [SkippableFact]
    public Task ActionTransferEarlyReceiptWaitsForPublicationInvocation()
    {
        var sourceProgress = new EarlyReceiptSourceGate();
        var receiverRead = new EarlyReceiptReceiverProbe();
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 581);
            sourceProgress.Attempt = receiverRead.Attempt = offer.AttemptId;
            Korat.Cloud.Gateways.MemberReplyPacket packet;
            try
            {
                await queue.SendAsync(offer);
                await sourceProgress.Entered.Task.WaitAsync(ct);
                packet = await wire.ReadPacketAsync(ct);
                Assert.Equal(offer, packet.Reply.Dispatch);
                // Observe the subscriber's actual PostgreSQL read, while the
                // corresponding invocation UPDATE is stopped before execution.
                await receiverRead.Read.Task.WaitAsync(ct);
                await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "pending");
                var attempt = await WaitForActionTransferAsync(source, offer.AttemptId, _ => true);
                Assert.Null(attempt.ClaimedAt);
                Assert.Null(attempt.ActionClaimId);
                Assert.Null(attempt.FinishedAt);
                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoOrdinaryReply();
            }
            finally { sourceProgress.Resume.TrySetResult(); }
            await queue.ReplyAsync(581, allowed: true);
            await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "returned");
            var settled = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            Assert.Equal(offer, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Equal(offer, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertReceived(source, 581);
            queue.AssertNoOrdinaryReply();
        }, sourceInterceptor: sourceProgress, receiverInterceptor: receiverRead);
    }

    private static bool HasAttempt(DbCommand command, Guid attempt) => attempt != Guid.Empty &&
        command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid value && value == attempt);

    private sealed class EarlyReceiptSourceGate : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal TaskCompletionSource Entered { get; } = NewStopSignal();
        internal TaskCompletionSource Resume { get; } = NewStopSignal();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (HasAttempt(command, Attempt) &&
                command.CommandText.StartsWith("UPDATE \"MemberActionOutputs\" SET \"State\"", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Any(p => p.Value is string state && state == "invoked") &&
                Entered.TrySetResult())
                await Resume.Task.WaitAsync(ct);
            return result;
        }
    }

    private sealed class EarlyReceiptReceiverProbe : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal TaskCompletionSource Read { get; } = NewStopSignal();

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (HasAttempt(command, Attempt) &&
                command.CommandText.Contains("\"MemberTransferAttempts\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"MemberActionOutputs\"", StringComparison.Ordinal))
                Read.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

}
