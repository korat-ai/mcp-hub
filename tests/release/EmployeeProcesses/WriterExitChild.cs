using System.Text.Json;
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
            // The body has returned in every case. Lose either its progress
            // update, its independent write confirmation, or only the last ACK.
            ProgressState = stage == "invoked" ? "returned" : null,
            AfterUpdate = stage == "confirmed"
        };
        await WithActionHttpEntryAsync(mode == "on", async entry =>
        {
            var baseline = Assert.Single(await entry.WritesAsync());
            Assert.NotNull(baseline.ConfirmedAt);
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = NewStopSignal();
            pause.Interrupt = (_, _, _) =>
            {
                // Capture this at interception, before scheduling the observer.
                // The HTTP handler can finish while the write is still paused.
                reached.TrySetResult(requestFinished.Task.IsCompleted);
                // A cancellation callback must not release the writer or let it
                // acknowledge a second time while the parent reads the database.
                return held.Task;
            };
            pause.Arm(entry);
            var request = entry.SendAsync();
            Assert.False(await reached.Task.WaitAsync(entry.Token));
            // Exercise a slow observer deterministically. The normal confirmation
            // deadline can elapse without releasing the blocked database operation.
            if (stage is "returned" or "confirmed" && mode == "on")
                await requestFinished.Task.WaitAsync(entry.Token);
            var result = await AssertOneActionSourceAsync(entry);
            var output = await ReadHttpOutputAsync(entry, result);
            Assert.NotNull(output);
            Assert.Equal(stage == "invoked" ? "invoked" : "returned", output.State);
            var attempt = Assert.Single(pause.Attempts);
            Assert.Contains(output.ReservationId, attempt.Parameters);
            Assert.Equal(stage == "confirmed" ? new[] { 1 } : [], pause.UpdatedRows.ToArray());

            // A different provider withdraws the original assignment. A colleague
            // must still be able to read from this service while the writer waits.
            await entry.Member.Opening.Withdraw().WaitAsync(entry.Token);
            await entry.Source.ExpectWorkerClosedAsync();
            await entry.AssertPeerAsync();
            Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(entry.Output.Offered));
            Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(entry.Output.Returned));
            Assert.Single(entry.Dispatches);
            entry.Queue.AssertReceived(entry.Source, checked((int)result.Source.Dispatch.RequestId));
            entry.Queue.AssertNoOrdinaryReply();
            entry.Queue.AssertNoReply();
            AssertNoClusterCalls(entry.Writer);
            Assert.Single(pause.Attempts);
            Assert.False(request.IsFaulted || request.IsCanceled);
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
