using System.Data.Common;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionWaiterDeadlineAlsoCoversTheLastPermissionRead() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var release = NewStopSignal();
            var reached = NewStopSignal();
            var expired = NewStopSignal();
            var sent = new TaskCompletionSource<MemberActionDispatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Boundary.Enqueued = d => sent.TrySetResult(d);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
            queue.Boundary.AfterDecision = _ => release.Task.WaitAsync(ct);
            ConnectActionReceiver(source, queue);
            var pending = source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct, deadline);
            int originalId;
            try
            {
                originalId = checked((int)(await sent.Task.WaitAsync(ct)).RequestId);
                var reply = await queue.ReadReplyAsync(originalId, false);
                AssertRunbookResult(reply["result"]);
                Assert.Equal(deadline, Assert.Single(queue.ReturnedReplies).Dispatch.ExpiresAt);
                // Forwarding is still waiting, so the next read will be the
                // last grain decision, after callback acceptance.
                Assert.False(pending.IsCompleted);
                source.BeforeStampReturn = async token =>
                {
                    reached.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { if (DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-100)) expired.TrySetResult(); }
                };
                var remaining = deadline - DateTimeOffset.UtcNow;
                Assert.True(remaining > TimeSpan.FromSeconds(1));
                await Task.Delay(remaining - TimeSpan.FromSeconds(1), ct);
                release.TrySetResult();
                await reached.Task.WaitAsync(ct);
                Assert.Null(await pending.WaitAsync(ct));
                await expired.Task.WaitAsync(ct);
                Assert.False(ct.IsCancellationRequested);
            }
            finally { source.BeforeStampReturn = null; release.TrySetResult(); }
            queue.Boundary.Enqueued = null;
            queue.Boundary.AfterDecision = null;
            var next = await ReadThroughSpaceAsync(source, queue, 2);
            queue.AssertReceived(source, originalId, (int)next.Source.Dispatch.RequestId);
        });

    [Fact]
    public Task ActionWaiterSkippedLocalOutputOnlyReleasesTheGenericRefusal()
    {
        var gate = new OutputCommitPause { LoseAcknowledgement = true };
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            ConnectActionReceiver(source, queue);
            queue.Boundary.Enqueued = d => gate.Attempt = d.AttemptId;
            source.Transport.OverrideCallError = _ => SourceActionError();
            var read = source.Grain.DispatchSelectedActionAsync(WaiterRequest("original"), ct);
            try
            {
                await gate.Committed.Task.WaitAsync(ct);
                Assert.Empty(queue.OfferedReplies);
                Assert.False(read.IsCompleted);
            }
            finally { gate.Resume.TrySetResult(); }
            var denial = Assert.IsType<MemberActionResult>(await read.WaitAsync(ct));
            Assert.True(denial.Source.IsRefusal);
            var dispatch = denial.Source.Dispatch;
            Assert.Equal(gate.Attempt, dispatch.AttemptId);
            await queue.ReadReplyAsync((int)dispatch.RequestId, true);
            Assert.Equal(MemberActionReply.Refused(dispatch).Bytes, denial.Source.Bytes);
            var mapped = JsonNode.Parse(denial.Bytes.Span)!;
            Assert.Equal("original", mapped["id"]!.GetValue<string>());
            Assert.Equal(-32000, mapped["error"]!["code"]!.GetValue<int>());
            Assert.False(mapped["error"]!.AsObject().ContainsKey("data"));
            Assert.DoesNotContain(SyntheticErrorDetail, denial.Bytes.ToStringUtf8());
            await WaitForOutputStateAsync(source, dispatch.AttemptId, "skipped");
            source.Transport.OverrideCallError = null;
            queue.Boundary.Enqueued = null;
            var next = await ReadThroughSpaceAsync(source, queue, "original");
            queue.AssertReceived(source, (int)dispatch.RequestId, (int)next.Source.Dispatch.RequestId);
        }), pause: gate, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionWaiterWaitsForInvocationAndRetainsUnconfirmedHistory(bool recovered)
    {
        var fault = new WaiterInvocationDelay(recovered);
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            queue.Boundary.Enqueued = d => fault.Attempt = d.AttemptId;
            ConnectActionReceiver(source, queue);
            var read = source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct);
            await fault.Second.Task.WaitAsync(ct);
            Assert.False(read.IsCompleted);
            var offered = Assert.Single(queue.OfferedReplies);
            Assert.False(offered.IsRefusal);
            Assert.Equal(fault.Attempt, offered.Dispatch.AttemptId);
            var result = await read.WaitAsync(TimeSpan.FromSeconds(12), ct);
            Assert.Equal(2, fault.Attempts);
            var row = await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .SingleAsync(o => o.AttemptId == fault.Attempt, ct);
            if (recovered)
            {
                AssertRunbookResult(JsonNode.Parse(Assert.IsType<MemberActionResult>(result).Bytes.Span)!["result"]);
                await queue.ReadReplyAsync((int)offered.Dispatch.RequestId, false);
                await WaitForOutputStateAsync(source, fault.Attempt, "returned");
                Assert.NotNull(row.InvokedAt);
            }
            else
            {
                Assert.Null(result);
                Assert.Null(row.InvokedAt);
                Assert.Null(row.FinishedAt);
                Assert.Equal("pending", row.State);
                await queue.DenialRecorded.Task.WaitAsync(ct);
                Assert.Equal(offered.Dispatch, Assert.Single(queue.DeniedReplies).Dispatch);
                Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(source.Card.Db,
                    offered.Dispatch.Evidence.ActivationId, offered.Dispatch.Evidence.GrantId, ct));
                Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(offered)));
            }
            queue.AssertReceived(source, (int)offered.Dispatch.RequestId);
        }), pause: fault, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    private sealed class WaiterInvocationDelay(bool recovered) : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal int Attempts { get; private set; }
        internal TaskCompletionSource Second { get; } = NewStopSignal();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!HasAttempt(command, Attempt) ||
                !command.CommandText.StartsWith("UPDATE \"MemberActionOutputs\" SET \"State\"", StringComparison.Ordinal) ||
                !command.Parameters.Cast<DbParameter>().Any(p => p.Value is "invoked") ||
                !command.Parameters.Cast<DbParameter>().Any(p => p.Value is "pending")) return result;
            if (++Attempts == 1)
            {
                // Use the first attempt's real time budget. A receipt with
                // just that budget would give up before the recovery commit.
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();
            }
            Second.TrySetResult();
            if (!recovered) throw new IOException("Synthetic missing invocation confirmation.");
            await Task.Delay(300, cancellationToken);
            return result;
        }
    }
}
