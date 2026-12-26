using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionStartWithholdsAReplyToAnotherRequestWithoutClosingTheService() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            source.Transport.OverrideCallResponseId = 399;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 398);
            await queue.SendAsync(offer);
            await queue.ReplyAsync(398, allowed: false);
            await AssertStartedAsync(source, offer);
            source.Transport.OverrideCallResponseId = null;
            await ReadFreshAsync(source, queue, 399);
            queue.AssertReceived(source, 398, 399);
        });

    [Fact]
    public Task ActionStartUnresolvedAttemptBlocksOnlyAConflictingEditWithoutWritingAReceipt() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var card = source.Card;
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var offer = QueuedOffer(ticket, 331);
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var change = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var reservation = Guid.NewGuid();
            await using var scope = card.ReaderServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var permit = Assert.IsType<MemberStartPermit>(await store.ReserveActionStartAsync(offer, reservation, ct));
            Assert.True(await store.ActionStartCurrentAsync(permit, false, ct));
            Assert.False(await store.ActionStartCurrentAsync(permit, true, ct));
            Assert.Null(await store.ReserveActionStartAsync(QueuedOffer(ticket, 332), Guid.NewGuid(), ct));
            Assert.False(await store.FinishActionStartAsync(offer, Guid.NewGuid(), "skipped", ct));
            Assert.False(await store.FinishActionStartAsync(offer with { RequestId = 333 }, reservation, "started", ct));

            await using var witness = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var previous = await ReadActionPolicyRecordAsync(witness, card);
            var audits = await ActionPolicyAuditsAsync(witness);
            await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                () => SaveActionPolicyAsync(card, card.WriterServices, change, ct: ct));
            Assert.Equivalent(previous, await ReadActionPolicyRecordAsync(witness, card), strict: true);
            Assert.False(await witness.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == change.OperationId, ct));
            Assert.Equal(audits.Select(x => x.Seq), (await ActionPolicyAuditsAsync(witness)).Select(x => x.Seq));

            // A lost acknowledgement can confirm the identical disposition only.
            Assert.True(await store.FinishActionStartAsync(offer, reservation, "skipped", ct));
            Assert.True(await store.FinishActionStartAsync(offer, reservation, "skipped", ct));
            Assert.False(await store.FinishActionStartAsync(offer, reservation, "started", ct));
            Assert.False(await store.ActionStartCurrentAsync(permit, false, ct));
            Assert.Null(await store.ReserveActionStartAsync(offer, Guid.NewGuid(), ct));
            Assert.Null(await store.ReserveActionStartAsync(QueuedOffer(ticket, 331), Guid.NewGuid(), ct));
            var saved = await SaveActionPolicyAsync(card, card.WriterServices, change, ct: ct);
            Assert.False(saved.Replayed);
            Assert.NotEqual(ticket.Revision, saved.Revision);
            Assert.Null(await store.ReserveActionStartAsync(QueuedOffer(ticket, 334), Guid.NewGuid(), ct));
            queue.AssertReceived(source);
        });

    [Fact]
    public Task ActionStartCannotSubstituteDecisionOrObservationWhileKeepingAValidWorker() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var original = QueuedOffer(ticket, 341);
            var other = new string('B', 64);
            foreach (var variation in new[]
            {
                original with { PolicyRevision = Guid.NewGuid() }, original with { Generation = Guid.NewGuid() },
                original with { ReceiverId = Guid.NewGuid() }, original with { ObserverId = Guid.NewGuid() },
                original with { ObservationRevision = Guid.NewGuid() }, original with { SnapshotId = Guid.NewGuid() },
                original with { AdmissionDigest = other }, original with { SnapshotDigest = other }
            })
            {
                // Each variant must reach validation independently. Reusing
                // the previous attempt would exercise only duplicate handling.
                var changed = variation with { AttemptId = Guid.NewGuid() };
                await queue.SendAsync(changed);
                // Even a generic refusal belongs to the original receiver.
                // The next item on this FIFO is the barrier for the missing reply.
                if (changed.ReceiverId == original.ReceiverId)
                {
                    await queue.ReplyAsync(341, allowed: false);
                    Assert.Equal(changed, queue.ReturnedReplies.Last().Dispatch);
                }
                await AssertNeverStartedAsync(source, changed);
            }
            queue.AssertReceived(source);
            await queue.SendAsync(original);
            await queue.ReplyAsync(341, allowed: true);
            Assert.Equal(8, queue.OfferedReplies.Count);
            Assert.All(queue.OfferedReplies, r => Assert.Equal(original.ReceiverId, r.Dispatch.ReceiverId));
            queue.AssertNoOrdinaryReply();
            queue.AssertReceived(source, 341);
        });

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public Task ActionStartDatabaseInterruptionNeverConfirmsOrReplaysTheCall(string phase) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var card = source.Card;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 351);
            await using var db = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            // A deferred error occurs at the transaction boundary, after validation.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION interrupt_member_start() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'Synthetic start interruption' USING ERRCODE = '23514';
                END; $$;
                """);
            await db.Database.ExecuteSqlRawAsync(phase == "before" ? """
                CREATE CONSTRAINT TRIGGER interrupt_member_start AFTER INSERT ON "MemberActionStarts"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION interrupt_member_start();
                """ : """
                CREATE CONSTRAINT TRIGGER interrupt_member_start AFTER UPDATE ON "MemberActionStarts"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION interrupt_member_start();
                """);
            try
            {
                await queue.SendAsync(offer);
                await queue.ReplyAsync(351, allowed: false);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("DROP FUNCTION interrupt_member_start() CASCADE");
            }
            if (phase == "before")
            {
                await AssertNeverStartedAsync(source, offer);
                queue.AssertReceived(source);
                await ReadFreshAsync(source, queue, 352);
                queue.AssertReceived(source, 352);
                return;
            }

            // Simulated worker loss. A new worker cannot infer whether the
            // sender ran, even after the database begins accepting writes.
            var row = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(x => x.AttemptId == offer.AttemptId);
            Assert.Equal("pending", row.State);
            Assert.Null(row.FinishedAt);
            await queue.SendAsync(offer);
            var later = QueuedOffer(await QueuedTicketAsync(source), 353);
            await queue.SendAsync(later);
            await queue.ReplyAsync(353, allowed: false);
            Assert.Equal(new[] { offer.AttemptId, later.AttemptId }, queue.OfferedReplies.Select(r => r.Dispatch.AttemptId));
            await AssertNeverStartedAsync(source, later);
            queue.AssertReceived(source, 351);
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("stale")]
    [InlineData("throw")]
    public Task ActionStartFinalGateDistinguishesSkipFromUncertainInvocation(string reason) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var card = source.Card;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 361);
            var scopes = card.ReaderServices.GetRequiredService<IServiceScopeFactory>();
            var offer = new MemberActionOffer(scopes, dispatch);
            using var local = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var witness = new HttpMcpToolWitness(new object(), () => reason != "stale");
            var invoked = 0;
            Task<HttpResponseMessage> Send()
            {
                invoked++;
                throw new HttpRequestException("Synthetic synchronous send failure.");
            }
            Task<HttpResponseMessage> Invoke() => offer.StartAsync(witness, () =>
            {
                if (reason == "cancel") local.Cancel();
            }, Send, local.Token);
            if (reason == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Invoke);
            else await Assert.ThrowsAsync<HttpMcpToolChangedException>(Invoke);
            await Assert.ThrowsAsync<HttpMcpToolChangedException>(Invoke);
            Assert.False(await offer.CanReturnAsync(source.Token));
            var row = await card.Db.Set<MemberActionStart>().AsNoTracking().SingleAsync(x => x.AttemptId == dispatch.AttemptId);
            Assert.Equal(reason == "throw" ? "uncertain" : "skipped", row.State);
            Assert.NotNull(row.FinishedAt);
            Assert.Equal(reason == "throw" ? 1 : 0, invoked);
            await queue.SendAsync(dispatch);
            await queue.ReplyAsync(361, allowed: false);
            queue.AssertReceived(source);
            await ReadFreshAsync(source, queue, 362);
            queue.AssertReceived(source, 362);
        });
}
