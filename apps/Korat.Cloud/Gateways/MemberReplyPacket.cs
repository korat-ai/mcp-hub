using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

// This internal wire format is deliberately independent of GatewayToNodeMessage
// and the public, JsonIgnore'd dispatch. The first two bytes are neither a
// protobuf tag nor the ordinary transfer marker/version pair.
internal sealed record MemberReplyPacket(Guid TransferId, Guid SourceReservationId, Guid PublicationId,
    MemberActionReply Reply)
{
    private static ReadOnlySpan<byte> Prefix => [0, (byte)'R', 1];
    private const int MaxHeader = 16 * 1024;
    private const int MaxPacket = 1024 * 1024;

    // Explicit allowlist. No ticket, admission, credentials or worker permit.
    private sealed record Header(Guid TransferId, Guid SourceReservationId, Guid PublicationId,
        string ServerId, string SessionId, string ConnectionId, string ConsumerId, Guid ActivationId,
        string GrantId, string ToolName, Guid ExecutionId, Guid StreamId, Guid ActivationVersion, Guid ChangeVersion,
        Guid AttemptId, long RequestId, DateTimeOffset ExpiresAt, string FrameDigest, string AdmissionDigest,
        Guid PolicyRevision, Guid Generation, Guid ReceiverId, Guid ObserverId, Guid ObservationRevision,
        Guid SnapshotId, string SnapshotDigest, string ReplyDigest)
    {
        internal MemberActionDispatch Dispatch() => new(
            new(ServerId, SessionId, ConnectionId, ConsumerId, ActivationId, GrantId, ToolName,
                new(ExecutionId, StreamId, ActivationVersion, ChangeVersion)),
            AttemptId, RequestId, ExpiresAt, FrameDigest, AdmissionDigest, PolicyRevision, Generation,
            ReceiverId, ObserverId, ObservationRevision, SnapshotId, SnapshotDigest);

        internal bool Valid(Guid receiver) =>
            ValidIds(TransferId, SourceReservationId, PublicationId, AttemptId) &&
            ReceiverId != Guid.Empty && ReceiverId == receiver && AttemptId != Guid.Empty && RequestId > 0 &&
            ExecutionId != Guid.Empty && StreamId != Guid.Empty && ActivationId != Guid.Empty &&
            ActivationVersion != Guid.Empty && ChangeVersion != Guid.Empty && PolicyRevision != Guid.Empty &&
            Generation != Guid.Empty && ObserverId != Guid.Empty && ObservationRevision != Guid.Empty &&
            SnapshotId != Guid.Empty && ExpiresAt != default && IsDigest(FrameDigest) && IsDigest(AdmissionDigest) &&
            IsDigest(SnapshotDigest) && IsDigest(ReplyDigest) && ValidSession(SessionId) &&
            ValidConnection(ConnectionId) && Present(ServerId) && Present(ConsumerId) && Present(GrantId) &&
            Present(ToolName);

        private static bool IsDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitUpper);
        private static bool Present(string? text) => text is { Length: <= 1024 } && !string.IsNullOrWhiteSpace(text);
        public override string ToString() => nameof(Header);
    }

    internal static bool ValidIds(Guid transfer, Guid source, Guid publication, Guid action) =>
        transfer != Guid.Empty && source != Guid.Empty && publication != Guid.Empty &&
        transfer != action && transfer != source && transfer != publication && source != publication;

    internal static bool ValidSession(string? session) =>
        session is { Length: 32 } && session.All(char.IsAsciiHexDigitLower);

    internal static bool ValidConnection(string? connection) =>
        connection is not null && connection.Length == ConnectionId.AggregatorPrefix.Length + 32 &&
        connection.StartsWith(ConnectionId.AggregatorPrefix, StringComparison.Ordinal) &&
        connection[ConnectionId.AggregatorPrefix.Length..].All(char.IsAsciiHexDigitUpper);

    internal byte[] Encode()
    {
        if (Reply.IsRefusal || Reply.Bytes.Length > MemberActionReceipt.MaxReplyBytes)
            throw new InvalidOperationException();
        // Bind validates the JSON-RPC shape. Also reject duplicate keys in
        // nested backend data before committing to a publication no peer can read.
        try { using var document = JsonDocument.Parse(Reply.Bytes.Memory, MemberToolDefinitions.StrictJson); }
        catch (JsonException) { throw new InvalidOperationException(); }
        var d = Reply.Dispatch;
        var e = d.Evidence;
        var w = e.Worker;
        var header = new Header(TransferId, SourceReservationId, PublicationId, e.ServerId, e.SessionId,
            e.ConnectionId, e.ConsumerId, e.ActivationId, e.GrantId, e.ToolName, w.ExecutionId, w.StreamId,
            w.ActivationVersion, w.ChangeVersion, d.AttemptId, d.RequestId, d.ExpiresAt, d.FrameDigest,
            d.AdmissionDigest, d.PolicyRevision, d.Generation, d.ReceiverId, d.ObserverId, d.ObservationRevision,
            d.SnapshotId, d.SnapshotDigest, Reply.Digest());
        if (!header.Valid(d.ReceiverId)) throw new InvalidOperationException();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(header);
        var offset = Prefix.Length + metadata.Length + 1;
        if (metadata.Length > MaxHeader || offset + Reply.Bytes.Length > MaxPacket)
            throw new InvalidOperationException();
        var packet = new byte[offset + Reply.Bytes.Length];
        Prefix.CopyTo(packet);
        metadata.CopyTo(packet, Prefix.Length);
        packet[offset - 1] = (byte)'\n';
        Reply.Bytes.Span.CopyTo(packet.AsSpan(offset));
        return packet;
    }

    internal static MemberReplyPacket? TryDecode(byte[]? data, Guid receiverId)
    {
        if (data is not { Length: <= MaxPacket } || !data.AsSpan().StartsWith(Prefix)) return null;
        var body = data.AsSpan(Prefix.Length);
        var split = body.IndexOf((byte)'\n');
        if (split is <= 0 or > MaxHeader) return null;
        var metadata = body[..split];
        var bytes = body[(split + 1)..];
        if (bytes.Length > MemberActionReceipt.MaxReplyBytes) return null;
        try
        {
            // Require one canonical header (including field order and presence)
            // and the exact normalized JSON-RPC response, including its final LF.
            // Expired packets can still require a receipt during shutdown.
            var header = JsonSerializer.Deserialize<Header>(metadata);
            if (header is null || !header.Valid(receiverId) ||
                !metadata.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(header)) ||
                JsonNode.Parse(bytes, documentOptions: MemberToolDefinitions.StrictJson) is not JsonObject root ||
                MemberActionReply.Bind(header.Dispatch(), new HttpMcpMessage(root)) is not { } reply ||
                !bytes.SequenceEqual(reply.Bytes.Span) || reply.Digest() != header.ReplyDigest) return null;
            return new(header.TransferId, header.SourceReservationId, header.PublicationId, reply);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    public override string ToString() => nameof(MemberReplyPacket);
}
