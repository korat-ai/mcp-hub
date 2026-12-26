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

    private MemberActionResult(MemberActionReply source, string clientIdJson, string body, SpaceMcpToolCallReason reason)
    {
        Source = source;
        ClientIdJson = clientIdJson;
        Bytes = ByteString.CopyFromUtf8(body);
        Reason = reason;
        Digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Receipt = source.Digest(), source.IsRefusal, ClientIdJson, Reason,
            Body = Convert.ToHexString(SHA256.HashData(Bytes.Span))
        })));
    }

    internal static MemberActionResult? Map(MemberActionReply source, JsonRpcMessage request)
    {
        if (request.Id is not JsonValue id) return null;
        var response = JsonNode.Parse(source.Bytes.Span, documentOptions: MemberToolDefinitions.StrictJson);
        var original = id.ToJsonString();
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
            return new(source, original, envelope.ToJsonString(), source.IsRefusal
                ? SpaceMcpToolCallReason.GrantUnavailable : SpaceMcpToolCallReason.BackendError);
        }
        if (source.IsRefusal || response?["result"] is not JsonObject) return null;
        var (body, reason) = SpaceMcpAggregatorGrain.ReframeToolResponse(request,
            source.Dispatch.Evidence.ServerId, JsonRpcMessage.Parse(source.Bytes.ToStringUtf8()));
        return reason is SpaceMcpToolCallReason.Completed or SpaceMcpToolCallReason.BackendError
            ? new(source, original, body, reason) : null;
    }

    public override string ToString() => nameof(MemberActionResult);
}
