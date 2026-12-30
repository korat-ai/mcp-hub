using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record StartExitReady(int Pid, string Database, Guid Attempt) : IExitCheckpoint;
    private static string StartReadyFile(string stage) => $"start-exit.{stage}.ready";

    private static async Task<int> RunStartExitChildAsync(string stage)
    {
        var reservation = new PendingActionRead();
        var settlement = new StartSettlementProbe(stage);
        await WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            const int request = 391;
            var ct = source.Token;
            var card = source.Card;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), request);
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var change = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var held = NewStopSignal();
            var entered = NewStopSignal();
            queue.HoldResponse = (id, _) =>
            {
                Assert.Equal(request, id);
                entered.SetResult();
                return held.Task;
            };
            settlement.Attempt = reservation.Attempt = dispatch.AttemptId;
            var forward = queue.ForwardAsync(dispatch);
            await queue.WaitForEnqueueAsync(dispatch);
            var reached = stage == "reserved" ? reservation.Reached.Task : settlement.Reached.Task;
            Assert.Same(reached, await Task.WhenAny(reached, forward).WaitAsync(ct));
            if (stage == "reserved") Assert.False(entered.Task.IsCompleted);
            else await entered.Task.WaitAsync(ct);

            await using var db = await OpenActionPolicyDatabaseAsync(card.WriterServices);
            var row = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(dispatch.AttemptId, row.AttemptId);
            Assert.Equal(dispatch.Evidence.Worker.ExecutionId, row.ExecutionId);
            Assert.Equal(dispatch.Evidence.SessionId, row.SessionId);
            Assert.Equal(dispatch.RequestId, row.RequestId);
            Assert.Equal(dispatch.Evidence.GrantId, row.GrantId);
            Assert.Equal(dispatch.PolicyRevision, row.PolicyRevision);
            if (stage == "committed")
                await AssertStartedAsync(source, dispatch);
            else
            {
                Assert.Equal("pending", row.State);
                Assert.Null(row.FinishedAt);
                // Another provider attempts a real owner edit while the worker waits.
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, change, ct: ct));
                Assert.False(await db.Set<MemberActionDecisionReceipt>()
                    .AnyAsync(r => r.OperationId == change.OperationId, ct));
            }
            Assert.False(forward.IsCompleted);
            Assert.Equal(stage == "committed" ? new[] { 1 } : [], settlement.Affected.ToArray());
            queue.AssertReceived(source, stage == "reserved" ? [] : [request]);
            Assert.Empty(queue.OfferedReplies);
            queue.AssertNoReply();
            queue.AssertNoOrdinaryReply();
            var ready = new StartExitReady(Environment.ProcessId, db.Database.GetDbConnection().Database,
                dispatch.AttemptId);
            Signal(StartReadyFile(stage), JsonSerializer.Serialize(ready));
            await held.Task.WaitAsync(ct);
        }), reviewSeconds: 3600, restrictedEnrollment: true, pause: stage == "reserved" ? reservation : settlement);
        return 5;
    }

    // The start returned normally. The worker is still inside the synthetic
    // HTTP handler when its supervisor observes it and stops the process.
    private sealed record RunningReady(int Pid, string Database, Guid Running, Guid Waiting, Guid Peer) : IExitCheckpoint;
    private const int RunningRequest = 393, WaitingRequest = 394;

    private static async Task<int> RunInFlightExitChildAsync()
    {
        await WithQueuedEmployeesAsync((anna, boris, _, _) =>
            WithQueuedConnectionAsync(anna, async (source, queue) =>
            {
                var ct = source.Token;
                var ticket = await QueuedTicketAsync(source);
                var first = QueuedOffer(ticket, RunningRequest);
                var next = QueuedOffer(ticket, WaitingRequest);
                var entered = NewStopSignal();
                var hold = NewStopSignal();
                queue.HoldResponse = (id, _) =>
                {
                    Assert.Equal(RunningRequest, id);
                    entered.SetResult();
                    // Cancellation of the request must not release the handler before process exit.
                    return hold.Task;
                };
                try
                {
                    await queue.SendAsync(first);
                    await entered.Task.WaitAsync(ct);
                    await AssertStartedAsync(source, first);
                    var waiting = queue.ForwardAsync(next);
                    await queue.WaitForEnqueueAsync(next);
                    Assert.False(waiting.IsCompleted);

                    // The same request number on another grant must still complete.
                    await WithQueuedConnectionAsync(boris, async (peer, reads) =>
                    {
                        var selection = await QueuedTicketAsync(peer);
                        Assert.Equal(ticket.Name, selection.Name);
                        Assert.NotEqual(ticket.Admission.Pin.GrantId, selection.Admission.Pin.GrantId);
                        var independent = QueuedOffer(selection, WaitingRequest);
                        await reads.SendAsync(independent);
                        await reads.ReplyAsync(WaitingRequest, allowed: true);
                        Assert.Equal(independent, Assert.Single(reads.ReturnedReplies).Dispatch);
                        await AssertStartedAsync(peer, independent);
                        reads.AssertReceived(peer, WaitingRequest);

                        Assert.False(waiting.IsCompleted);
                        queue.AssertReceived(source, RunningRequest);
                        Assert.Empty(queue.OfferedReplies);
                        queue.AssertNoReply();
                        queue.AssertNoOrdinaryReply();
                        var ready = new RunningReady(Environment.ProcessId,
                            source.Card.Db.Database.GetDbConnection().Database,
                            first.AttemptId, next.AttemptId, independent.AttemptId);
                        Signal(StartReadyFile("running"), JsonSerializer.Serialize(ready));
                        await hold.Task.WaitAsync(ct);
                    });
                }
                finally { hold.TrySetResult(); }
            }));
        return 5;
    }

    // Keep the original worker alive for this control. Losing only the first
    // acknowledgement must repeat the conditional update, never the invocation.
    private static Task CheckReconfirmedStartAsync()
    {
        var settlement = new StartSettlementProbe("reconfirmed");
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            const int request = 392;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), request);
            settlement.Attempt = dispatch.AttemptId;
            await queue.SendAsync(dispatch);
            await queue.ReplyAsync(request, allowed: true);
            await AssertStartedAsync(source, dispatch);
            queue.AssertReceived(source, request);
            Assert.Equal(new[] { 1, 0 }, settlement.Affected);
            Assert.Equal(2, settlement.Updates.Count);
            Assert.Equal(settlement.Updates[0], settlement.Updates[1]);
            var row = await source.Card.Db.Set<MemberActionStart>().AsNoTracking().SingleAsync(source.Token);
            Assert.Contains(row.ReservationId, settlement.Updates[0]);
            Assert.Equal(dispatch, Assert.Single(queue.OfferedReplies).Dispatch);
            Assert.Equal(dispatch, Assert.Single(queue.ReturnedReplies).Dispatch);
            queue.AssertNoReply();
        }), reviewSeconds: 3600, restrictedEnrollment: true, pause: settlement);
    }

    private sealed class StartSettlementProbe(string stage) : DbCommandInterceptor
    {
        internal Guid Attempt { get; set; }
        internal List<int> Affected { get; } = [];
        internal List<object?[]> Updates { get; } = [];
        internal TaskCompletionSource Reached { get; } = NewStopSignal();
        private readonly TaskCompletionSource hold = NewStopSignal();

        private bool Matches(DbCommand command) =>
            Attempt != Guid.Empty && command.Transaction is null &&
            command.CommandText.Contains("""UPDATE "MemberActionStarts" SET""", StringComparison.Ordinal) &&
            command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, Attempt));

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Matches(command))
            {
                Updates.Add(command.Parameters.Cast<DbParameter>().Select(p => p.Value).ToArray());
                if (stage == "invoked")
                {
                    Reached.SetResult();
                    await hold.Task;
                }
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Matches(command))
            {
                Affected.Add(result);
                if (stage == "committed")
                {
                    Reached.SetResult();
                    await hold.Task;
                }
                if (stage == "reconfirmed" && Affected.Count == 1)
                    throw new IOException("Synthetic lost first start acknowledgement.");
            }
            return result;
        }
    }
}
