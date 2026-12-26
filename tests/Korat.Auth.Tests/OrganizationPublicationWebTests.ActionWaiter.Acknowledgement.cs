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
    public Task ActionWaiterStopsDuringDelayedAcknowledgementWithoutStallingTheNextRead(bool expire) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var atSource = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decided = new TaskCompletionSource<MemberActionDispatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = NewStopSignal();
            var returned = NewStopSignal();
            var late = NewStopSignal();
            ConnectActionReceiver(source, queue);
            queue.HoldResponse = async (_, token) =>
            {
                if (!atSource.TrySetResult(token)) return;
                try { await resume.Task.WaitAsync(token); }
                finally { returned.TrySetResult(); }
            };
            queue.Boundary.AfterDecision = async dispatch =>
            {
                if (!decided.TrySetResult(dispatch)) return;
                await resume.Task.WaitAsync(ct);
                late.TrySetResult();
                throw new IOException("Synthetic late acknowledgement failure.");
            };

            var read = source.Grain.DispatchSelectedActionAsync(WaiterRequest("same"), caller.Token,
                expire ? DateTimeOffset.UtcNow.AddSeconds(5) : null);
            try
            {
                var original = await decided.Task.WaitAsync(ct);
                var token = await atSource.Task.WaitAsync(ct);
                Assert.False(token.IsCancellationRequested);
                Assert.False(read.IsCompleted);
                Assert.False(returned.Task.IsCompleted);
                await AssertStartedAsync(source, original);
                if (expire)
                    Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(10), ct));
                else
                {
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        read.WaitAsync(TimeSpan.FromSeconds(5), ct));
                }
                await returned.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(token.IsCancellationRequested);
                Assert.False(ct.IsCancellationRequested);
                Assert.False(late.Task.IsCompleted);
                var next = await ReadThroughSpaceAsync(source, queue, "same").WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.NotEqual(original.AttemptId, next.Source.Dispatch.AttemptId);
                Assert.Equal(next.Source.Dispatch, Assert.Single(queue.OfferedReplies).Dispatch);
                Assert.False(late.Task.IsCompleted);
                Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                    .AnyAsync(row => row.AttemptId == original.AttemptId, ct));
                queue.AssertReceived(source, (int)original.RequestId, (int)next.Source.Dispatch.RequestId);
            }
            finally { resume.TrySetResult(); }
            await late.Task.WaitAsync(ct);
            Assert.True(source.Backend.IsAlive);
        });

    [Fact]
    public Task ActionWaiterCloseAfterReplyInterruptsTheDelayedAcknowledgement() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var decided = new TaskCompletionSource<MemberActionDispatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = NewStopSignal();
            var late = NewStopSignal();
            ConnectActionReceiver(source, queue);
            queue.Boundary.AfterDecision = async dispatch =>
            {
                decided.TrySetResult(dispatch);
                await resume.Task.WaitAsync(ct);
                late.TrySetResult();
            };
            var read = source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct);
            try
            {
                var original = await decided.Task.WaitAsync(ct);
                var reply = await queue.ReadReplyAsync((int)original.RequestId, false);
                AssertRunbookResult(reply["result"]);
                var accepted = Assert.Single(queue.ReturnedReplies);
                Assert.Equal(original, accepted.Dispatch);
                await WaitForOutputStateAsync(source, original.AttemptId, "returned");
                Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(accepted)));
                Assert.False(read.IsCompleted);
                await source.Grain.OnDeliveryAsync(source.Backend.SessionId, [], 0, "Completed").WaitAsync(ct);
                Assert.False(source.Backend.IsAlive);
                Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.False(ct.IsCancellationRequested);
                Assert.False(late.Task.IsCompleted);
                queue.AssertReceived(source, (int)original.RequestId);
            }
            finally { resume.TrySetResult(); }
            await late.Task.WaitAsync(ct);
            Assert.Null(await read);
        });
}
