using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task QueuedActionRestoringTheSameNameCannotReviveAnOldReadOrItsReply() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            // The public employee dispatcher still cannot offer any restricted call.
            var offers = new EmployeeCatalogOffers(source);
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            offers.AssertNone();

            var card = source.Card;
            var original = await QueuedTicketAsync(source);
            var first = QueuedOffer(original, 101);
            var second = QueuedOffer(original, 102);
            Assert.NotEqual(first.AttemptId, second.AttemptId);
            await queue.WhileHeldAsync(source, first, async () =>
            {
                await queue.SendAsync(second);
                var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: source.Token);
                Assert.Equal(original.Revision, review.Basis.PolicyRevision);
                var denied = await SaveActionPolicyAsync(card, card.WriterServices,
                    new(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []), ct: source.Token);
                Assert.NotEqual(original.Revision, denied.Revision);
                AssertReaderWithheld(await source.SelectAsync());
                await source.AllowAsync();
                var restored = await QueuedTicketAsync(source);
                Assert.NotEqual(original.Revision, restored.Revision);
                Assert.NotEqual(denied.Revision, restored.Revision);
                Assert.Equal(original.Key, restored.Key);
                Assert.Equal(original.Witness, restored.Witness);
                Assert.Equal(original.Selection!.Generation, restored.Selection!.Generation);
            });

            await queue.ReplyAsync(101, allowed: false);
            await queue.ReplyAsync(102, allowed: false);
            await ReadFreshAsync(source, queue, 103);
            queue.AssertReceived(source, 101, 103);
            await AssertNeverStartedAsync(source, second);
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("observation")]
    [InlineData("notification")]
    [InlineData("generation")]
    public Task QueuedActionRechecksAfterWaitingAndAllowsAFreshRead(string changed) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var original = await QueuedTicketAsync(source);
            var second = QueuedOffer(original, 102);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            await queue.WhileHeldAsync(source, QueuedOffer(original, 101), async () =>
            {
                await queue.SendAsync(second, caller.Token);
                if (changed == "cancel") caller.Cancel();
                else if (changed == "observation")
                {
                    // Lose only the durable observation. The local worker stamp
                    // remains valid and cannot substitute for the database read.
                    var card = source.Card;
                    await card.Observer.InvalidateAsync(card.Scope, card.Reads.Key.Revision, source.Token);
                    Assert.Equal("unavailable", (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Status);
                    Assert.Equal(card.Reads.Stamp, await source.Backend.ReadWorkerStamp!(source.Token));
                }
                else
                {
                    var listing = JsonNode.Parse(InstalledListing())!;
                    listing["tools"]![0]!["description"] = "Updated release guide.";
                    source.Listing = _ => listing.ToJsonString();
                    if (changed == "notification") await source.NotifyAsync();
                    else
                    {
                        // The observer replaces the definition before the worker
                        // has heard any change on this notification stream.
                        var card = source.Card;
                        var pending = await card.Observer.BeginAsync(card.Scope, source.Token);
                        Assert.Equal(MemberToolStatus.Pending, pending.Status);
                        var reading = await card.Observer.CompleteAsync(card.Scope, pending.Revision,
                            ObserveDefinitions(listing["tools"]!.ToJsonString()), source.Token);
                        Assert.Equal(MemberToolStatus.Current, reading.Status);
                        Assert.NotEqual(original.Selection!.Generation, reading.Snapshot!.GenerationOf(original.Name));
                        Assert.Equal(card.Reads.Stamp, await source.Backend.ReadWorkerStamp!(source.Token));
                    }
                    Assert.Null(source.Live.ReadLocal(original.Key!));
                }
            });
            await queue.ReplyAsync(101, allowed: changed == "cancel");
            await queue.ReplyAsync(102, allowed: false);
            if (changed != "cancel")
            {
                await source.RefreshAsync();
                AssertReaderWithheld(await source.SelectAsync());
                await source.AllowAsync();
                var refreshed = await QueuedTicketAsync(source);
                Assert.NotEqual(original.Selection!.Generation, refreshed.Selection!.Generation);
            }
            await ReadFreshAsync(source, queue, 103);
            queue.AssertReceived(source, 101, 103);
            await AssertNeverStartedAsync(source, second);
        });

    [Fact]
    public Task QueuedActionLostHttpReplyCannotReplayTheAttemptOrReuseItsBackendId() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 101);
            queue.LoseResponse = 101;
            await queue.SendAsync(first);
            await queue.ReplyAsync(101, allowed: false);
            await AssertStartedAsync(source, first);
            queue.LoseResponse = null;

            await queue.SendAsync(first);
            await queue.ReplyAsync(101, allowed: false);
            var duplicate = QueuedOffer(ticket, 101);
            Assert.NotEqual(first.AttemptId, duplicate.AttemptId);
            await queue.SendAsync(duplicate);
            await queue.ReplyAsync(101, allowed: false);
            await ReadFreshAsync(source, queue, 102);
            queue.AssertReceived(source, 101, 102);
        });

    [Fact]
    public Task QueuedActionWorkerStopDrainsTheQueueWithoutStartingItOnReconnect() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var second = QueuedOffer(ticket, 102);
            await queue.WhileHeldAsync(source, QueuedOffer(ticket, 101), async () =>
            {
                await queue.SendAsync(second);
                await source.CloseForIdleAsync();
            });
            await AssertNeverStartedAsync(source, second);
            Assert.Contains(await queue.ForwardAsync(second),
                new[] { FrameForwardOutcome.GrantUnavailable, FrameForwardOutcome.DeliveryUnknown });
            await WithQueuedConnectionAsync(source.Card, async (replacement, reopened) =>
            {
                Assert.Equal(ticket.Admission.Pin, replacement.Admission.Pin);
                Assert.NotEqual(ticket.Admission.SessionId, replacement.Admission.SessionId);
                Assert.NotEqual(ticket.Admission.ReceiverId, replacement.Admission.ReceiverId);
                Assert.Equal(FrameForwardOutcome.GrantUnavailable, await reopened.ForwardAsync(second));
                await ReadFreshAsync(replacement, reopened, 103);
                reopened.AssertReceived(replacement, 103);
            });
            queue.AssertReceived(source, 101);
        });

    private static async Task ReadFreshAsync(InstalledConnection source, QueuedReads queue, int id)
    {
        var fresh = QueuedOffer(await QueuedTicketAsync(source), id);
        await queue.SendAsync(fresh);
        await queue.ReplyAsync(id, allowed: true);
        await AssertStartedAsync(source, fresh);
    }

    private static async Task AssertNeverStartedAsync(InstalledConnection source, MemberActionDispatch dispatch)
    {
        var rows = await source.Card.Db.Set<MemberActionStart>().AsNoTracking()
            .Where(r => r.AttemptId == dispatch.AttemptId ||
                (r.SessionId == dispatch.Evidence.SessionId && r.RequestId == dispatch.RequestId))
            .ToArrayAsync(source.Token);
        Assert.All(rows, row => Assert.Equal("skipped", row.State));
    }
}
