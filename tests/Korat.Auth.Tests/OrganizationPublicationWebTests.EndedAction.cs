using Korat.Cloud.Gateways;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpWithdrawnActionStillClosesItsEndedOriginalSession() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var offer = QueuedOffer(await QueuedTicketAsync(source), 399);
            var execution = Assert.IsType<HttpMcpProxyGrain.ConsumerExecution>(queue.Proxy.ObserveExecution(
                new(offer.Evidence.SessionId), new(offer.Evidence.ConnectionId)));
            Assert.Equal(offer.Evidence.Worker.ExecutionId, execution.ExecutionId);
            var notifications = Assert.IsAssignableFrom<Task>(queue.NotificationRead);
            var entered = NewStopSignal();
            var cancelled = NewStopSignal();
            var release = NewStopSignal();
            source.Transport.EndOnToolCall = true;
            queue.HoldResponse = async (id, token) =>
            {
                if (id != offer.RequestId) return;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                // The server may still return its 404 after the app withdraws the call.
                await release.Task.WaitAsync(ct);
                Assert.True(token.IsCancellationRequested);
            };

            try
            {
                await queue.SendAsync(offer);
                await entered.Task.WaitAsync(ct);
                await AssertStartedAsync(source, offer);
                await queue.CancelAsync(offer, ct);
                await cancelled.Task.WaitAsync(ct);
                Assert.False(execution.Stopped.IsCompleted);
                Assert.False(notifications.IsCompleted);
                queue.AssertReceived(source, 399);
                queue.AssertNoOrdinaryReply();
                Assert.Empty(queue.OfferedReplies);
            }
            finally { release.TrySetResult(); }

            // The original worker must retire without another queued request.
            await source.ExpectWorkerClosedAsync("upstream_session_ended");
            await execution.Stopped.WaitAsync(ct);
            await notifications.WaitAsync(ct);
            Assert.Null(queue.Proxy.ObserveExecution(execution.SessionId, execution.ConnectionId));
            queue.AssertReceived(source, 399);
            queue.AssertNoOrdinaryReply();
            queue.AssertNoReply();
            Assert.Empty(queue.OfferedReplies);
            Assert.Empty(queue.ReturnedReplies);
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .AnyAsync(row => row.AttemptId == offer.AttemptId, ct));
        });
}
