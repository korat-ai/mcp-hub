using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private static string WaiterRequest(JsonNode id)
    {
        var request = JsonNode.Parse(ReadRunbook)!;
        request["id"] = id;
        return request.ToJsonString();
    }

    private static void ConnectActionReceiver(InstalledConnection source, QueuedReads queue) =>
        queue.BeforeReplyReturn = reply => source.Grain.ReceiveActionAsync(MemberActionReceipt.From(reply));

    private static async Task<MemberActionResult> ReadThroughSpaceAsync(InstalledConnection source, QueuedReads queue,
        JsonNode clientId, bool error = false)
    {
        var json = WaiterRequest(clientId);
        var result = Assert.IsType<MemberActionResult>(
            await source.Grain.DispatchSelectedActionAsync(json, source.Token).WaitAsync(source.Token));
        Assert.False(result.Source.IsRefusal);
        var offer = result.Source.Dispatch;
        var original = await queue.ReadReplyAsync(checked((int)offer.RequestId), false);
        Assert.Equal(offer.RequestId, original["id"]!.GetValue<long>());
        Assert.Equal(clientId.ToJsonString(), result.ClientIdJson);
        Assert.Equal("{}", JsonSerializer.Serialize(result));
        Assert.Equal(nameof(MemberActionResult), result.ToString());
        var mapped = JsonNode.Parse(result.Bytes.Span)!;
        Assert.Equal(result.ClientIdJson, mapped["id"]!.ToJsonString());
        Assert.Equal(error ? SpaceMcpToolCallReason.BackendError : SpaceMcpToolCallReason.Completed, result.Reason);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Receipt = result.Source.Digest(), result.Source.IsRefusal, result.ClientIdJson, result.Reason,
            Body = Convert.ToHexString(SHA256.HashData(result.Bytes.Span))
        }))), result.Digest);
        Assert.NotEqual(result.Source.Digest(), result.Digest);
        Assert.DoesNotContain(offer.AttemptId.ToString(), result.Bytes.ToStringUtf8());
        Assert.DoesNotContain(offer.AdmissionDigest, result.Bytes.ToStringUtf8());
        if (!error) AssertRunbookResult(mapped["result"]);
        else Assert.True(JsonNode.DeepEquals(original["error"], mapped["error"]));
        await AssertStartedAsync(source, offer);
        queue.AssertNoOrdinaryReply();
        return result;
    }

    [Fact]
    public Task ActionWaiterAcceptsOnlyTypedSourceAndBindsTheClientId() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            var first = await ReadThroughSpaceAsync(source, queue, "17");
            var second = await ReadThroughSpaceAsync(source, queue, 17);
            Assert.Equal("\"17\"", first.ClientIdJson);
            Assert.Equal("17", second.ClientIdJson);
            Assert.NotEqual(first.Source.Dispatch.RequestId, second.Source.Dispatch.RequestId);
            Assert.NotEqual(first.Source.Dispatch.AttemptId, second.Source.Dispatch.AttemptId);
            Assert.NotEqual(first.Digest, second.Digest);
            Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(first.Source)));
            await WaitForOutputStateAsync(source, second.Source.Dispatch.AttemptId, "returned");
            queue.AssertReceived(source, (int)first.Source.Dispatch.RequestId, (int)second.Source.Dispatch.RequestId);
            Assert.Equal(2, queue.ReturnedReplies.Count);
        });

    [Theory]
    [InlineData("absent")]
    [InlineData("null")]
    [InlineData("nested")]
    public Task ActionWaiterPreservesTheExactErrorData(string kind) =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            var error = SourceActionError();
            if (kind == "absent") error.Remove("data");
            if (kind == "null") error["data"] = null;
            if (kind == "nested") error["data"] = new JsonObject { ["value"] = new JsonArray(1, null, "test") };
            source.Transport.OverrideCallError = _ => error.DeepClone().AsObject();
            ConnectActionReceiver(source, queue);
            var result = await ReadThroughSpaceAsync(source, queue, "same-request", error: true);
            var mapped = JsonNode.Parse(result.Bytes.Span)!;
            Assert.True(JsonNode.DeepEquals(error, mapped["error"]));
            Assert.Equal(kind != "absent", mapped["error"]!.AsObject().ContainsKey("data"));
            Assert.Null(mapped["result"]);
            queue.AssertReceived(source, (int)result.Source.Dispatch.RequestId);
        });

    [Fact]
    public Task ActionWaiterBindsTheRewrittenResourceAndPreservesTheReceipt() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            const string uri = "docs://fixture/a%2Fb?q=100%25#part";
            var result = new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "resource_link", ["name"] = "Runbook", ["uri"] = uri },
                    new JsonObject { ["type"] = "text", ["text"] = uri }
                }
            };
            source.Transport.OverrideCallResult = result.ToJsonString();
            ConnectActionReceiver(source, queue);
            var action = Assert.IsType<MemberActionResult>(await source.Grain.DispatchSelectedActionAsync(
                WaiterRequest("resource"), source.Token).WaitAsync(source.Token));
            var dispatch = action.Source.Dispatch;
            var origin = await queue.ReadReplyAsync((int)dispatch.RequestId, false);
            Assert.True(JsonNode.DeepEquals(result, origin["result"]));
            Assert.True(JsonNode.DeepEquals(origin, JsonNode.Parse(action.Source.Bytes.Span)));
            var mapped = JsonNode.Parse(action.Bytes.Span)!;
            Assert.Equal("resource", mapped["id"]!.GetValue<string>());
            result["content"]![0]!["uri"] = McpContentCatalog.WrapResourceUri(source.Admission.Pin.ServerId, uri);
            Assert.True(JsonNode.DeepEquals(result, mapped["result"]));
            Assert.NotEqual(action.Source.Digest(), action.Digest);
            await AssertStartedAsync(source, dispatch);
            queue.AssertReceived(source, (int)dispatch.RequestId);
            queue.AssertNoOrdinaryReply();
        });

    [Fact]
    public Task ActionWaiterLeavesThePublicDispatchersClosedAndRejectsInvalidRequests() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            var ct = source.Token;
            var request = JsonNode.Parse(ReadRunbook)!;
            Assert.Equal(EmployeeCatalogPublicName(EmployeeCatalogRead), request["params"]!["name"]!.GetValue<string>());
            await AssertEmployeeCatalogSelectedAsync(source, EmployeeCatalogRead);
            Assert.Null(await source.Grain.DispatchSelectedActionAsync(ReadRunbook, ct, DateTimeOffset.UtcNow));
            foreach (var invalid in new[] { "null", "true", "1.25", "{}", "[]" })
            {
                request["id"] = JsonNode.Parse(invalid);
                Assert.Null(await source.Grain.DispatchSelectedActionAsync(request.ToJsonString(), ct));
            }
            request["id"] = 2;
            request["params"]!["arguments"] = "invalid";
            Assert.Null(await source.Grain.DispatchSelectedActionAsync(request.ToJsonString(), ct));
            queue.AssertReceived(source);
            Assert.Empty(queue.OfferedReplies);
            var valid = await ReadThroughSpaceAsync(source, queue, 2);
            queue.AssertReceived(source, (int)valid.Source.Dispatch.RequestId);
        });

    [SkippableFact]
    public Task ActionWaiterAcceptsTheClaimedRemoteReplyOnce() =>
        WithActionTransferAsync(async (source, queue, wire) =>
        {
            ConnectActionReceiver(source, queue);
            var result = await ReadThroughSpaceAsync(source, queue, "remote-request");
            var packet = await wire.ReadPacketAsync(source.Token);
            var d = result.Source.Dispatch;
            Assert.Equal(d, packet.Reply.Dispatch);
            Assert.Equal(result.Source.Digest(), packet.Reply.Digest());
            var settled = await WaitForActionTransferAsync(source, d.AttemptId, r => r.FinishedAt.HasValue);
            Assert.False(settled.Withheld);
            await AssertTransferBindingAsync(source, packet, settled, "returned", "returned");
            Assert.False(await source.Grain.ReceiveActionAsync(MemberActionReceipt.From(result.Source)));
            queue.AssertReceived(source, (int)d.RequestId);
            wire.AssertNoPacket();
        });
}
