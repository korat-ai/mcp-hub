using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

// Server-to-server only. Public JSON and ToString expose none of either response.
[GenerateSerializer]
public sealed record MemberToolDispatch
{
    [Id(0)] internal SpaceMcpToolCallResult? ServiceResult { get; init; }
    [Id(1)] internal MemberActionReceipt? Receipt { get; init; }
    [Id(2)] internal string? ClientIdJson { get; init; }
    [Id(3)] internal byte[]? MappedBytes { get; init; }
    [Id(4)] internal SpaceMcpToolCallReason? Reason { get; init; }
    [Id(5)] internal string? Digest { get; init; }
    [Id(6)] internal string? RequestBinding { get; init; }

    internal SpaceMcpToolCallResult? Ordinary =>
        Receipt is null && ClientIdJson is null && MappedBytes is null && Reason is null &&
        Digest is null && RequestBinding is null ? ServiceResult : null;

    internal static MemberToolDispatch FromOrdinary(SpaceMcpToolCallResult result) => new() { ServiceResult = result };
    internal static MemberToolDispatch Withheld() => new();
    internal static MemberToolDispatch FromSelected(MemberActionResult result) => new()
    {
        Receipt = MemberActionReceipt.From(result.Source), ClientIdJson = result.ClientIdJson,
        MappedBytes = result.Bytes.ToByteArray(), Reason = result.Reason, Digest = result.Digest,
        RequestBinding = result.RequestBinding
    };

    internal static bool IsSelectedRequest(JsonObject root) =>
        root["jsonrpc"]?.GetValue<string>() == "2.0" && !root.ContainsKey("result") && !root.ContainsKey("error") &&
        root["id"] is JsonValue id && (id.TryGetValue<string>(out _) || id.TryGetValue<long>(out _)) &&
        root["method"]?.GetValue<string>() == "tools/call" && root["params"] is JsonObject parameters &&
        parameters["name"]?.GetValue<string>() is { Length: > 0 } &&
        (!parameters.ContainsKey("arguments") || parameters["arguments"] is JsonObject);

    internal MemberActionResult? ReadSelected(string jsonRpc)
    {
        if (ServiceResult is not null || Receipt is null || MappedBytes is null ||
            ClientIdJson is null || Reason is null || Digest is null || RequestBinding is null) return null;
        try
        {
            if (JsonNode.Parse(jsonRpc, documentOptions: MemberToolDefinitions.StrictJson) is not JsonObject request ||
                !IsSelectedRequest(request) || Receipt.TryRead() is not { } reply) return null;
            var mapped = MemberActionResult.Map(reply, JsonRpcMessage.Parse(jsonRpc));
            return mapped is not null && mapped.ClientIdJson == ClientIdJson && mapped.Reason == Reason &&
                mapped.Digest == Digest && mapped.RequestBinding == RequestBinding &&
                mapped.Bytes.Span.SequenceEqual(MappedBytes) ? mapped : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    public override string ToString() => nameof(MemberToolDispatch);
}
