using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

// This result never enters the ordinary string response or telemetry path.
// A subsequent HTTP decision must be bound to both the original receipt
// and the exact reframed bytes it is about to write.
internal sealed class MemberActionResult
{
    internal MemberActionReply Source { get; }
    internal string ClientIdJson { get; }
    internal ByteString Bytes { get; }
    internal SpaceMcpToolCallReason Reason { get; }
    internal string Digest { get; }

    internal string RequestBinding { get; }
    internal string ServerId => Source.Dispatch.Evidence.ServerId;
    internal string ToolId => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Source.Dispatch.Evidence.ToolName)));

    private MemberActionResult(MemberActionReply source, JsonRpcMessage request, string body, SpaceMcpToolCallReason reason)
    {
        Source = source;
        ClientIdJson = request.Id!.ToJsonString();
        Bytes = ByteString.CopyFromUtf8(body);
        Reason = reason;
        Digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Receipt = source.Digest(), source.IsRefusal, ClientIdJson, Reason,
            Body = Convert.ToHexString(SHA256.HashData(Bytes.Span))
        })));
        RequestBinding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Digest, Request = request.Raw() })));
    }

    internal static MemberActionResult? Map(MemberActionReply source, JsonRpcMessage request)
    {
        if (request.Id is not JsonValue id) return null;
        var response = JsonNode.Parse(source.Bytes.Span, documentOptions: MemberToolDefinitions.StrictJson);
        if (response?["error"] is JsonObject error)
        {
            var mapped = new JsonObject
            {
                ["code"] = error["code"]!.DeepClone(),
                ["message"] = error["message"]!.DeepClone()
            };
            // An explicit JSON null differs from an absent error.data.
            if (error.TryGetPropertyValue("data", out var data)) mapped["data"] = data?.DeepClone();
            var envelope = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = mapped };
            return new(source, request, envelope.ToJsonString(), source.IsRefusal
                ? SpaceMcpToolCallReason.GrantUnavailable : SpaceMcpToolCallReason.BackendError);
        }
        if (source.IsRefusal || response?["result"] is not JsonObject) return null;
        var (body, reason) = SpaceMcpAggregatorGrain.ReframeToolResponse(request,
            source.Dispatch.Evidence.ServerId, JsonRpcMessage.Parse(source.Bytes.ToStringUtf8()));
        return reason is SpaceMcpToolCallReason.Completed or SpaceMcpToolCallReason.BackendError
            ? new(source, request, body, reason) : null;
    }

    public override string ToString() => nameof(MemberActionResult);
}
