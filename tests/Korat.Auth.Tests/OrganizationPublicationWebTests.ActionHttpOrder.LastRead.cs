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
    [InlineData(false, "worker")]
    [InlineData(true, "worker")]
    [InlineData(false, "withdraw")]
    [InlineData(true, "withdraw")]
    [InlineData(false, "close")]
    [InlineData(true, "close")]
    [InlineData(false, "invalidate")]
    [InlineData(true, "invalidate")]
    [InlineData(false, "late-withdraw")]
    [InlineData(true, "late-withdraw")]
    [InlineData(false, "late-close")]
    [InlineData(true, "late-close")]
    [InlineData(false, "late-invalidate")]
    [InlineData(true, "late-invalidate")]
    public Task RegisteredActionHttpRejectsStaleWitnessBeforeWrite(bool telemetry, string change) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var source = entry.Source;
            var ct = entry.Token;
            var captured = NewStopSignal();
            var resume = NewStopSignal();
            Task Hold()
            {
                captured.TrySetResult();
                return resume.Task.WaitAsync(ct);
            }
            if (change.StartsWith("late-", StringComparison.Ordinal)) entry.AfterWorker = Hold;
            else entry.AfterWitness = Hold;
            var read = entry.SendAsync();
            Func<Task>? deliver = null;
            try
            {
                MemberActionResult result;
                try
                {
                    Assert.Same(captured.Task, await Task.WhenAny(captured.Task, read).WaitAsync(ct));
                    result = await AssertOneActionSourceAsync(entry);
                    Assert.Equal("pending", (await ReadHttpOutputAsync(entry, result))?.State);
                    Assert.Empty(entry.Output.Offered);
                    switch (change)
                    {
                        case "worker":
                            // Source has advanced but the installed list has not seen its notification yet.
                            var live = source.Live;
                            deliver = await source.HoldNotificationAsync();
                            Assert.Equal(result.Source.Dispatch.Evidence.Worker, live.ReadLocal(source.Card.Reads.Key)?.Stamp);
                            Assert.Null(await live.ReadWorker(ct));
                            break;
                        case "late-withdraw":
                        case "withdraw": await entry.Member.Opening.Withdraw().WaitAsync(ct); break;
                        case "late-close":
                        case "close": await source.CloseForIdleAsync(); break;
                        case "late-invalidate":
                        case "invalidate": await source.NotifyAsync(); break;
                    }
                }
                finally { resume.TrySetResult(); }

                Assert.Equal((404, 0, 0), (await read.WaitAsync(ct)).Summary);
                Assert.Empty(entry.Output.Offered);
                Assert.Empty(entry.Output.Returned);
                Assert.Single(entry.Dispatches);
                Assert.Equal("skipped", (await ReadHttpOutputAsync(entry, result))?.State);
                Assert.Single((await entry.WritesAsync()).Where(w => w.ConfirmedAt is null));
                if (change is "withdraw" or "late-withdraw") await source.ExpectWorkerClosedAsync();
                await entry.AssertPeerAsync();
            }
            finally { if (deliver is not null) await deliver(); }
        });

    [Theory]
    [InlineData(false, "binding")]
    [InlineData(true, "binding")]
    [InlineData(false, "admission")]
    [InlineData(true, "admission")]
    public Task RegisteredActionHttpStopsBeforeSendingTheAnswer(bool telemetry, string stage) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            Task Stop()
            {
                entry.Reader.Lifetime.StopApplication();
                return Task.CompletedTask;
            }
            if (stage == "binding") entry.BeforeBinding = Stop;
            else entry.AfterWorker = Stop;

            Assert.Equal((503, 0, 0), (await entry.SendAsync()).Summary);
            Assert.True(entry.Reader.Lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.Empty(entry.Output.Offered);
            Assert.Empty(entry.Output.Returned);
            if (stage == "binding")
            {
                Assert.Empty(entry.Dispatches);
                entry.Queue.AssertReceived(entry.Source);
                Assert.Empty(entry.Queue.OfferedReplies);
                Assert.Single(await entry.WritesAsync()); // initialization only
                return;
            }

            var result = await AssertOneActionSourceAsync(entry);
            var output = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, result));
            Assert.Equal("skipped", output.State);
            Assert.Null(output.InvokedAt);
            Assert.Equal(output.ReservationId, Assert.Single(await entry.WritesAsync(),
                w => w.ConfirmedAt is null).AttemptId);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpWithholdsAfterInvalidationDuringFinalBinding(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var stop = NewStopSignal();
            var resume = NewStopSignal();
            entry.AfterDispatch = _ =>
            {
                entry.BeforeBinding = async () =>
                {
                    if (!(await entry.WritesAsync()).Any(w => w.ConfirmedAt is null)) return;
                    stop.TrySetResult();
                    await resume.Task.WaitAsync(ct);
                };
                return Task.CompletedTask;
            };
            var read = entry.SendAsync();
            MemberActionResult result;
            try
            {
                Assert.Same(stop.Task, await Task.WhenAny(stop.Task, read).WaitAsync(ct));
                result = await AssertOneActionSourceAsync(entry);
                Assert.Equal("pending", (await ReadHttpOutputAsync(entry, result))?.State);
                await entry.Source.NotifyAsync();
                Assert.NotNull(await entry.Source.Grain.GetBindingAsync());
                Assert.Empty(entry.Output.Offered);
            }
            finally { resume.TrySetResult(); }

            Assert.Equal((404, 0, 0), (await read.WaitAsync(ct)).Summary);
            Assert.Empty(entry.Output.Offered);
            Assert.Empty(entry.Output.Returned);
            Assert.Single(entry.Dispatches);
            Assert.Equal("skipped", (await ReadHttpOutputAsync(entry, result))?.State);
            Assert.Single((await entry.WritesAsync()).Where(w => w.ConfirmedAt is null));
            await entry.AssertPeerAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredActionHttpCancellationAtDispatchNeverBecomesAServerError(bool telemetry)
    {
        using var aborted = new CancellationTokenSource();
        await WithActionHttpEntryAsync(telemetry, async entry =>
        {
            entry.BeforeCall = aborted.Cancel;
            var reply = await entry.SendAsync();
            Assert.Equal((404, 0, 0), reply.Summary);
            Assert.Single(entry.Dispatches);
            Assert.Empty(entry.Output.Offered);
            Assert.Empty(entry.Queue.OfferedReplies);
            entry.Queue.AssertReceived(entry.Source);
            Assert.Single(await entry.WritesAsync());
            await entry.AssertPeerAsync();
        }, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            if (context.Request.Headers[ActionHttpOutputProbe.Header] == "true")
                context.RequestAborted = aborted.Token;
            await next(context);
        }));
    }
}
