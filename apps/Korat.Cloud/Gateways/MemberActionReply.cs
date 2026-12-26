using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Mcp.Http;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

// A restricted output never uses a stream of untyped bytes. Only the exact
// receiver for this backend may implement this additional callback.
internal interface IMemberActionReplyWriter
{
    Task<bool> WriteReplyAsync(MemberActionReply reply);
}

internal sealed class MemberActionReply
{
    internal MemberActionDispatch Dispatch { get; }
    internal ByteString Bytes { get; }
    internal bool IsRefusal { get; }

    private MemberActionReply(MemberActionDispatch dispatch, HttpMcpMessage message, bool refusal)
    {
        Dispatch = dispatch;
        Bytes = ByteString.CopyFromUtf8(message.Root.ToJsonString() + "\n");
        IsRefusal = refusal;
    }

    internal static MemberActionReply Refused(MemberActionDispatch dispatch) =>
        new(dispatch, HttpMcpMessage.Error(JsonValue.Create(dispatch.RequestId), -32000,
            "The observed tool is unavailable."), true);

    internal static MemberActionReply? Bind(MemberActionDispatch dispatch, HttpMcpMessage response)
    {
        var root = response.Root;
        if (response.Id is not JsonValue id || !id.TryGetValue<long>(out var number) || number != dispatch.RequestId ||
            root["jsonrpc"] is not JsonValue version || !version.TryGetValue<string>(out var rpc) || rpc != "2.0" ||
            root.ContainsKey("method") || root.ContainsKey("result") == response.HasError) return null;
        if (response.HasError && (root["error"] is not JsonObject error ||
            error["code"] is not JsonValue code || !code.TryGetValue<int>(out _) ||
            error["message"] is not JsonValue message || !message.TryGetValue<string>(out _))) return null;
        return new(dispatch, response, false);
    }

    // MemberActionDispatch is deliberately ignored by the public JSON serializer.
    // Bind all fields explicitly, including the normalized payload and trailing LF.
    internal string Digest()
    {
        var d = Dispatch;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            d.Evidence, d.AttemptId, d.RequestId, d.ExpiresAt, d.FrameDigest, d.AdmissionDigest,
            d.PolicyRevision, d.Generation, d.ReceiverId, d.ObserverId, d.ObservationRevision,
            d.SnapshotId, d.SnapshotDigest, Payload = Convert.ToHexString(SHA256.HashData(Bytes.Span))
        })));
    }

    public override string ToString() => nameof(MemberActionReply);
}
