using System.Data.Common;
using System.Reflection;
using Korat.Domain.Entities;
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
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionOutputGrainLimitAppliesOnlyToTheAdmittedReply(bool remove) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 449);
            var evidence = dispatch.Evidence;
            const long hardLimit = PayloadLimitPolicy.DefaultSessionHardLimitBytes;
            const long used = hardLimit - 65_536;
            // Seed the actual worker counter under its gate. This keeps the test
            // independent of the optional routing tracker and avoids 250 MB of I/O.
            var field = typeof(HttpMcpProxyGrain).GetField("_consumers", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var consumers = Assert.IsAssignableFrom<System.Collections.IDictionary>(field.GetValue(queue.Proxy));
            var worker = consumers[evidence.SessionId]!;
            var bytes = worker.GetType().GetProperty("BytesPushed")!;
            var gate = Assert.IsType<SemaphoreSlim>(worker.GetType().GetProperty("PushGate")!.GetValue(worker));
            await gate.WaitAsync(source.Token);
            try { bytes.SetValue(worker, used); }
            finally { gate.Release(); }
            source.Transport.OverrideCallError = _ =>
            {
                var error = SourceActionError();
                error["data"] = new string('a', 131_072);
                return error;
            };
            var arrived = NewStopSignal();
            var resume = NewStopSignal();
            queue.BeforeReplyAdmission = async token =>
            {
                arrived.TrySetResult();
                await resume.Task.WaitAsync(token);
            };
            try
            {
                await queue.SendAsync(dispatch);
                await arrived.Task.WaitAsync(source.Token);
                Assert.Equal(used, bytes.GetValue(worker));
                if (remove) await RemoveOutputActionAsync(source);
            }
            finally { resume.TrySetResult(); }

            if (!remove)
            {
                await queue.ExpectOutputLimitAsync(hardLimit);
                Assert.Empty(queue.OfferedReplies);
                await WaitForOutputStateAsync(source, dispatch.AttemptId, "skipped");
                queue.AssertReceived(source, 449);
                return;
            }
            await queue.ReplyAsync(449, allowed: false);
            var refusal = Assert.Single(queue.ReturnedReplies);
            Assert.Equal(used + refusal.Bytes.Length, bytes.GetValue(worker));
            source.Transport.OverrideCallError = null;
            await source.AllowAsync();
            await ReadFreshAsync(source, queue, 450);
            Assert.Equal(used + queue.ReturnedReplies.Sum(r => r.Bytes.Length), bytes.GetValue(worker));
            queue.AssertReceived(source, 449, 450);
        });

    [Fact]
    public Task ActionOutputLimitSendsBothControlMessagesAfterReleasingTheWriter() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 451);
            queue.SetOutputBudget(1);
            await queue.SendAsync(dispatch);
            await queue.ExpectOutputLimitAsync(1);
            await WaitForOutputStateAsync(source, dispatch.AttemptId, "skipped");
            Assert.Empty(queue.OfferedReplies);
            queue.AssertReceived(source, 451);
        });

    [Fact]
    public Task ActionOutputWithheldContentDoesNotUseTheRefusalsByteBudget() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 461);
            var bytes = MemberActionReply.Refused(dispatch).Bytes.Length;
            source.Transport.OverrideCallError = _ => SourceActionError();
            queue.SetOutputBudget(bytes);
            var pending = NewStopSignal();
            var resume = NewStopSignal();
            queue.BeforeReplyAdmission = async token =>
            {
                pending.TrySetResult();
                await resume.Task.WaitAsync(token);
            };
            try
            {
                await queue.SendAsync(dispatch);
                await pending.Task.WaitAsync(source.Token);
                await RemoveOutputActionAsync(source);
            }
            finally { resume.TrySetResult(); }
            await queue.ReplyAsync(461, allowed: false);
            Assert.Equal(bytes, Assert.Single(queue.ReturnedReplies).Bytes.Length);
            queue.AssertReceived(source, 461);
        });

    [Fact]
    public Task ActionOutputNoCompletionBeforeReturnEvenAfterTheReceiverDrains()
    {
        var fault = new MissingOutputReturn();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 471);
            fault.Attempt = dispatch.AttemptId;
            await queue.SendAsync(dispatch);
            await queue.ReplyAsync(471, allowed: true);
            var reply = Assert.Single(queue.ReturnedReplies);
            await using var scope = seed.WriterServices.CreateAsyncScope();
            var recovery = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var claim = await DrainActionOpeningAsync(seed, source, dispatch, recovery);
            Assert.Equal(2, fault.Lost);
            var db = seed.Db;
            var row = await db.Set<MemberActionOutput>().AsNoTracking().SingleAsync(r => r.AttemptId == dispatch.AttemptId, ct);
            Assert.Equal("invoked", row.State);
            Assert.Equal(reply.Digest(), row.Digest);
            Assert.NotNull(row.InvokedAt);
            Assert.Null(row.FinishedAt);
            var before = await ReadPendingCompletionAsync(db, ct);
            Assert.False(await recovery.RecordActionOutputAsync(row.AttemptId, Guid.NewGuid(), row.Digest, "returned", ct));
            Assert.False(await recovery.RecordActionOutputAsync(row.AttemptId, row.ReservationId,
                MemberActionReply.Refused(dispatch).Digest(), "returned", ct));
            Assert.Equal(MemberInvalidationDecision.Confirmation, await recovery.CheckMemberInvalidationAsync(claim, ct));
            Assert.Equivalent(before, await ReadPendingCompletionAsync(db, ct), strict: true);
            // The test retained the actual return observed above. Confirm only
            // this exact record, without replaying the source or the callback.
            Assert.True(await recovery.RecordActionOutputAsync(row.AttemptId, row.ReservationId, reply.Digest(), "returned", ct));
            Assert.Equal(MemberInvalidationDecision.Completed, await recovery.CheckMemberInvalidationAsync(claim, ct));
            await AssertInvalidationCompletionAsync(db, claim.ActivationId, ct);
            queue.AssertReceived(source, 471);
            Assert.Single(queue.OfferedReplies);
        }), pause: fault, reviewSeconds: 3600, restrictedEnrollment: true);
    }

    private sealed class MissingOutputReturn : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal int Lost { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Attempt != Guid.Empty && command.CommandText.Contains("UPDATE \"MemberActionOutputs\"", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == Attempt)
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is "returned"))
            {
                Lost++;
                throw new IOException("Synthetic missing output return.");
            }
            return new(result);
        }
    }

    [Fact]
    public Task ActionOutputBindsOnlyOneCompleteResponseAndFreezesErrorData() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 481);
            var original = HttpMcpMessage.Error(JsonValue.Create(481L), -32042, "Synthetic error");
            original.Root["error"]!["data"] = SyntheticErrorDetail;
            var bound = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(dispatch, original));
            var digest = bound.Digest();
            original.Root["error"]!["data"] = "A different detail";
            Assert.Contains(SyntheticErrorDetail, bound.Bytes.ToStringUtf8());
            Assert.Equal(digest, bound.Digest());
            Assert.DoesNotContain(SyntheticErrorDetail, bound.ToString());
            var changed = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(dispatch, original));
            Assert.NotEqual(digest, changed.Digest());
            Assert.NotEqual(changed.Digest(), MemberActionReply.Bind(
                dispatch with { AttemptId = Guid.NewGuid() }, original)!.Digest());
            original.Root["result"] = new JsonObject();
            Assert.Null(MemberActionReply.Bind(dispatch, original));
            original.Root.Remove("result");
            original.Root["error"] = null;
            Assert.Null(MemberActionReply.Bind(dispatch, original));
            original.Root.Remove("error");
            Assert.Null(MemberActionReply.Bind(dispatch, original));
            queue.AssertReceived(source);
        });
}
