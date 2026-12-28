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
    [InlineData(false, "remove")]
    [InlineData(true, "remove")]
    [InlineData(false, "restore")]
    [InlineData(true, "restore")]
    [InlineData(false, "close")]
    [InlineData(true, "close")]
    [InlineData(false, "withdraw")]
    [InlineData(true, "withdraw")]
    [InlineData(false, "generation")]
    [InlineData(true, "generation")]
    public Task RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(bool telemetry, string change) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var source = entry.Source;
            var ct = entry.Token;
            var stopped = NewStopSignal();
            var release = NewStopSignal();
            entry.AfterDispatch = _ =>
            {
                stopped.TrySetResult();
                return release.Task.WaitAsync(ct);
            };
            var read = entry.SendAsync();
            MemberActionResult mapped;
            try
            {
                Assert.Same(stopped.Task, await Task.WhenAny(stopped.Task, read).WaitAsync(ct));
                mapped = await AssertOneActionSourceAsync(entry);
                Assert.Single(await entry.WritesAsync());
                Assert.Empty(entry.Output.Offered);
                switch (change)
                {
                    case "withdraw":
                        await entry.Member.Opening.Withdraw().WaitAsync(ct);
                        break;
                    case "close":
                        await source.CloseForIdleAsync();
                        break;
                    case "generation":
                        await source.NotifyAsync();
                        break;
                    default:
                        await RemoveOutputActionAsync(source);
                        AssertReaderWithheld(await source.SelectAsync());
                        if (change == "restore") await source.AllowAsync();
                        break;
                }
                await entry.AssertPeerAsync();
                Assert.False(read.IsCompleted);
            }
            finally { release.TrySetResult(); }
            Assert.Equal((404, 0, 0), (await read.WaitAsync(ct)).Summary);
            Assert.Single(await entry.WritesAsync());
            Assert.Empty(entry.Output.Offered);
            Assert.Empty(entry.Output.Returned);
            Assert.Single(entry.Dispatches);
            Assert.Null(await ReadHttpOutputAsync(entry, mapped));
            if (change == "withdraw") await source.ExpectWorkerClosedAsync();
            if (change != "restore") return;

            // Same client request ID, fresh decision. Only this second result may be sent.
            var next = await entry.SendAsync();
            Assert.Equal(200, next.Status);
            Assert.Equal(2, entry.Selected.Count);
            var fresh = entry.Selected.Last();
            Assert.NotEqual(mapped.Source.Dispatch.PolicyRevision, fresh.Source.Dispatch.PolicyRevision);
            Assert.NotEqual(mapped.Source.Dispatch.AttemptId, fresh.Source.Dispatch.AttemptId);
            await entry.Queue.ReadReplyAsync((int)fresh.Source.Dispatch.RequestId, false);
            entry.Queue.AssertReceived(source, (int)mapped.Source.Dispatch.RequestId, (int)fresh.Source.Dispatch.RequestId);
            Assert.Equal(fresh.Bytes.ToByteArray(), Assert.Single(entry.Output.Returned));
            Assert.Equal("returned", (await ReadHttpOutputAsync(entry, fresh))?.State);
            Assert.Null(await ReadHttpOutputAsync(entry, mapped));
        });

    private static async Task<MemberActionResult> AssertOneActionSourceAsync(ActionHttpEntry entry)
    {
        var result = Assert.Single(entry.Selected);
        Assert.False(result.Source.IsRefusal);
        Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), Assert.Single(entry.Dispatches));
        var dispatch = result.Source.Dispatch;
        var id = checked((int)dispatch.RequestId);
        await entry.Queue.ReadReplyAsync(id, false);
        await AssertStartedAsync(entry.Source, dispatch);
        entry.Queue.AssertReceived(entry.Source, id);
        Assert.Equal(dispatch, Assert.Single(entry.Queue.OfferedReplies).Dispatch);
        Assert.Equal(dispatch, Assert.Single(entry.Queue.ReturnedReplies).Dispatch);
        return result;
    }

    private static async Task<MemberActionOutput?> ReadHttpOutputAsync(ActionHttpEntry entry, MemberActionResult result)
    {
        await using var observer = Database(entry.Writer);
        var attempt = result.Source.Dispatch.AttemptId;
        var row = await observer.Set<MemberActionOutput>().AsNoTracking()
            .SingleOrDefaultAsync(o => o.AttemptId == attempt && o.Stage == "http", entry.Token);
        if (row is null) return null;
        var write = Assert.Single((await entry.WritesAsync()).Where(w => w.AttemptId == row.ReservationId));
        Assert.Equal(write.Handle, entry.Handle);
        Assert.Equal(write.ReservedAt, row.ReservedAt);
        Assert.Equal(write.ActivationId, row.ActivationId);
        Assert.Equal(write.GrantId, row.GrantId);
        Assert.Equal(result.Digest, row.Digest);
        return row;
    }
}
