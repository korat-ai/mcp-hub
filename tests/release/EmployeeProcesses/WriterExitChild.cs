using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Only the disposable cluster and the test processes share this rendezvous.
    // Resolve the original grant and opening inside the database, never in a file.
    private sealed record WriterExitReady(int Pid, string Database, Guid Attempt, Guid Write, Guid Initializer)
        : IExitCheckpoint;

    private static string WriterReadyFile(string stage, string mode) => $"writer-exit.{stage}.{mode}.ready";

    private static async Task<int> RunWriterExitChildAsync(string stage, string mode)
    {
        var requestFinished = NewStopSignal();
        var pause = new ActionHttpConfirmationFault
        {
            ProgressState = stage switch { "pending" => "invoked", "invoked" => "returned", _ => null },
            AfterUpdate = stage == "confirmed"
        };
        await WithActionHttpEntryAsync(mode == "on", async entry =>
        {
            var baseline = Assert.Single(await entry.WritesAsync());
            Assert.NotNull(baseline.ConfirmedAt);
            var reached = new TaskCompletionSource<(bool Finished, int Offered)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = NewStopSignal();
            pause.Interrupt = (_, _, _) =>
            {
                // Capture this at interception, before scheduling the observer.
                // The HTTP handler can finish while the write is still paused.
                reached.TrySetResult((requestFinished.Task.IsCompleted, entry.Output.Offered.Count));
                // A cancellation callback must not release the writer or let it
                // acknowledge a second time while the parent reads the database.
                return held.Task;
            };
            pause.Arm(entry);
            // Recording invocation runs before awaiting the body write. Hold both
            // until process exit so a fast test stream cannot hide this interval.
            if (stage == "pending") entry.Output.BeforeWrite = held.Task;
            var request = entry.SendAsync();
            Assert.Equal((false, 1), await reached.Task.WaitAsync(entry.Token));
            // Exercise a slow observer deterministically. The normal confirmation
            // deadline can elapse without releasing the blocked database operation.
            if (stage is "returned" or "confirmed" && mode == "on")
                await requestFinished.Task.WaitAsync(entry.Token);
            var result = await AssertOneActionSourceAsync(entry);
            var output = await ReadHttpOutputAsync(entry, result);
            Assert.NotNull(output);
            Assert.Equal(WriterOutputState(stage), output.State);
            var attempt = Assert.Single(pause.Attempts);
            Assert.Contains(output.ReservationId, attempt.Parameters);
            Assert.Equal(stage == "confirmed" ? new[] { 1 } : [], pause.UpdatedRows.ToArray());
            if (stage == "pending")
            {
                Assert.Contains(output.AttemptId, attempt.Parameters);
                Assert.Contains(output.Digest, attempt.Parameters);
                var card = entry.Source.Card;
                var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: entry.Token);
                var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: entry.Token));
            }

            // A different provider withdraws the original assignment. A colleague
            // must still be able to read from this service while the writer waits.
            await entry.Member.Opening.Withdraw().WaitAsync(entry.Token);
            await entry.Source.ExpectWorkerClosedAsync();
            if (stage == "pending")
            {
                var denied = await entry.SendAsync();
                Assert.Equal((404, 0, 0), denied.Summary);
                Assert.Equal(new[] { "invoked" }, pause.ProgressAttempts.ToArray());
                Assert.Empty(pause.ConfirmationAttempts);
            }
            await entry.AssertPeerAsync();
            Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(entry.Output.Offered));
            if (stage == "pending") Assert.Empty(entry.Output.Returned);
            else Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(entry.Output.Returned));
            Assert.Single(entry.Dispatches);
            entry.Queue.AssertReceived(entry.Source, checked((int)result.Source.Dispatch.RequestId));
            entry.Queue.AssertNoOrdinaryReply();
            entry.Queue.AssertNoReply();
            AssertNoClusterCalls(entry.Writer);
            Assert.Single(pause.Attempts);
            Assert.False(request.IsFaulted || request.IsCanceled);
            var original = Assert.Single(await entry.WritesAsync(), w => w.AttemptId == baseline.AttemptId);
            Assert.Equal(ReadWriteHistory(baseline), ReadWriteHistory(original));
            await using var db = Database(entry.Writer);
            var ready = new WriterExitReady(Environment.ProcessId, db.Database.GetDbConnection().Database,
                result.Source.Dispatch.AttemptId, output.ReservationId, baseline.AttemptId);
            Signal(WriterReadyFile(stage, mode), JsonSerializer.Serialize(ready));
            // The parent ends this process. In particular, do not gracefully dispose
            // the request or the fixture-owned database before the second read.
            await held.Task.WaitAsync(entry.Token);
        }, readerObserver: pause, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            var marked = context.Request.Headers[ActionHttpOutputProbe.Header] == "true";
            try { await next(context); }
            finally { if (marked) requestFinished.TrySetResult(); }
        }));
        return 5;
    }
}
