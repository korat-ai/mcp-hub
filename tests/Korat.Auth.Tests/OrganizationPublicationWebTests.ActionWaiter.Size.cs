using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Match the transport's canonical error envelope. The HTTP body omits the
    // final LF which is part of the typed reply and its digest.
    private static JsonObject SizedActionError(int? id, int lineBytes)
    {
        var error = SourceActionError();
        error["data"] = "";
        var envelope = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error.DeepClone() };
        error["data"] = new string('x', lineBytes - Encoding.UTF8.GetByteCount(envelope.ToJsonString()) - 1);
        return error;
    }

    [Theory]
    [InlineData(1024 * 1024 + 1)] // the HTTP body alone fits
    [InlineData(2 * 1024 * 1024)]
    public Task ActionWaiterOversizedReplyCompletesWithOnlyTheMatchingRefusal(int lineBytes) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            source.Transport.OverrideCallError = id => SizedActionError(id, lineBytes);
            var result = Assert.IsType<MemberActionResult>(
                await source.Grain.DispatchSelectedActionAsync(ReadRunbook, source.Token).WaitAsync(source.Token));
            var dispatch = result.Source.Dispatch;
            var expected = MemberActionReply.Refused(dispatch);
            Assert.True(result.Source.IsRefusal);
            Assert.Equal(expected.Bytes, result.Source.Bytes);
            Assert.Equal(expected.Digest(), result.Source.Digest());
            Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
            AssertEmployeeCatalogError(JsonNode.Parse(result.Bytes.Span)!, 2, -32000, "The observed tool is unavailable.");
            await queue.ReplyAsync((int)dispatch.RequestId, allowed: false);
            Assert.Equal(expected.Bytes, Assert.Single(queue.OfferedReplies).Bytes);
            Assert.Equal(dispatch, Assert.Single(queue.ReturnedReplies).Dispatch);
            Assert.Empty(queue.DeniedReplies);
            await AssertStartedAsync(source, dispatch);
            Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                .AnyAsync(row => row.AttemptId == dispatch.AttemptId, source.Token));
            queue.AssertReceived(source, (int)dispatch.RequestId);

            source.Transport.OverrideCallError = null;
            var fresh = await ReadThroughSpaceAsync(source, queue, 2);
            Assert.Equal(dispatch.Evidence.Worker, fresh.Source.Dispatch.Evidence.Worker);
            Assert.NotEqual(dispatch.AttemptId, fresh.Source.Dispatch.AttemptId);
            queue.AssertReceived(source, (int)dispatch.RequestId, (int)fresh.Source.Dispatch.RequestId);
            Assert.Equal(2, queue.OfferedReplies.Count);
        });

    [Fact]
    public Task ActionWaiterExactLocalLimitStillRequiresRoomForTheTransferHeader() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            const int limit = 1024 * 1024;
            source.Transport.OverrideCallError = id => SizedActionError(id, limit);
            var result = await ReadThroughSpaceAsync(source, queue, 2, error: true);
            var original = result.Source;
            Assert.Equal(limit, original.Bytes.Length);
            Assert.Equal(original.Bytes, MemberActionReceipt.From(original).TryRead()!.Bytes);
            var packet = new MemberReplyPacket(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), original);
            Assert.Throws<InvalidOperationException>(() => packet.Encode());

            // A valid success body over the bound must not reach an Orleans call,
            // even if a caller bypasses the normal worker check.
            var root = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = original.Dispatch.RequestId,
                ["result"] = new JsonObject { ["document"] = new string('y', 2 * limit) }
            };
            var big = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(original.Dispatch, new HttpMcpMessage(root)));
            Assert.Throws<InvalidOperationException>(() => MemberActionReceipt.From(big));
            queue.AssertReceived(source, (int)original.Dispatch.RequestId);
        });

    [SkippableFact]
    public Task ActionWaiterRemoteOversizeDoesNotPublishARefusalOrReserveOutput() =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            var ticket = await QueuedTicketAsync(source);
            var body = QueuedOffer(ticket, 751);
            var packet = QueuedOffer(ticket, 752);
            source.Transport.OverrideCallError = id => SizedActionError(id, id == 751 ? 2 * 1024 * 1024 : 1024 * 1024);
            await queue.SendAsync(body);
            await queue.SendAsync(packet);
            // FIFO barrier: both reads had to finish before this one started.
            // Do not give a silent remote withhold a replacement callback.
            var fresh = QueuedOffer(ticket, 753);
            queue.HoldResponse = (id, _) =>
            {
                if (id == fresh.RequestId) source.Transport.OverrideCallError = null;
                return Task.CompletedTask;
            };
            await queue.SendAsync(fresh);
            await queue.ReplyAsync(753, allowed: true);
            Assert.Equal(fresh, (await wire.ReadPacketAsync(source.Token)).Reply.Dispatch);
            wire.AssertNoPacket();
            Assert.Equal(fresh, Assert.Single(queue.OfferedReplies).Dispatch);
            foreach (var attempt in new[] { body, packet })
            {
                await AssertStartedAsync(source, attempt);
                Assert.False(await source.Card.Db.Set<MemberActionOutput>().AsNoTracking()
                    .AnyAsync(row => row.AttemptId == attempt.AttemptId, source.Token));
                Assert.False(await source.Card.Db.Set<MemberTransferAttempt>().AsNoTracking()
                    .AnyAsync(row => row.ActionId == attempt.AttemptId, source.Token));
            }
            queue.AssertReceived(source, 751, 752, 753);
        });
}
