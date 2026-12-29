using System.Globalization;
using Korat.Relay.V1;
using Korat.Domain;

namespace Korat.Cloud.Gateways;

// Older gateways forward unknown protobuf fields. Keep employee work off
// their generic node inbox entirely, even during a rolling upgrade.
internal interface IMemberBackplane
{
    Task<IAsyncDisposable> SubscribeMemberAsync(NodeId publisher,
        Func<MemberForward, CancellationToken, Task> receive, CancellationToken ct);
}

/// <summary>
/// Tells every machine with a stream of a publisher that the publisher has a new one. The sender
/// receives the message too. It travels among the messages for the node: those before it are for the
/// earlier stream, those after it for the new one.
/// </summary>
internal interface IPublisherAnnouncements
{
    /// <summary>Returns false when it was not sent.</summary>
    Task<bool> AnnouncePublisherAsync(NodeId publisher, PublisherOrder stream, CancellationToken ct);

    /// <summary>Asks the stream in use to end the session, unless it serves it.</summary>
    Task<bool> AskForSessionAsync(NodeId publisher, SessionId session, CancellationToken ct);
}

/// <summary>What the gateway knows of the connection behind a publisher's stream.</summary>
/// <param name="At">What the publisher's grain said when it connected. It decides which stream is the newest.</param>
/// <param name="WasReplaced">Asks the grain whether the publisher has connected again meanwhile.</param>
/// <param name="EndSessions">Tells the apps that these sessions are over.</param>
internal sealed record PublisherConnection(DateTimeOffset At, Func<Task<bool>> WasReplaced,
    Func<IReadOnlyCollection<SessionId>, Task> EndSessions);

/// <summary>
/// Tells which of two streams of a publisher is the newer one. The time comes from the publisher's
/// grain, which gives every connection a later one than the last. So all machines agree, in
/// whatever order the announcements reach them.
/// </summary>
internal readonly record struct PublisherOrder(long ConnectedAt, Guid Epoch)
{
    public bool IsNewerThan(PublisherOrder other) =>
        (ConnectedAt, Epoch).CompareTo((other.ConnectedAt, other.Epoch)) > 0;
}

/// <summary>
/// The announcement closes a session that never existed, and so does the question. During a rolling
/// upgrade an earlier version of the hub hands them to its publisher, and both ignore them, while an
/// unknown message stops the Rust publisher.
/// </summary>
internal static class PublisherAnnouncement
{
    private const string Reason = "publisher-connected";
    private const string UnservedReason = "publisher-session-unserved";
    // An earlier version does not look at the reason. It must not take this for the end of the session.
    private const string UnservedPrefix = "unserved-";

    internal static GatewayToNodeMessage Create(PublisherOrder stream) => new()
    {
        CloseSession = new CloseSession { SessionId = $"{stream.ConnectedAt:x16}{stream.Epoch:N}", Reason = Reason }
    };

    internal static GatewayToNodeMessage Unserved(SessionId session) => new()
    {
        CloseSession = new CloseSession { SessionId = UnservedPrefix + session.Value, Reason = UnservedReason }
    };

    internal static bool TryReadUnserved(GatewayToNodeMessage message, out SessionId session)
    {
        var unserved = message.CloseSession is { Reason: UnservedReason } close && close.SessionId.StartsWith(UnservedPrefix, StringComparison.Ordinal);
        session = unserved ? new(message.CloseSession.SessionId[UnservedPrefix.Length..]) : default;
        return unserved;
    }

    /// <summary>False when the message is not an announcement.</summary>
    internal static bool TryRead(GatewayToNodeMessage message, out PublisherOrder stream)
    {
        stream = default;
        if (message.CloseSession is not { Reason: Reason, SessionId: { Length: 48 } id }
            || !long.TryParse(id.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var connectedAt)
            || !Guid.TryParseExact(id.AsSpan(16), "N", out var epoch))
            return false;
        stream = new(connectedAt, epoch);
        return true;
    }
}

/// <summary>
/// 009-nats-relay-backplane: cross-machine transport for relay messages. Lets a frame
/// reach a node connected to a DIFFERENT machine. The in-process fast path
/// (<see cref="SessionRoutingTable"/>) handles same-machine peers; this backplane handles
/// the rest. Carries the full <see cref="GatewayToNodeMessage"/> envelope (frames AND
/// control messages such as CloseSession) so teardown works cross-machine too.
///
/// Orleans remains the control plane (session topology); this is purely byte transport.
/// </summary>
public interface IRelayBackplane
{
    /// <summary>
    /// Publish a message to whichever machine currently holds <paramref name="target"/>'s
    /// live stream. Returns false if publish failed (treated as undeliverable).
    /// </summary>
    Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Subscribe this machine to inbound messages destined for <paramref name="nodeId"/>
    /// (because that node's live stream is connected here). The handler writes each message
    /// to the local stream. Dispose the returned handle to unsubscribe.
    /// </summary>
    Task<IAsyncDisposable> SubscribeNodeAsync(
        NodeId nodeId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken);

    // 022: connection-keyed transport for the AGENT data plane.
    // Agent streams are addressed by ConnectionId (one per gRPC stream), not NodeId
    // (one per identity), because an agent fans out to N concurrent bridge processes.
    // Publisher streams continue to use the node-keyed methods above.

    /// <summary>
    /// Publish a message to whichever machine currently holds the agent stream identified
    /// by <paramref name="target"/> (a per-stream ConnectionId). Returns false if publish failed.
    /// </summary>
    Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Subscribe this machine to inbound messages destined for the agent stream identified
    /// by <paramref name="connectionId"/>. Dispose the returned handle to unsubscribe.
    /// </summary>
    Task<IAsyncDisposable> SubscribeConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken);

    // 029: inference data plane — cross-silo routing for InferenceChunk / InferenceEnd.
    // The serving silo (HTTP request) subscribes before dispatching InferenceRequest; the
    // node's gRPC silo publishes each chunk/end. NATS delivers cross-silo; single-silo
    // falls back to the direct OnChunk path in InferenceResponseBroker.

}

/// <summary>
/// No-op backplane used when NATS_URL is absent (single-machine fallback — kept for ≥6
/// months per the 009 decision). Publish always reports undeliverable, which is exactly
/// today's behaviour when a peer is not connected to this machine.
/// </summary>
public sealed class NullRelayBackplane : IRelayBackplane
{
    public Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task<IAsyncDisposable> SubscribeNodeAsync(
        NodeId nodeId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
        => Task.FromResult<IAsyncDisposable>(NoopSubscription.Instance);

    // 022: connection-keyed no-ops — same semantics as the node-keyed ones above.
    // NullBackplane is single-machine; connection-keyed routing is handled entirely
    // in-process via _agentStreamsByConnection, so these are never actually called.
    public Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task<IAsyncDisposable> SubscribeConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
        => Task.FromResult<IAsyncDisposable>(NoopSubscription.Instance);

    private sealed class NoopSubscription : IAsyncDisposable
    {
        public static readonly NoopSubscription Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
