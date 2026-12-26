using System.Reflection;
using Korat.Cloud.Gateways;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionCancellationBeforeRegistrationConsumesOnlyTheExactAttempt() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var withdrawn = QueuedOffer(ticket, 701);
            var live = QueuedOffer(ticket, 702);
            await queue.CancelAsync(withdrawn, source.Token);
            await queue.CancelAsync(withdrawn, source.Token);
            await queue.CancelAsync(live with { ReceiverId = Guid.NewGuid() }, source.Token);
            await queue.SendAsync(withdrawn);
            await queue.SendAsync(withdrawn);
            await queue.SendAsync(live);
            await queue.ReplyAsync(702, allowed: true);
            await AssertNeverStartedAsync(source, withdrawn);
            await AssertStartedAsync(source, live);
            await WaitForOutputStateAsync(source, live.AttemptId, "returned");

            await queue.CancelAsync(live, source.Token);
            await queue.SendAsync(live);
            await ReadFreshAsync(source, queue, 703);
            queue.AssertReceived(source, 702, 703);
            Assert.Equal(new long[] { 702, 703 }, queue.OfferedReplies.Select(r => r.Dispatch.RequestId));
        });

    [Fact]
    public Task ActionCancellationDuringCommittedStartReservationRecordsASkip()
    {
        var pause = new PendingActionRead();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var first = QueuedOffer(await QueuedTicketAsync(source), 706);
            pause.Attempt = first.AttemptId;
            var decisions = seed.Db.Set<MemberActionStart>().AsNoTracking()
                .Where(row => row.AttemptId == first.AttemptId);
            var forwarding = queue.ForwardAsync(first);
            try
            {
                await pause.Reached.Task.WaitAsync(ct);
                Assert.Equal("pending", (await decisions.SingleAsync(ct)).State);
                Assert.False(forwarding.IsCompleted);
                await queue.CancelAsync(first, ct);
                // The paused read observes the attempt token without a manual release.
                Assert.Equal(FrameForwardOutcome.Delivered, await forwarding.WaitAsync(ct));
                var skipped = await decisions.SingleAsync(ct);
                Assert.Equal("skipped", skipped.State);
                Assert.NotNull(skipped.FinishedAt);
            }
            finally { pause.Resume.TrySetResult(); }

            await queue.SendAsync(first);
            await ReadFreshAsync(source, queue, 707);
            queue.AssertReceived(source, 707);
            Assert.Equal(707L, Assert.Single(queue.OfferedReplies).Dispatch.RequestId);
        }), pause: pause, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionCancellationAfterStartPreservesTheSecondWaiterAndTracksSourceReturn(bool ignoresCancellation) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 711);
            var next = QueuedOffer(ticket, 712);
            var worker = first.Evidence.Worker;
            var execution = Assert.IsType<HttpMcpProxyGrain.ConsumerExecution>(queue.Proxy.ObserveExecution(
                new(first.Evidence.SessionId), new(first.Evidence.ConnectionId)));
            var limiter = ActionStartLimiter(queue.Proxy);
            long Permits() => limiter.GetStatistics()!.CurrentAvailablePermits;
            var initial = Permits();
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = NewStopSignal();
            var release = NewStopSignal();
            var returned = NewStopSignal();
            queue.HoldResponse = async (id, token) =>
            {
                if (id != first.RequestId) return;
                entered.TrySetResult(token);
                try
                {
                    if (ignoresCancellation)
                    {
                        using var registration = token.Register(() => cancelled.TrySetResult());
                        await release.Task.WaitAsync(ct);
                    }
                    else await release.Task.WaitAsync(token);
                }
                finally { returned.TrySetResult(); }
            };

            Task<FrameForwardOutcome> waiting;
            try
            {
                using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await queue.SendAsync(first, caller.Token);
                var sourceToken = await entered.Task.WaitAsync(ct);
                await AssertStartedAsync(source, first);
                caller.Cancel(); // The original Orleans call has already returned.
                waiting = queue.ForwardAsync(next);
                await queue.WaitForEnqueueAsync(next);
                foreach (var other in new[]
                {
                    first with { AttemptId = Guid.NewGuid() }, first with { RequestId = next.RequestId },
                    first with { ReceiverId = Guid.NewGuid() }, first with { PolicyRevision = Guid.NewGuid() },
                    first with { Evidence = first.Evidence with { SessionId = next.AttemptId.ToString() } },
                    first with { Evidence = first.Evidence with { ConnectionId = next.AttemptId.ToString() } },
                    first with { Evidence = first.Evidence with { Worker = worker with { ExecutionId = Guid.NewGuid() } } },
                    first with { Evidence = first.Evidence with { Worker = worker with { ChangeVersion = Guid.NewGuid() } } }
                }) await queue.CancelAsync(other, ct);
                Assert.False(sourceToken.IsCancellationRequested);
                Assert.False(waiting.IsCompleted);

                await queue.CancelAsync(first, ct);
                await queue.CancelAsync(first, ct);
                if (ignoresCancellation)
                {
                    await cancelled.Task.WaitAsync(ct);
                    Assert.False(returned.Task.IsCompleted);
                    Assert.False(execution.Stopped.IsCompleted);
                    Assert.False(waiting.IsCompleted);
                    Assert.Equal(initial - 1, Permits());
                    Assert.Empty(queue.OfferedReplies);
                    queue.AssertReceived(source, 711);
                }
                else await returned.Task.WaitAsync(ct);
                Assert.True(sourceToken.IsCancellationRequested);
            }
            finally { release.TrySetResult(); }

            Assert.Equal(FrameForwardOutcome.Delivered, await waiting.WaitAsync(ct));
            Assert.True(returned.Task.IsCompletedSuccessfully);
            await queue.ReplyAsync(712, allowed: true);
            await AssertStartedAsync(source, first);
            await AssertStartedAsync(source, next);
            Assert.Equal(next, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Same(execution, queue.Proxy.ObserveExecution(execution.SessionId, execution.ConnectionId));
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .AnyAsync(row => row.AttemptId == first.AttemptId, ct));
            await queue.SendAsync(first);
            await ReadFreshAsync(source, queue, 713);
            queue.AssertReceived(source, 711, 712, 713);
            Assert.Equal(initial, Permits());
        });

    [Fact]
    public Task ActionCancellationLeavesThePushQueueWithoutWaitingForAnotherWriter() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 716);
            var next = QueuedOffer(ticket, 717);
            var field = typeof(HttpMcpProxyGrain).GetField("_consumers", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var consumers = Assert.IsAssignableFrom<System.Collections.IDictionary>(field.GetValue(queue.Proxy));
            var worker = consumers[first.Evidence.SessionId]!;
            var gate = Assert.IsType<SemaphoreSlim>(worker.GetType().GetProperty("PushGate")!.GetValue(worker));
            var limiter = ActionStartLimiter(queue.Proxy);
            long Permits() => limiter.GetStatistics()!.CurrentAvailablePermits;
            var initial = Permits();

            await gate.WaitAsync(source.Token);
            try
            {
                await queue.SendAsync(first);
                // The response builder releases its HTTP permit before joining the push queue.
                while (Permits() != initial) await Task.Delay(10, source.Token);
                await AssertStartedAsync(source, first);
                await queue.CancelAsync(first, source.Token);
                // A second HTTP start while the gate is still held proves the FIFO advanced.
                await queue.SendAsync(next);
                await AssertStartedAsync(source, next);
                Assert.Empty(queue.OfferedReplies);
                queue.AssertReceived(source, 716, 717);
            }
            finally { gate.Release(); }

            await queue.ReplyAsync(717, allowed: true);
            Assert.Equal(next, Assert.Single(queue.OfferedReplies).Dispatch);
        });

    [Fact]
    public Task ActionCancellationDuringReceiverAdmissionWithholdsWithoutClosingTheSession() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var first = QueuedOffer(await QueuedTicketAsync(source), 721);
            var entered = NewStopSignal();
            var cancelled = NewStopSignal();
            queue.BeforeReplyAdmission = async token =>
            {
                if (!entered.TrySetResult()) return;
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            };

            await queue.SendAsync(first);
            await entered.Task.WaitAsync(ct);
            await queue.CancelAsync(first, ct);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            await ReadFreshAsync(source, queue, 722);
            await AssertStartedAsync(source, first);
            queue.AssertReceived(source, 721, 722);
            Assert.Equal(722L, Assert.Single(queue.OfferedReplies).Dispatch.RequestId);
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .AnyAsync(row => row.AttemptId == first.AttemptId, ct));
        });

    [Fact]
    public Task ActionCancellationAfterInvocationCannotSettleAnOutstandingCallback() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 731);
            var next = QueuedOffer(ticket, 732);
            var invoked = NewStopSignal();
            var resume = NewStopSignal();
            queue.BeforeReplyReturn = async reply =>
            {
                if (reply.Dispatch != first) return true;
                invoked.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return true;
            };

            Task<FrameForwardOutcome> waiting;
            try
            {
                await queue.SendAsync(first);
                await invoked.Task.WaitAsync(ct);
                await WaitForOutputStateAsync(source, first.AttemptId, "invoked");
                waiting = queue.ForwardAsync(next);
                await queue.WaitForEnqueueAsync(next);
                await queue.CancelAsync(first, ct);
                var row = await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                    .SingleAsync(row => row.AttemptId == first.AttemptId, ct);
                Assert.Equal("invoked", row.State);
                Assert.Null(row.FinishedAt);
                Assert.False(waiting.IsCompleted);
                Assert.Empty(queue.ReturnedReplies);
                queue.AssertReceived(source, 731);
            }
            finally { resume.TrySetResult(); }

            await queue.ReplyAsync(731, allowed: true);
            Assert.Equal(FrameForwardOutcome.Delivered, await waiting.WaitAsync(ct));
            await queue.ReplyAsync(732, allowed: true);
            await WaitForOutputStateAsync(source, first.AttemptId, "returned");
            queue.AssertReceived(source, 731, 732);
            Assert.Equal(new[] { first, next }, queue.ReturnedReplies.Select(r => r.Dispatch));
        });

    [Fact]
    public Task ActionCancellationAtCapacityNeverReopensAnUntrackedAttempt() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 741);
            var late = QueuedOffer(ticket, 742);
            var overflow = QueuedOffer(ticket, 743);
            var attempts = new HttpMcpProxyGrain.ActionAttempts(2);
            attempts.Cancel(first);
            attempts.Cancel(first);
            attempts.Cancel(late);
            attempts.Cancel(overflow);

            async Task CheckAsync(MemberActionDispatch dispatch,
                HttpMcpProxyGrain.ActionAttempts.Decision expected)
            {
                await using var registration = attempts.Begin(dispatch, source.Token);
                Assert.Equal(expected, registration.Result);
                Assert.Throws<InvalidOperationException>(() => attempts.Charge(dispatch.AttemptId));
            }

            await CheckAsync(overflow, HttpMcpProxyGrain.ActionAttempts.Decision.Full);
            await CheckAsync(late, HttpMcpProxyGrain.ActionAttempts.Decision.Cancelled);
            await CheckAsync(first, HttpMcpProxyGrain.ActionAttempts.Decision.Cancelled);
            await CheckAsync(first, HttpMcpProxyGrain.ActionAttempts.Decision.Duplicate);
            await CheckAsync(overflow, HttpMcpProxyGrain.ActionAttempts.Decision.Full);

            // Different evidence can share the same attempt ID. A duplicate of
            // the original must not free a slot for an untracked cancellation.
            attempts = new HttpMcpProxyGrain.ActionAttempts(2);
            attempts.Cancel(first);
            await using (var different = attempts.Begin(first with { ReceiverId = Guid.NewGuid() }, source.Token))
                Assert.Equal(HttpMcpProxyGrain.ActionAttempts.Decision.New, different.Result);
            attempts.Cancel(overflow);
            await CheckAsync(first, HttpMcpProxyGrain.ActionAttempts.Decision.Duplicate);
            await CheckAsync(overflow, HttpMcpProxyGrain.ActionAttempts.Decision.Full);
            queue.AssertReceived(source);
        });
}
