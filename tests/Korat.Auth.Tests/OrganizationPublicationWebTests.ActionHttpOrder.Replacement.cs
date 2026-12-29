using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse(bool telemetry, bool originalFirst) =>
        WithActionHttpEntryAsync(telemetry, async original =>
        {
            var ct = original.Token;
            var stopped = NewStopSignal();
            var release = NewStopSignal();
            original.AfterDispatch = _ =>
            {
                stopped.TrySetResult();
                return release.Task.WaitAsync(ct);
            };
            var request = WaiterRequest(17);
            var initialization = Assert.Single(await original.WritesAsync());
            Assert.NotNull(initialization.ConfirmedAt);
            MemberActionResult held;
            var pending = original.SendAsync(request);
            try
            {
                Assert.Same(stopped.Task, await Task.WhenAny(stopped.Task, pending).WaitAsync(ct));
                held = await AssertOneActionSourceAsync(original);
                var oldBody = JsonNode.Parse(held.Bytes.Span)!;
                Assert.Equal(17, oldBody["id"]!.GetValue<int>());
                AssertRunbookResult(oldBody["result"]);
                Assert.Equal(initialization.AttemptId, Assert.Single(await original.WritesAsync()).AttemptId);
                Assert.Null(await ReadHttpOutputAsync(original, held));
                Assert.Empty(original.Output.Offered);

                await original.WithReplacementAsync(async fresh =>
                {
                    var before = original.Member.Opening.Pin;
                    var after = fresh.Member.Opening.Pin;
                    Assert.Equal(original.Member.Opening.Consumer, fresh.Member.Opening.Consumer);
                    Assert.Equal((before.AccountId, before.ApplicationId, before.ClientId, before.SpaceId, before.ServerId),
                        (after.AccountId, after.ApplicationId, after.ClientId, after.SpaceId, after.ServerId));
                    Assert.NotEqual(before.GrantId, after.GrantId);
                    Assert.NotEqual(before.ActivationId, after.ActivationId);
                    Assert.NotEqual(original.Handle, fresh.Handle);
                    await fresh.AssertPeerAsync();

                    // Both calls use the same JSON-RPC ID. Only the replacement may write a body.
                    const string replacement = """{"content":[{"type":"text","text":"Synthetic replacement guide"}]}""";
                    fresh.Source.Transport.OverrideCallResult = replacement;
                    var ids = new List<int>();
                    var ready = NewStopSignal();
                    var resume = NewStopSignal();
                    fresh.AfterDispatch = _ =>
                    {
                        ready.TrySetResult();
                        return resume.Task.WaitAsync(ct);
                    };
                    var reply = AssertSelectedHttpReplyAsync(fresh, request, ids);
                    try
                    {
                        Assert.Same(ready.Task, await Task.WhenAny(ready.Task, reply).WaitAsync(ct));
                        var selected = Assert.Single(fresh.Selected);
                        Assert.False(pending.IsCompleted);
                        Assert.False(reply.IsCompleted);
                        if (originalFirst)
                        {
                            // Both requests are live with id 17. Discard the stale result before
                            // letting the replacement enter HTTP admission.
                            release.TrySetResult();
                            Assert.Equal((404, 0, 0), (await pending.WaitAsync(ct)).Summary);
                            Assert.Null(await ReadHttpOutputAsync(original, held));
                            Assert.Null(await ReadHttpOutputAsync(fresh, selected));
                            Assert.Empty(original.Output.Offered);
                            Assert.Empty(original.Output.Returned);
                            Assert.False(reply.IsCompleted);
                        }
                    }
                    finally { resume.TrySetResult(); }
                    var result = await reply.WaitAsync(ct);
                    var body = JsonNode.Parse(result.Bytes.Span)!;
                    Assert.Equal(17, body["id"]!.GetValue<int>());
                    Assert.Null(body["error"]);
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(replacement), body["result"]));
                    Assert.NotEqual(held.Source.Dispatch.AttemptId, result.Source.Dispatch.AttemptId);
                    var oldSource = held.Source.Dispatch.Evidence;
                    var newSource = result.Source.Dispatch.Evidence;
                    Assert.Equal((before.ActivationId, before.GrantId), (oldSource.ActivationId, oldSource.GrantId));
                    Assert.Equal((after.ActivationId, after.GrantId), (newSource.ActivationId, newSource.GrantId));
                    Assert.NotEqual(oldSource.ConnectionId, newSource.ConnectionId);
                    Assert.NotEqual(oldSource.SessionId, newSource.SessionId);
                    if (!originalFirst)
                    {
                        Assert.False(pending.IsCompleted);
                        release.TrySetResult();
                        Assert.Equal((404, 0, 0), (await pending.WaitAsync(ct)).Summary);
                    }

                    // The shared output probe covers both POSTs, even a stale write lost before client delivery.
                    Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(original.Output.Offered));
                    Assert.Equal(result.Bytes.ToByteArray(), Assert.Single(original.Output.Returned));
                    await AssertSelectedHttpTotalsAsync(fresh, ids);
                });
            }
            finally { release.TrySetResult(); }
            Assert.Null(await ReadHttpOutputAsync(original, held));
            Assert.Equal(initialization.AttemptId, Assert.Single(await original.WritesAsync()).AttemptId);
            Assert.Single(original.Dispatches);
            original.Queue.AssertReceived(original.Source, checked((int)held.Source.Dispatch.RequestId));
            await original.Source.ExpectWorkerClosedAsync();
            await original.AssertPeerAsync();
        });
}
