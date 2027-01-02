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
    [InlineData(false, "lost-commit")]
    [InlineData(true, "lost-commit")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "expire")]
    [InlineData(true, "expire")]
    [InlineData(false, "withdraw")]
    [InlineData(true, "withdraw")]
    public async Task RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(bool telemetry, string outcome)
    {
        var gate = new OutputCommitPause { LoseAcknowledgement = outcome == "lost-commit" };
        using var cancellation = new CancellationTokenSource();
        await WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ct = entry.Token;
            var card = entry.Source.Card;
            var review = await ReviewActionPolicyAsync(card, card.WriterServices, ct: ct);
            var edit = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            entry.AfterDispatch = _ =>
            {
                gate.Attempt = Assert.Single(entry.Selected).Source.Dispatch.AttemptId;
                return Task.CompletedTask;
            };
            var read = entry.SendAsync();
            MemberActionResult mapped;
            MemberActionOutput pending;
            try
            {
                Assert.Same(gate.Committed.Task, await Task.WhenAny(gate.Committed.Task, read).WaitAsync(ct));
                mapped = await AssertOneActionSourceAsync(entry);
                pending = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, mapped));
                Assert.Equal("pending", pending.State);
                Assert.Null(pending.InvokedAt);
                Assert.Null(pending.FinishedAt);
                Assert.Empty(entry.Output.Offered);
                var unknown = Assert.Single((await entry.WritesAsync()).Where(w => w.ConfirmedAt is null));
                Assert.Equal(pending.ReservationId, unknown.AttemptId);
                await AssertActionPolicyRejectionAsync(SharingFailure.Busy,
                    () => SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct));
                await entry.AssertPeerAsync();
                switch (outcome)
                {
                    case "expire": entry.Clock.Now = entry.Clock.Now.AddDays(1); break;
                    case "cancel": cancellation.Cancel(); break;
                    case "withdraw": await entry.Member.Opening.Withdraw().WaitAsync(ct); break;
                }
            }
            finally { gate.Resume.TrySetResult(); }

            var reply = await read.WaitAsync(ct);
            if (outcome is "expire" or "withdraw") await entry.Source.ExpectWorkerClosedAsync();
            Assert.Single(entry.Dispatches);
            Assert.Single(entry.Queue.OfferedReplies);
            var final = Assert.IsType<MemberActionOutput>(await ReadHttpOutputAsync(entry, mapped));
            Assert.Equal(pending.ReservationId, final.ReservationId);
            Assert.NotNull(final.FinishedAt);
            var writes = await entry.WritesAsync();
            Assert.Equal(2, writes.Length);
            var write = Assert.Single(writes.Where(w => w.AttemptId == final.ReservationId));
            if (outcome == "return")
            {
                Assert.Equal(200, reply.Status);
                Assert.Equal(mapped.Bytes.ToByteArray(), reply.Content);
                Assert.Equal(reply.Content, Assert.Single(entry.Output.Offered));
                Assert.Equal(reply.Content, Assert.Single(entry.Output.Returned));
                Assert.Equal("returned", final.State);
                Assert.NotNull(final.InvokedAt);
                Assert.NotNull(write.ConfirmedAt);
            }
            else
            {
                Assert.Equal((404, 0, 0), reply.Summary);
                Assert.Empty(entry.Output.Offered);
                Assert.Empty(entry.Output.Returned);
                Assert.Equal("skipped", final.State);
                Assert.Null(final.InvokedAt);
                Assert.Null(write.ConfirmedAt);
            }
            if (outcome is not ("expire" or "withdraw"))
                await SaveActionPolicyAsync(card, card.WriterServices, edit, ct: ct);
        }, datedAccess: outcome == "expire", readerObserver: gate, beforeReaderEntry: app => app.Use(async (context, next) =>
        {
            if (outcome == "cancel" && context.Request.Headers[ActionHttpOutputProbe.Header] == "true")
                context.RequestAborted = cancellation.Token;
            await next(context);
        }));
    }
}
