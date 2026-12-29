using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData("publication")]
    [InlineData("receiver")]
    public Task ActionTransferWaitsForNeighborWithoutRepeatingDelivery(string stage)
    {
        var busy = new ActionBusyRead();
        return WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 591);
            var neighbor = QueuedOffer(await QueuedTicketAsync(source), 592);
            var reservation = Guid.NewGuid();
            var reached = NewStopSignal();
            var resume = NewStopSignal();
            if (stage == "publication")
                queue.HoldResponse = (_, token) => HoldAsync(token);
            else
                queue.BeforeReplyAdmission = HoldAsync;

            Task HoldAsync(CancellationToken token)
            {
                reached.TrySetResult();
                return resume.Task.WaitAsync(token);
            }

            await using var scope = source.Card.WriterServices.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            try
            {
                await queue.SendAsync(offer);
                await reached.Task.WaitAsync(ct);
                await AssertStartedAsync(source, offer);
                if (stage == "receiver")
                {
                    await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
                    var claimed = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.ClaimedAt.HasValue);
                    Assert.NotNull(claimed.ActionClaimId);
                    Assert.Null(claimed.FinishedAt);
                }
                else wire.AssertNoPacket();

                // A different action on the same grant holds admission when
                // the original reply attempts its next remote delivery step.
                Assert.IsType<MemberStartPermit>(await store.ReserveActionStartAsync(neighbor, reservation, ct));
                busy.Arm();
                resume.TrySetResult();
                await busy.OutsideTransaction.Task.WaitAsync(ct);
                Assert.False(await source.Card.Db.Set<MemberActionOutput>().AnyAsync(
                    row => row.AttemptId == offer.AttemptId && row.Stage == stage, ct));
                if (stage == "publication") wire.AssertNoPacket();
                Assert.Empty(queue.OfferedReplies);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertNoReply();
                Assert.True(await store.FinishActionStartAsync(neighbor, reservation, "skipped", ct));
            }
            finally
            {
                resume.TrySetResult();
                busy.Resume.TrySetResult();
            }

            var packet = await wire.ReadPacketAsync(ct);
            Assert.Equal(offer, packet.Reply.Dispatch);
            AssertTransferReply(packet.Reply, sourceError: false);
            await queue.ReplyAsync(591, allowed: true);
            var settled = await WaitForActionTransferAsync(source, offer.AttemptId, r => r.FinishedAt.HasValue);
            Assert.False(settled.Withheld);
            await WaitForTransferStageAsync(source, offer.AttemptId, "publication", "returned");
            await WaitForTransferStageAsync(source, offer.AttemptId, "receiver", "returned");
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            Assert.Equal(offer, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Equal(offer, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertReceived(source, 591);
            queue.AssertNoReply();
            queue.AssertNoOrdinaryReply();
            wire.AssertNoPacket();
        }, sourceInterceptor: stage == "publication" ? busy : null,
            receiverInterceptor: stage == "receiver" ? busy : null);
    }
}
