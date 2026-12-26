using System.Data.Common;
using System.Text.Json.Nodes;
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
    [Fact]
    public Task ActionStartLostCommitAcknowledgementNeverGrantsPermissionToSend()
    {
        var fault = new LostStartAcknowledgement();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var card = source.Card;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 371);
            fault.Attempt = dispatch.AttemptId;
            var offer = new MemberActionOffer(card.WriterServices.GetRequiredService<IServiceScopeFactory>(), dispatch);
            var calls = 0;
            await Assert.ThrowsAsync<HttpMcpToolChangedException>(() =>
                offer.StartAsync(new HttpMcpToolWitness(new object(), () => true), () => { }, () =>
                {
                    calls++;
                    return Task.FromResult(new HttpResponseMessage());
                }, source.Token));

            Assert.Equal(1, fault.Lost);
            Assert.Equal(0, calls);
            await using var db = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
            var row = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(x => x.AttemptId == dispatch.AttemptId);
            Assert.Equal("skipped", row.State);
            Assert.NotNull(row.FinishedAt);
            await queue.SendAsync(dispatch);
            await queue.ReplyAsync(371, allowed: false);
            await ReadFreshAsync(source, queue, 372);
            queue.AssertReceived(source, 372);
        }), reviewSeconds: 3600, restrictedEnrollment: true, writerInterceptor: fault);
    }

    private sealed class LostStartAcknowledgement : DbTransactionInterceptor
    {
        internal Guid Attempt { get; set; }
        internal int Lost { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Attempt != Guid.Empty && eventData.Context!.ChangeTracker.Entries<MemberActionStart>()
                .Any(e => e.Entity.AttemptId == Attempt))
            {
                Lost++;
                throw new IOException("Synthetic lost reservation acknowledgement.");
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public Task ActionStartPendingWorkerCannotInstallAReplacementOrUseRetiredEvidence() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var card = source.Card;
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 381);
            var reservation = Guid.NewGuid();
            await using var scope = card.ReaderServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var permit = Assert.IsType<MemberStartPermit>(await store.ReserveActionStartAsync(offer, reservation, ct));
            var pending = await card.Observer.BeginAsync(card.Scope, ct);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            var listing = JsonNode.Parse(InstalledListing())!["tools"]!;
            listing[0]!["description"] = "Updated release guide.";
            var rejected = await card.Observer.CompleteAsync(card.Scope, pending.Revision,
                ObserveDefinitions(listing.ToJsonString()), ct);
            Assert.Equal(MemberToolStatus.Unavailable, rejected.Status);
            Assert.Null(rejected.SnapshotDigest);
            Assert.Equal("unavailable", (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Status);
            Assert.False(await store.ActionStartCurrentAsync(permit, false, ct));
            Assert.True(await store.FinishActionStartAsync(offer, reservation, "skipped", ct));
            var fresh = await card.Observer.BeginAsync(card.Scope, ct);
            Assert.Equal(MemberToolStatus.Pending, fresh.Status);
            var installed = await card.Observer.CompleteAsync(card.Scope, fresh.Revision,
                ObserveDefinitions(listing.ToJsonString()), ct);
            Assert.Equal(MemberToolStatus.Current, installed.Status);
            Assert.NotEqual(offer.SnapshotDigest, installed.SnapshotDigest);
            queue.AssertReceived(source);
        });

    [Fact]
    public Task ActionStartExpiredReviewCannotBeRenewedByAQueuedRequest() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var card = source.Card;
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var offer = QueuedOffer(ticket, 391);
            var reservation = Guid.NewGuid();
            await using var scope = card.ReaderServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var permit = Assert.IsType<MemberStartPermit>(await store.ReserveActionStartAsync(offer, reservation, ct));
            Assert.True(permit.Current());
            card.Clock.Now = card.Clock.Now.AddHours(2);
            Assert.False(permit.Current());
            Assert.False(await store.ActionStartCurrentAsync(permit, false, ct));
            Assert.True(await store.FinishActionStartAsync(offer, reservation, "skipped", ct));
            Assert.Null(await store.ReserveActionStartAsync(QueuedOffer(ticket, 392), Guid.NewGuid(), ct));
            queue.AssertReceived(source);
        });
}
