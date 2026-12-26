using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string SyntheticErrorDetail = "synthetic restricted source detail";

    private static JsonObject SourceActionError() => new()
    {
        ["code"] = -32042,
        ["message"] = "Synthetic source rejected the read.",
        ["data"] = new JsonObject { ["detail"] = SyntheticErrorDetail }
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges(bool sourceError, bool restoreWhileWaiting) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var offer = QueuedOffer(ticket, 401);
            var entered = NewStopSignal();
            var resume = NewStopSignal();
            if (sourceError) source.Transport.OverrideCallError = _ => SourceActionError();
            queue.BeforeReplyAdmission = async token =>
            {
                if (entered.TrySetResult()) await resume.Task.WaitAsync(token);
            };

            try
            {
                await queue.SendAsync(offer);
                // The actual local receiver has received a reply candidate from the
                // worker and is about to perform its durable admission check.
                await entered.Task.WaitAsync(ct);
                queue.AssertReceived(source, 401);
                await AssertStartedAsync(source, offer);
                Assert.Empty(queue.OfferedReplies);
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();

                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                if (restoreWhileWaiting)
                {
                    await source.AllowAsync();
                    var restored = await QueuedTicketAsync(source);
                    Assert.NotEqual(ticket.Revision, restored.Revision);
                    Assert.Equal(ticket.Key, restored.Key);
                    Assert.Equal(ticket.Witness, restored.Witness);
                    Assert.Equal(ticket.Selection!.Generation, restored.Selection!.Generation);
                }
                Assert.Empty(queue.OfferedReplies);
            }
            finally
            {
                resume.TrySetResult();
            }

            await queue.ReplyAsync(401, allowed: false);
            var withheld = Assert.Single(queue.OfferedReplies);
            Assert.True(withheld.IsRefusal);
            Assert.Equal(offer, withheld.Dispatch);
            Assert.DoesNotContain(SyntheticErrorDetail, withheld.Bytes.ToStringUtf8());
            Assert.Equal(withheld, Assert.Single(queue.ReturnedReplies));
            Assert.Empty(queue.DeniedReplies);

            if (!restoreWhileWaiting) await source.AllowAsync();
            source.Transport.OverrideCallError = null;
            await ReadFreshAsync(source, queue, 402);
            queue.AssertReceived(source, 401, 402);
            Assert.Equal(2, queue.OfferedReplies.Count);
            Assert.Equal(2, queue.ReturnedReplies.Count);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionOutputInvokedBeforeEditMayReturnAfterEdit(bool sourceError) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 411);
            var invoked = NewStopSignal();
            var resume = NewStopSignal();
            if (sourceError) source.Transport.OverrideCallError = _ => SourceActionError();

            queue.BeforeReplyReturn = async reply =>
            {
                Assert.Equal(offer, reply.Dispatch);
                Assert.False(reply.IsRefusal);
                invoked.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return true;
            };

            try
            {
                await queue.SendAsync(offer);
                await invoked.Task.WaitAsync(ct);
                queue.AssertReceived(source, 411);
                await AssertStartedAsync(source, offer);
                Assert.Single(queue.OfferedReplies);
                await WaitForOutputStateAsync(source, offer.AttemptId, "invoked");

                // The writer's task is still incomplete. The edit commits while
                // that task is pending, since invocation has already taken place.
                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();
            }
            finally
            {
                resume.TrySetResult();
            }

            var output = await queue.ReadReplyAsync(411, refusal: false);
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
            Assert.Equal(offer, Assert.Single(queue.ReturnedReplies).Dispatch);
            await WaitForOutputStateAsync(source, offer.AttemptId, "returned");

            queue.BeforeReplyReturn = null;
            source.Transport.OverrideCallError = null;
            await source.AllowAsync();
            await ReadFreshAsync(source, queue, 412);
            queue.AssertReceived(source, 411, 412);
            Assert.Equal(2, queue.OfferedReplies.Count);
            Assert.Equal(2, queue.ReturnedReplies.Count);
            Assert.Empty(queue.DeniedReplies);
        });

    [Theory]
    [InlineData("ordinary", false)]
    [InlineData("ordinary", true)]
    [InlineData("unbound", false)]
    [InlineData("unbound", true)]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    public Task ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(string target, bool sourceRefused) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 421);
            var second = QueuedOffer(ticket, 422);
            var registration = queue.ReplyRegistration;
            Assert.Equal(target == "missing", registration is null);
            if (target == "unbound") registration!.UnbindBackend(first.Evidence.SessionId);
            if (sourceRefused) source.Transport.OverrideCallResponseId = 423;
            await queue.SendAsync(first);
            // The second HTTP start proves that the FIFO finished handling
            // the first reply. A missing registration must never publish it.
            await queue.SendAsync(second);
            await AssertStartedAsync(source, first);
            await AssertStartedAsync(source, second);
            queue.AssertReceived(source, 421, 422);
            Assert.Empty(queue.OfferedReplies);
            Assert.Empty(queue.ReturnedReplies);
            queue.AssertNoReply();
            queue.AssertNoOrdinaryReply();
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .AnyAsync(r => r.AttemptId == first.AttemptId, source.Token));
        }, replyTarget: target);

    private static async Task RemoveOutputActionAsync(InstalledConnection source)
    {
        var card = source.Card;
        var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: source.Token);
        await SaveActionPolicyAsync(card, card.WriterServices,
            new(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []), ct: source.Token);
    }

    private static async Task WaitForOutputStateAsync(InstalledConnection source, Guid attempt, string state)
    {
        var rows = source.Card.Db.Set<MemberActionOutput>().AsNoTracking();
        while (!await rows.AnyAsync(r => r.AttemptId == attempt && r.State == state, source.Token))
            source.Token.ThrowIfCancellationRequested();
    }
}
