using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, "return")]
    [InlineData(true, "return")]
    [InlineData(false, "withdraw")]
    [InlineData(true, "withdraw")]
    [InlineData(false, "partial")]
    [InlineData(true, "partial")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "stop")]
    [InlineData(true, "stop")]
    [InlineData(false, "stop-partial")]
    [InlineData(true, "stop-partial")]
    public async Task RegisteredActionHttpOrdersTheEditWithWriterInvocation(bool telemetry, string outcome)
    {
        var partial = outcome is "partial" or "stop-partial";
        var held = new RegisteredResponseGate(interruptWrite: partial);
        using var cancellation = new CancellationTokenSource();
        await WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            entry.Client.DefaultRequestHeaders.Add(HeldRunbookHeader, "true");
            var read = entry.SendAsync();
            MemberActionResult mapped;
            MemberActionOutput invoked;
            RegisteredRunbookResponse? response = null;
            Exception? failure;
            try
            {
                Assert.Same(held.WriteEntered.Task, await Task.WhenAny(held.WriteEntered.Task, read).WaitAsync(ct));
                entry.Client.DefaultRequestHeaders.Remove(HeldRunbookHeader);
                mapped = await AssertOneActionSourceAsync(entry);
                do
                {
                    invoked = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, mapped));
                    if (invoked.State == "pending") await Task.Delay(10, ct);
                } while (invoked.State == "pending");
                Assert.Equal("invoked", invoked.State);
                Assert.NotNull(invoked.InvokedAt);
                Assert.Null(invoked.FinishedAt);
                Assert.Equal(invoked.ReservationId, Assert.Single((await entry.WritesAsync())
                    .Where(w => w.ConfirmedAt is null)).AttemptId);

                // The owner can now change the decision while the actual
                // writer is still held. Neither provider can confirm it yet.
                if (outcome == "withdraw") await entry.Member.Opening.Withdraw().WaitAsync(ct);
                else await RemoveOutputActionAsync(entry.Source);
                await entry.AssertPeerAsync();
                if (outcome is "stop" or "stop-partial") entry.Reader.Lifetime.StopApplication();
                Assert.False(read.IsCompleted);
                Assert.Equal(0, held.BytesForwarded);
                if (outcome == "cancel")
                {
                    cancellation.Cancel();
                    await held.PipelineFinished.Task.WaitAsync(ct);
                }
            }
            finally
            {
                held.Release.TrySetResult();
                failure = await Record.ExceptionAsync(async () => { response = await read.WaitAsync(ct); });
            }
            await held.PipelineFinished.Task.WaitAsync(ct);
            var final = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, mapped));
            if (outcome == "withdraw") await entry.Source.ExpectWorkerClosedAsync();
            Assert.Equal(invoked.ReservationId, final.ReservationId);
            Assert.Equal(invoked.InvokedAt, final.InvokedAt);
            var writes = await entry.WritesAsync();
            Assert.Equal(2, writes.Length);
            var write = Assert.Single(writes.Where(w => w.AttemptId == invoked.ReservationId));
            Assert.Equal(1, held.Writes);
            Assert.Single(entry.Dispatches);
            Assert.Single(entry.Queue.OfferedReplies);
            if (partial || outcome == "cancel")
            {
                Assert.NotNull(failure);
                if (partial)
                {
                    Assert.Same(held.Interruption, failure.GetBaseException());
                    Assert.Equal(mapped.Bytes.Length / 2, held.BytesForwarded);
                    Assert.Equal(mapped.Bytes.Span[..held.BytesForwarded].ToArray(),
                        Assert.Single(entry.Output.Returned));
                }
                else
                {
                    Assert.IsAssignableFrom<OperationCanceledException>(failure.GetBaseException());
                    Assert.Equal(0, held.BytesForwarded);
                }
                Assert.Equal("invoked", final.State);
                Assert.Null(final.FinishedAt);
                Assert.Null(write.ConfirmedAt);
                await using var observer = Database(entry.Writer);
                Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(observer,
                    write.ActivationId, write.GrantId, ct));
                return;
            }

            Assert.Null(failure);
            var reply = Assert.IsType<RegisteredRunbookResponse>(response);
            Assert.Equal(200, reply.Status);
            Assert.Equal(mapped.Bytes.ToByteArray(), reply.Content);
            Assert.Equal(reply.Content.Length, held.BytesForwarded);
            Assert.Equal("returned", final.State);
            Assert.NotNull(final.FinishedAt);
            Assert.NotNull(write.ConfirmedAt);
        }, beforeReaderEntry: app =>
        {
            app.Use(async (context, next) =>
            {
                if (outcome == "cancel" && context.Request.Headers[HeldRunbookHeader] == "true")
                    context.RequestAborted = cancellation.Token;
                await next(context);
            });
            held.Attach(app);
        });
    }
}
