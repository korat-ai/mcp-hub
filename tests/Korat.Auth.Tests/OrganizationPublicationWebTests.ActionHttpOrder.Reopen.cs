using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession(bool telemetry, bool originalFirst) =>
        WithActionHttpEntryAsync(telemetry, async original =>
        {
            const string updated = """{"content":[{"type":"text","text":"Synthetic guide after reconnect"}]}""";
            var ct = original.Token;
            var request = WaiterRequest(17);
            var initialization = Assert.Single(await original.WritesAsync());
            Assert.NotNull(initialization.ConfirmedAt);
            var (ready, release) = HoldReadyResponse(original);
            var pending = original.SendAsync(request);
            try
            {
                Assert.Same(ready, await Task.WhenAny(ready, pending).WaitAsync(ct));
                var held = await AssertOneActionSourceAsync(original);
                AssertAppResult(original, held, RunbookResult);
                Assert.Null(await ReadHttpOutputAsync(original, held));
                await original.Source.CloseForIdleAsync();
                Assert.True(await original.Member.Principal.CanDeliverAsync(ct));
                await original.WithSameApprovalAsync(async fresh =>
                {
                    Assert.Same(original.Member, fresh.Member);
                    Assert.NotEqual(original.Handle, fresh.Handle);
                    Assert.NotNull(Assert.Single(await fresh.WritesAsync()).ConfirmedAt);
                    fresh.Source.Transport.OverrideCallResult = updated;
                    var (nextReady, resume) = HoldReadyResponse(fresh);
                    var reply = AssertSelectedHttpReplyAsync(fresh, request, []);
                    try
                    {
                        Assert.Same(nextReady, await Task.WhenAny(nextReady, reply).WaitAsync(ct));
                        var selected = Assert.Single(fresh.Selected);
                        AssertAppResult(fresh, selected, updated);
                        AssertSeparateSource(held, selected);
                        var oldCall = held.Source.Dispatch;
                        var newCall = selected.Source.Dispatch;
                        Assert.Equal(oldCall.RequestId, newCall.RequestId);
                        Assert.Equal((oldCall.Evidence.ActivationId, oldCall.Evidence.GrantId, oldCall.Evidence.Worker.ActivationVersion),
                            (newCall.Evidence.ActivationId, newCall.Evidence.GrantId, newCall.Evidence.Worker.ActivationVersion));
                        Assert.False(pending.IsCompleted);
                        Assert.Empty(original.Output.Offered);
                        if (originalFirst)
                        {
                            await DiscardOriginalAsync();
                            Assert.Empty(original.Output.Offered);
                            Assert.Empty(original.Output.Returned);
                            Assert.Null(await ReadHttpOutputAsync(fresh, selected));
                            Assert.False(reply.IsCompleted);
                        }
                        resume.TrySetResult();
                        Assert.Same(selected, await reply.WaitAsync(ct));
                        if (!originalFirst)
                        {
                            Assert.False(pending.IsCompleted);
                            await DiscardOriginalAsync();
                        }

                        Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(original.Output.Offered));
                        Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(original.Output.Returned));
                        await using var observer = Database(original.Writer);
                        var starts = await observer.Set<MemberActionStart>().AsNoTracking()
                            .Where(s => s.ActivationId == oldCall.Evidence.ActivationId).ToListAsync(ct);
                        Assert.Equal(2, starts.Count);
                        foreach (var call in new[] { oldCall, newCall })
                        {
                            var start = Assert.Single(starts, s => s.AttemptId == call.AttemptId);
                            Assert.Equal("started", start.State);
                            Assert.Equal(call.RequestId, start.RequestId);
                        }
                        Assert.NotEqual(starts[0].SessionId, starts[1].SessionId);
                        Assert.Single(fresh.Dispatches);
                        await fresh.AssertPeerAsync();
                    }
                    finally
                    {
                        resume.TrySetResult();
                        await reply.WaitAsync(ct);
                    }
                });

                async Task DiscardOriginalAsync()
                {
                    release.TrySetResult();
                    Assert.Equal((404, 0, 0), (await pending.WaitAsync(ct)).Summary);
                    Assert.Null(await ReadHttpOutputAsync(original, held));
                    Assert.Equal(initialization.AttemptId, Assert.Single(await original.WritesAsync()).AttemptId);
                    Assert.Single(original.Dispatches);
                    original.Queue.AssertReceived(original.Source, checked((int)held.Source.Dispatch.RequestId));
                }
            }
            finally
            {
                release.TrySetResult();
                await pending.WaitAsync(ct);
            }
        });
}
