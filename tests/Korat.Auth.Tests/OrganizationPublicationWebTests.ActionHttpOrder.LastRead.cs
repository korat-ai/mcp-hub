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
