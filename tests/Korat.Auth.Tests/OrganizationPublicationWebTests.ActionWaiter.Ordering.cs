using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ActionWaiterIgnoresFragmentsOrdinaryResponsesAndWrongReceipts() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var entered = new TaskCompletionSource<MemberActionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = NewStopSignal();
            queue.BeforeReplyReturn = async reply =>
            {
                entered.TrySetResult(reply);
                await resume.Task.WaitAsync(ct);
                return await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
            };
            var active = source.Grain.DispatchSelectedActionAsync(WaiterRequest("77"), ct);
            try
            {
                var original = await entered.Task.WaitAsync(ct);
                var d = original.Dispatch;
                await WaitForOutputStateAsync(source, d.AttemptId, "invoked");
                var bytes = original.Bytes.ToByteArray();
                var session = d.Evidence.SessionId;
                await source.Grain.OnDeliveryAsync(session, bytes[..9], 0, null);
                await source.Grain.OnDeliveryAsync(session, bytes[9..], 0, null);
                await source.Grain.OnDeliveryAsync(session, bytes, 0, null);
                var receipt = MemberActionReceipt.From(original);
                foreach (var stale in new[]
                {
                    d with { AttemptId = Guid.NewGuid() }, d with { ReceiverId = Guid.NewGuid() },
                    d with { RequestId = d.RequestId + 1 }, d with { Generation = Guid.NewGuid() },
                    d with { Evidence = d.Evidence with { Worker = d.Evidence.Worker with { ChangeVersion = Guid.NewGuid() } } }
                })
                    Assert.False(await source.Grain.ReceiveActionAsync(receipt with { Dispatch = stale }));
                Assert.False(await source.Grain.ReceiveActionAsync(receipt with { Bytes = bytes[..9] }));
                var altered = JsonNode.Parse(bytes)!;
                altered["result"] = new JsonObject { ["content"] = new JsonArray() };
                var replacement = MemberActionReply.Bind(d, HttpMcpMessage.Parse(altered.ToJsonString()))!;
                var changed = MemberActionReceipt.From(replacement);
                Assert.NotNull(changed.TryRead());
                Assert.False(await source.Grain.ReceiveActionAsync(changed));
                Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(MemberActionReply.Refused(d))));
                Assert.False(active.IsCompleted);
            }
            finally { resume.TrySetResult(); }
            var result = Assert.IsType<MemberActionResult>(await active.WaitAsync(ct));
            var reply = Assert.Single(queue.OfferedReplies);
            Assert.Equal(reply.Bytes, result.Source.Bytes);
            await queue.ReadReplyAsync((int)reply.Dispatch.RequestId, false);
            Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply)));
            AssertRunbookResult(JsonNode.Parse(result.Bytes.Span)!["result"]);
            queue.AssertReceived(source, (int)reply.Dispatch.RequestId);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionWaiterRechecksAfterTheCallbackAndTheForwardingDecision(bool callbackAccepted) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var ct = source.Token;
            var resume = NewStopSignal();
            var reached = new TaskCompletionSource<MemberActionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (callbackAccepted) queue.Boundary.AfterDecision = _ => resume.Task.WaitAsync(ct);
            queue.BeforeReplyReturn = async reply =>
            {
                if (!callbackAccepted)
                {
                    reached.TrySetResult(reply);
                    await resume.Task.WaitAsync(ct);
                }
                var result = await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
                if (callbackAccepted && result) reached.TrySetResult(reply);
                return result;
            };
            var read = source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct);
            MemberActionDispatch old;
            try
            {
                old = (await reached.Task.WaitAsync(ct)).Dispatch;
                await WaitForOutputStateAsync(source, old.AttemptId, callbackAccepted ? "returned" : "invoked");
                Assert.False(read.IsCompleted);
                await RemoveOutputActionAsync(source);
                AssertReaderWithheld(await source.SelectAsync());
                await source.AllowAsync();
                Assert.False(read.IsCompleted);
            }
            finally { resume.TrySetResult(); }
            Assert.Null(await read.WaitAsync(ct));
            await WaitForOutputStateAsync(source, old.AttemptId, "returned");
            if (callbackAccepted)
                await queue.ReadReplyAsync((int)old.RequestId, false);
            else
                Assert.Equal(old, Assert.Single(queue.DeniedReplies).Dispatch);
            Assert.True(source.Backend.IsAlive);
            var fresh = await ReadThroughSpaceAsync(source, queue, 2);
            Assert.NotEqual(old.PolicyRevision, fresh.Source.Dispatch.PolicyRevision);
            queue.AssertReceived(source, (int)old.RequestId, (int)fresh.Source.Dispatch.RequestId);
        });

    [Fact]
    public Task ActionWaiterSameClientIdOnTwoApplicationsCannotCrossComplete() =>
        WithQueuedEmployeesAsync((first, _, otherApp, _) =>
            WithQueuedConnectionAsync(first, async (one, a) =>
            {
                await WithQueuedConnectionAsync(otherApp, async (two, b) =>
                {
                    Assert.NotEqual(one.Card.Scope.Pin.ApplicationId, two.Card.Scope.Pin.ApplicationId);
                    Assert.Equal(one.Card.Scope.Pin.AccountId, two.Card.Scope.Pin.AccountId);
                    var held = new TaskCompletionSource<MemberActionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = NewStopSignal();
                    a.BeforeReplyReturn = async reply =>
                    {
                        held.TrySetResult(reply);
                        await release.Task.WaitAsync(one.Token);
                        return await one.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
                    };
                    var read = one.Grain.DispatchSelectedActionAsync(WaiterRequest("42"), one.Token);
                    MemberActionResult peer;
                    try
                    {
                        var earlier = await held.Task.WaitAsync(one.Token);
                        b.BeforeReplyReturn = async reply =>
                        {
                            Assert.False(await two.Grain.ReceiveActionAsync(MemberActionReceipt.From(earlier)));
                            Assert.False(await one.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply)));
                            return await two.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));
                        };
                        peer = await ReadThroughSpaceAsync(two, b, "42");
                        Assert.False(read.IsCompleted);
                        Assert.Equal(earlier.Dispatch.RequestId, peer.Source.Dispatch.RequestId);
                        Assert.NotEqual(earlier.Dispatch.AttemptId, peer.Source.Dispatch.AttemptId);
                        b.AssertReceived(two, (int)peer.Source.Dispatch.RequestId);
                    }
                    finally { release.TrySetResult(); }
                    var firstResult = Assert.IsType<MemberActionResult>(await read.WaitAsync(one.Token));
                    await a.ReadReplyAsync((int)firstResult.Source.Dispatch.RequestId, false);
                    Assert.Equal(peer.ClientIdJson, firstResult.ClientIdJson);
                    Assert.NotEqual(peer.Digest, firstResult.Digest);
                    a.AssertReceived(one, (int)firstResult.Source.Dispatch.RequestId);
                });
            }));
}
