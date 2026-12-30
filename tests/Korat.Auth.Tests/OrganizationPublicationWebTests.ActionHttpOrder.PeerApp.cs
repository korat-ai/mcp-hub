using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpPeerAppKeepsItsOwnResponseAfterTargetedRevocation(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async original =>
        {
            const string otherClient = "synthetic-other-editor";
            const string firstRead = """{"content":[{"type":"text","text":"Synthetic other editor guide"}]}""";
            const string nextRead = """{"content":[{"type":"text","text":"Synthetic updated editor guide"}]}""";
            const string replacement = """{"content":[{"type":"text","text":"Synthetic reapproved guide"}]}""";
            var request = WaiterRequest(17);
            var ct = original.Token;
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

                await original.WithPeerAppAsync(otherClient, async other =>
                {
                    var before = original.Member.Opening.Pin;
                    var peer = other.Member.Opening.Pin;
                    Assert.NotSame(original.Client, other.Client);
                    Assert.Equal((ConsentClientId, otherClient), (before.ClientId, peer.ClientId));
                    Assert.NotEqual(before.ApplicationId, peer.ApplicationId);
                    Assert.NotEqual(original.Member.Opening.Consumer, other.Member.Opening.Consumer);
                    AssertSeparateApproval(original, other);
                    Assert.True(await original.Member.Principal.CanDeliverAsync(ct));
                    Assert.True(await other.Member.Principal.CanDeliverAsync(ct));
                    var peerInitialization = Assert.Single(await other.WritesAsync());
                    Assert.NotNull(peerInitialization.ConfirmedAt);

                    // Both applications have finished the same numeric request before the owner acts.
                    other.Source.Transport.OverrideCallResult = firstRead;
                    var ids = new List<int>();
                    var (otherReady, resume) = HoldReadyResponse(other);
                    var reply = AssertSelectedHttpReplyAsync(other, request, ids);
                    try
                    {
                        Assert.Same(otherReady, await Task.WhenAny(otherReady, reply).WaitAsync(ct));
                        var selected = Assert.Single(other.Selected);
                        AssertAppResult(other, selected, firstRead);
                        AssertSeparateSource(held, selected);
                        Assert.Null(await ReadHttpOutputAsync(other, selected));
                        Assert.Empty(original.Output.Offered);
                        Assert.False(pending.IsCompleted);

                        await original.WithReplacementAsync(async fresh =>
                        {
                            var after = fresh.Member.Opening.Pin;
                            AssertSeparateApproval(original, fresh);
                            AssertSeparateApproval(other, fresh);
                            Assert.Equal((before.ClientId, before.ApplicationId, original.Member.Opening.Consumer),
                                (after.ClientId, after.ApplicationId, fresh.Member.Opening.Consumer));
                            Assert.True(await other.Member.Principal.CanDeliverAsync(ct));

                            release.TrySetResult();
                            Assert.Equal((404, 0, 0), (await pending.WaitAsync(ct)).Summary);
                            Assert.Null(await ReadHttpOutputAsync(original, held));
                            Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(original.Output.Offered));
                            Assert.Equal(selected.Bytes.ToByteArray(), Assert.Single(original.Output.Returned));

                            // Reuse both the other application's original session and the caller ID.
                            other.Source.Transport.OverrideCallResult = nextRead;
                            var next = await AssertSelectedHttpReplyAsync(other, request, ids);
                            AssertAppResult(other, next, nextRead);
                            Assert.NotEqual(selected.Source.Dispatch.AttemptId, next.Source.Dispatch.AttemptId);
                            await AssertSelectedHttpTotalsAsync(other, ids);

                            var freshIds = new List<int>();
                            fresh.Source.Transport.OverrideCallResult = replacement;
                            var renewed = await AssertSelectedHttpReplyAsync(fresh, request, freshIds, otherWrites: ids.Count);
                            AssertAppResult(fresh, renewed, replacement);
                            AssertSeparateSource(held, renewed);
                            AssertSeparateSource(selected, renewed);
                            await AssertSelectedHttpTotalsAsync(fresh, freshIds, otherWrites: ids.Count);
                            await CheckPeerInitializationAsync();
                        }, afterRevoke: async () =>
                        {
                            // Make the peer's first write while the original app has no grant.
                            // Reapproval must not be able to mask a temporary loss of peer access.
                            Assert.True(await other.Member.Principal.CanDeliverAsync(ct));
                            Assert.False(reply.IsCompleted);
                            Assert.Empty(original.Output.Offered);
                            resume.TrySetResult();
                            Assert.Same(selected, await reply.WaitAsync(ct));
                            await CheckPeerInitializationAsync();
                            Assert.False(pending.IsCompleted);
                        });
                    }
                    finally
                    {
                        // Drain the receipt even if an assertion failed while both POSTs were held.
                        // Otherwise the queue's teardown assertion masks the original failure.
                        resume.TrySetResult();
                        await reply.WaitAsync(ct);
                    }

                    async Task CheckPeerInitializationAsync() =>
                        Assert.Equivalent(peerInitialization, Assert.Single(await other.WritesAsync(),
                            w => w.AttemptId == peerInitialization.AttemptId), strict: true);
                });

                Assert.Null(await ReadHttpOutputAsync(original, held));
                Assert.Equivalent(initialization, Assert.Single(await original.WritesAsync()), strict: true);
                Assert.Single(original.Dispatches);
                original.Queue.AssertReceived(original.Source, checked((int)held.Source.Dispatch.RequestId));
                await original.Source.ExpectWorkerClosedAsync();
                await original.AssertPeerAsync();
            }
            finally
            {
                release.TrySetResult();
                await pending.WaitAsync(ct);
            }
        });

    private static (Task Ready, TaskCompletionSource Release) HoldReadyResponse(ActionHttpEntry entry)
    {
        var ready = NewStopSignal();
        var release = NewStopSignal();
        entry.AfterDispatch = _ =>
        {
            ready.TrySetResult();
            return release.Task.WaitAsync(entry.Token);
        };
        return (ready.Task, release);
    }

    private static void AssertSeparateApproval(ActionHttpEntry first, ActionHttpEntry second)
    {
        var a = first.Member.Opening.Pin;
        var b = second.Member.Opening.Pin;
        Assert.Equal((first.Member.PublicationId, a.OwnerId, a.AccountId, a.SpaceId, a.ServerId),
            (second.Member.PublicationId, b.OwnerId, b.AccountId, b.SpaceId, b.ServerId));
        Assert.NotEqual(first.Member.RequestId, second.Member.RequestId);
        Assert.NotEqual(a.AuthorizationId, b.AuthorizationId);
        Assert.NotEqual(a.ActivationId, b.ActivationId);
        Assert.NotEqual(a.GrantId, b.GrantId);
        Assert.NotEqual(first.Handle, second.Handle);
    }

    private static void AssertSeparateSource(MemberActionResult first, MemberActionResult second)
    {
        var a = first.Source.Dispatch;
        var b = second.Source.Dispatch;
        Assert.NotEqual(a.AttemptId, b.AttemptId);
        Assert.NotEqual(a.Evidence.ConnectionId, b.Evidence.ConnectionId);
        Assert.NotEqual(a.Evidence.SessionId, b.Evidence.SessionId);
    }

    private static void AssertAppResult(ActionHttpEntry entry, MemberActionResult result, string expected)
    {
        var opening = entry.Member.Opening;
        var pin = opening.Pin;
        var source = result.Source.Dispatch.Evidence;
        Assert.Equal((pin.ActivationId, pin.GrantId, pin.ServerId, opening.Consumer.Value),
            (source.ActivationId, source.GrantId, source.ServerId, source.ConsumerId));
        Assert.Equal(SpaceMcpToolCallReason.Completed, result.Reason);
        var body = JsonNode.Parse(result.Bytes.Span)!;
        Assert.Equal(17, body["id"]!.GetValue<int>());
        Assert.Null(body["error"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), body["result"]));
        Assert.True(JsonNode.DeepEquals(body["result"], JsonNode.Parse(result.Source.Bytes.Span)!["result"]));
    }
}
