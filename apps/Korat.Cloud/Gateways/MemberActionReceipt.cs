using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

// Server-only Orleans transport for the typed action callback. The receiving
// grain must still check the live waiter and admission; a receipt is evidence.
[GenerateSerializer]
public sealed record MemberActionReceipt(
    [property: Id(0), JsonIgnore] MemberActionDispatch Dispatch,
    [property: Id(1), JsonIgnore] byte[] Bytes,
    [property: Id(2), JsonIgnore] string ReplyDigest,
    [property: Id(3), JsonIgnore] bool IsRefusal)
{
    // The normalized JSON-RPC line includes its final LF. The v1 packet
    // additionally has to fit its own header and framing in the wire budget.
    internal const int MaxReplyBytes = 1024 * 1024;

    internal static MemberActionReceipt From(MemberActionReply reply)
    {
        // The worker decides whether to substitute a refusal before reserving
        // output. Never relabel an already admitted reply inside the RPC shim.
        if (reply.Bytes.Length > MaxReplyBytes) throw new InvalidOperationException();
        return new(reply.Dispatch, reply.Bytes.ToByteArray(), reply.Digest(), reply.IsRefusal);
    }

    internal MemberActionReply? TryRead()
    {
        if (!ValidDispatch(Dispatch) || !IsDigest(ReplyDigest) ||
            Bytes is not { Length: > 0 and <= MaxReplyBytes }) return null;

        try
        {
            // Strict parsing rejects duplicate properties at any depth. Bind
            // checks the exact numeric backend id and the JSON-RPC reply shape.
            if (JsonNode.Parse(Bytes, documentOptions: MemberToolDefinitions.StrictJson) is not JsonObject root ||
                MemberActionReply.Bind(Dispatch, new HttpMcpMessage(root)) is not { } bound) return null;

            var reply = IsRefusal ? MemberActionReply.Refused(Dispatch) : bound;
            return Bytes.AsSpan().SequenceEqual(reply.Bytes.Span) && reply.Digest() == ReplyDigest
                ? reply : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    // Match the identity and digest constraints of MemberReplyPacket. In
    // particular, an elapsed deadline is checked by the live receiver, since
    // a late callback may still be needed during shutdown.
    private static bool ValidDispatch(MemberActionDispatch? dispatch) =>
        dispatch is { Evidence.Worker: not null } d &&
        d.AttemptId != Guid.Empty && d.RequestId > 0 && d.ExpiresAt != default &&
        d.PolicyRevision != Guid.Empty && d.Generation != Guid.Empty && d.ReceiverId != Guid.Empty &&
        d.ObserverId != Guid.Empty && d.ObservationRevision != Guid.Empty && d.SnapshotId != Guid.Empty &&
        IsDigest(d.FrameDigest) && IsDigest(d.AdmissionDigest) && IsDigest(d.SnapshotDigest) &&
        d.Evidence.ActivationId != Guid.Empty && d.Evidence.Worker.ExecutionId != Guid.Empty &&
        d.Evidence.Worker.StreamId != Guid.Empty && d.Evidence.Worker.ActivationVersion != Guid.Empty &&
        d.Evidence.Worker.ChangeVersion != Guid.Empty &&
        MemberReplyPacket.ValidSession(d.Evidence.SessionId) && MemberReplyPacket.ValidConnection(d.Evidence.ConnectionId) &&
        Present(d.Evidence.ServerId) && Present(d.Evidence.ConsumerId) && Present(d.Evidence.GrantId) &&
        Present(d.Evidence.ToolName);

    private static bool IsDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitUpper);
    private static bool Present(string? text) => text is { Length: <= 1024 } && !string.IsNullOrWhiteSpace(text);

    public override string ToString() => nameof(MemberActionReceipt);
}
