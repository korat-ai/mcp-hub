using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionWaiterCancelsOnlyTheQueuedOrAlreadyRunningRead(bool cancelRunning) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            var ct = source.Token;
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queued = NewStopSignal();
            var cancelledAtSource = NewStopSignal();
            var resume = NewStopSignal();
            var starts = new ConcurrentQueue<MemberActionDispatch>();
            queue.Boundary.Enqueued = d =>
            {
                starts.Enqueue(d);
                if (starts.Count == 2) queued.TrySetResult();
            };
            queue.HoldResponse = async (_, token) =>
            {
                if (!entered.TrySetResult(token)) return;
                try { await resume.Task.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelledAtSource.TrySetResult();
                    throw;
                }
            };
            var first = source.Grain.DispatchSelectedActionAsync(WaiterRequest("running"), cancelRunning ? caller.Token : ct);
            var sourceToken = await entered.Task.WaitAsync(ct);
            var second = source.Grain.DispatchSelectedActionAsync(WaiterRequest("queued"), cancelRunning ? ct : caller.Token);
            try
            {
                await queued.Task.WaitAsync(ct);
                Assert.Equal(2, starts.Count);
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    (cancelRunning ? first : second).WaitAsync(ct));
                Assert.False(ct.IsCancellationRequested);
                // The worker acknowledges the command before CancelAsync has
                // necessarily signalled the linked HTTP token. Keep the source
                // paused until the handler itself observes cancellation.
                if (cancelRunning) await cancelledAtSource.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(cancelRunning, sourceToken.IsCancellationRequested);
            }
            finally { resume.TrySetResult(); }

            var pair = starts.ToArray();
            var cancelled = pair[cancelRunning ? 0 : 1];
            var kept = pair[cancelRunning ? 1 : 0];
            var result = Assert.IsType<MemberActionResult>(await (cancelRunning ? second : first).WaitAsync(ct));
            Assert.Equal(kept, result.Source.Dispatch);
            Assert.Equal(cancelRunning ? "\"queued\"" : "\"running\"", result.ClientIdJson);
            await queue.ReadReplyAsync((int)kept.RequestId, false);
            AssertRunbookResult(JsonNode.Parse(result.Bytes.Span)!["result"]);
            Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(MemberActionReply.Refused(cancelled))));
            var fresh = await ReadThroughSpaceAsync(source, queue, "running");
            Assert.NotEqual(cancelled.AttemptId, fresh.Source.Dispatch.AttemptId);
            if (cancelRunning)
            {
                await AssertStartedAsync(source, cancelled);
                queue.AssertReceived(source, (int)cancelled.RequestId, (int)kept.RequestId, (int)fresh.Source.Dispatch.RequestId);
            }
            else
            {
                await AssertNeverStartedAsync(source, cancelled);
                queue.AssertReceived(source, (int)kept.RequestId, (int)fresh.Source.Dispatch.RequestId);
            }
            Assert.Equal(cancelRunning, cancelledAtSource.Task.IsCompletedSuccessfully);
            Assert.DoesNotContain(queue.OfferedReplies, r => r.Dispatch == cancelled);
            Assert.True(source.Backend.IsAlive);
        });

    [Fact]
    public Task ActionWaiterCancellationDuringSelectionDoesNotInvalidateItsOpening() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var entered = NewStopSignal();
            var release = NewStopSignal();
            source.BeforeStampReturn = async token =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            };
            try
            {
                var pending = source.Grain.DispatchSelectedActionAsync(ReadRunbook, caller.Token);
                await entered.Task.WaitAsync(ct);
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(ct));
                Assert.False(ct.IsCancellationRequested);
                queue.AssertReceived(source);
            }
            finally { release.TrySetResult(); source.BeforeStampReturn = null; }
            ConnectActionReceiver(source, queue);
            var next = await ReadThroughSpaceAsync(source, queue, 2);
            queue.AssertReceived(source, (int)next.Source.Dispatch.RequestId);
        });

    [Fact]
    public Task ActionWaiterLosingTheOriginalWorkerStampCannotAdmitAnOldReply() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var reached = new TaskCompletionSource<MemberActionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = NewStopSignal();
            queue.BeforeReplyReturn = async reply =>
            {
                reached.TrySetResult(reply);
                await resume.Task.WaitAsync(ct);
                return await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
            };
            var active = source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct);
            MemberActionReply old;
            Task<Func<Task>> notice;
            try
            {
                old = await reached.Task.WaitAsync(ct);
                await WaitForOutputStateAsync(source, old.Dispatch.AttemptId, "invoked");
                // The aggregated catalog has not seen this notification yet.
                // The notification shares the push gate with the held callback.
                // Its worker version changes before the notification can be sent.
                notice = source.HoldNotificationAsync();
                while (await source.Backend.ReadWorkerStamp!(ct) == old.Dispatch.Evidence.Worker)
                    await Task.Delay(10, ct);
                Assert.False(notice.IsCompleted);
                Assert.NotNull(source.Live.ReadLocal(source.Card.Reads.Key));
            }
            finally { resume.TrySetResult(); }
            Assert.Null(await active.WaitAsync(ct));
            await WaitForOutputStateAsync(source, old.Dispatch.AttemptId, "returned");
            Assert.Equal(old.Dispatch, Assert.Single(queue.DeniedReplies).Dispatch);
            await (await notice.WaitAsync(ct))();
            await source.RefreshAsync();
            Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(old)));
            var next = await ReadThroughSpaceAsync(source, queue, 2);
            Assert.NotEqual(old.Dispatch.Evidence.Worker.ChangeVersion, next.Source.Dispatch.Evidence.Worker.ChangeVersion);
            queue.AssertReceived(source, (int)old.Dispatch.RequestId, (int)next.Source.Dispatch.RequestId);
        });

    [Fact]
    public Task ActionWaiterCloseRetiresTheOldCallBeforeAReplacementCanRead() =>
        WithEmployeeListStatusAsync(async seed =>
        {
            MemberActionReply? prior = null;
            await WithQueuedConnectionAsync(seed, async (source, queue) =>
            {
                var ct = source.Token;
                var waiting = new TaskCompletionSource<MemberActionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = NewStopSignal();
                queue.BeforeReplyReturn = async reply =>
                {
                    waiting.TrySetResult(reply);
                    await release.Task.WaitAsync(ct);
                    return await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
                };
                try
                {
                    var request = source.Grain.DispatchSelectedActionAsync(WaiterRequest("reused"), ct);
                    prior = await waiting.Task.WaitAsync(ct);
                    await WaitForOutputStateAsync(source, prior.Dispatch.AttemptId, "invoked");
                    await source.Grain.OnDeliveryAsync(source.Backend.SessionId, [], 0, "Completed").WaitAsync(ct);
                    Assert.False(source.Backend.IsAlive);
                    Assert.Null(await request.WaitAsync(ct));
                    Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(prior)));
                }
                finally { release.TrySetResult(); }
                await WaitForOutputStateAsync(source, prior!.Dispatch.AttemptId, "returned");
                Assert.Equal(prior.Dispatch, Assert.Single(queue.DeniedReplies).Dispatch);
                queue.AssertReceived(source, (int)prior.Dispatch.RequestId);
            });
            await WithQueuedConnectionAsync(seed, async (next, queue) =>
            {
                queue.BeforeReplyReturn = async reply =>
                {
                    Assert.False(await next.Grain.ReceiveActionAsync(MemberActionReceipt.From(prior!)));
                    return await next.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
                };
                var fresh = await ReadThroughSpaceAsync(next, queue, "reused");
                Assert.NotEqual(prior!.Dispatch.Evidence.SessionId, fresh.Source.Dispatch.Evidence.SessionId);
                Assert.NotEqual(prior.Dispatch.ReceiverId, fresh.Source.Dispatch.ReceiverId);
                queue.AssertReceived(next, (int)fresh.Source.Dispatch.RequestId);
            });
        }, reviewSeconds: 3600, restrictedEnrollment: true);
}
