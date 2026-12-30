using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Diagnostics;
using Grpc.Core;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using DomainPayloadLimitPolicy = Korat.Domain.Entities.PayloadLimitPolicy;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Protocol;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Orleans;

namespace Korat.Cloud.Gateways;

/// <summary>
/// Delivery result used by callers that need to distinguish a retry-safe missing peer from an
/// ambiguous transport failure or a policy rejection. The legacy bool API intentionally maps
/// every value except <see cref="Delivered"/> to <c>false</c>.
/// </summary>
internal enum FrameForwardOutcome
{
    Delivered,
    PeerUnavailable,
    Rejected,
    DeliveryUnknown,
    GrantUnavailable,
}

/// <summary>
/// Routes RelayFrame / control messages between the agent and publisher nodes of a session.
///
/// 005-mvp-relay-minimal introduced this as an in-process-only registry. 009-nats-relay-backplane
/// makes it machine-independent:
/// - Live stream writers stay LOCAL (a writer is a local TCP stream) in <see cref="_streamsByNode"/>
///   (publishers) or <see cref="_agentStreamsByConnection"/> (agents).
/// - Peer/target is resolved from the Orleans control plane (<see cref="ISessionRouteResolver"/>),
///   never from the wire <c>target_node_id</c>.
/// - Same-machine peer → write directly (fast path). Other-machine peer → publish over the
///   <see cref="IRelayBackplane"/> (Core NATS); the peer's machine, subscribed to its inbox,
///   writes to its local stream.
/// - When NATS is absent the backplane is a no-op and behaviour is byte-for-byte the old
///   in-process relay (fallback kept ≥6 months per specs/009).
///
/// 022: agent vs publisher routing asymmetry.
/// - PUBLISHER streams (1 per node, long-lived, reconnect-robust): UNCHANGED — keyed by NodeId
///   in <see cref="_streamsByNode"/>. Publisher reconnect keeps working exactly as before.
/// - AGENT streams (N per node, ephemeral bridge processes): keyed by ConnectionId in
///   <see cref="_agentStreamsByConnection"/>. Each bridge process = its own ConnectionId = its
///   own slot → no same-NodeId eviction. Publisher→agent frames are routed to the specific
///   ConnectionId that opened the session (<see cref="SessionRouteInfo.AgentConnectionId"/>).
///
/// Thread-safety: maps are <see cref="ConcurrentDictionary{TKey,TValue}"/>. gRPC
/// <see cref="IAsyncStreamWriter{T}"/> is NOT thread-safe per stream — writes are serialized
/// with a per-registration <see cref="SemaphoreSlim"/>.
///
/// Reconnect safety (publisher path): each registration carries a unique epoch (Guid).
/// UnregisterStreamAsync only removes the entry and disposes the subscription when the stored
/// epoch matches the epoch this stream registered under. Agent callbacks and exact teardown
/// use the identity of the local registration, including when a synthetic ConnectionId is reused.
///
/// Byte accounting (018-Bug3): ForwardFrameAsync accumulates per-session byte deltas in
/// <see cref="_byteAccumulators"/> (O(1), lock-light ConcurrentDictionary). A background timer
/// flushes accumulated deltas to <see cref="ISessionGrain.RecordBytesAsync"/> every
/// <see cref="FlushIntervalMs"/> ms. CloseSession also triggers a final flush so no bytes are
/// lost at session end. Flush failures are swallowed (best-effort, ARCH-HIGH-3 preserved).
/// </summary>
public sealed partial class SessionRoutingTable : IAsyncDisposable
{
    // Flush interval for the background byte-counter flush timer.
    internal const int FlushIntervalMs = 5_000;

    // MAJOR-2: sweep interval for evicting stale closed-session route caches.
    // Aligns with the reaper grace (15 min) but is intentionally shorter so closed sessions
    // are evicted well before the reaper runs. One-shot + self-rearm (same pattern as flush timer).
    internal const int SweepIntervalMs = 60_000; // 1 minute

    private readonly IRelayBackplane _backplane;
    private readonly ISessionRouteResolver _routeResolver;
    private readonly McpToolCallInspector _inspector;
    private readonly Func<string, ISessionGrain> _sessionGrainFactory;
    private readonly Func<string, IHttpMcpProxyGrain> _httpMcpProxyGrainFactory;
    private readonly ILogger<SessionRoutingTable> _logger;

    // PUBLISHER streams — keyed by NodeId (one slot per publisher node, epoch-protected).
    private readonly ConcurrentDictionary<NodeId, StreamEntry> _streamsByNode = new();
    private readonly ConcurrentDictionary<SessionId, SessionRouteInfo> _routes = new();
    // Sessions that are over for good (revoke, delete, payload limit, peer close). Evicting the
    // route alone is not enough: until the SessionGrain is closed the resolver still answers with
    // the old route, and the next frame would revive the session with a fresh payload counter.
    // The sweep repeats an unconfirmed close and forgets the entry afterwards.
    private readonly ConcurrentDictionary<SessionId, EndedSession> _ended = new();

    private sealed record EndedSession(SessionCloseReason Reason, bool Confirmed, DateTimeOffset At);
    // Backplane subscriptions kept separate from stream entries so a failed local write can
    // evict the writer without disposing the subscription from within its own callback loop
    // (which would deadlock). The subscription is disposed only via UnregisterStreamAsync.
    private readonly ConcurrentDictionary<NodeId, (StreamEntry Stream, IAsyncDisposable Sub)> _subscriptions = new();
    // Inboxes of replaced streams, until they have handled what was sent before the replacement.
    private readonly ConcurrentDictionary<StreamEntry, IAsyncDisposable> _retiring = new();
    private readonly Lock _registrationGate = new();

    // Each agent bridge has its own ConnectionId slot. The local registration distinguishes
    // attempts under a reused synthetic ConnectionId and owns that attempt's subscription.
    private readonly ConcurrentDictionary<ConnectionId, AgentStreamEntry> _agentStreamsByConnection = new();
    private readonly Lock _agentRegistrationGate = new();
    // Includes retired entries until their pending subscribe, disposal and admitted write settle.
    // The address map alone cannot tell host shutdown about a replaced writer.
    private readonly HashSet<AgentStreamEntry> _agentRegistrations = [];
    private readonly AsyncLocal<AgentStreamEntry?> _agentCallback = new();
    private bool _agentRegistrationsClosed;

    // 018-Bug3: per-session byte accumulators — written by ForwardFrameAsync, drained by the
    // flush timer and by CloseSession. ConcurrentDictionary keeps hot-path lock contention O(1).
    private readonly ConcurrentDictionary<SessionId, ByteAccumulator> _byteAccumulators = new();

    // F22: test-only handle on the fire-and-forget final flush kicked off by CloseSession.
    // Production code never reads this; tests await it instead of sleeping on an arbitrary
    // Task.Delay so the background flush is observed deterministically (no scheduler race).
    private volatile Task _lastCloseFlush = Task.CompletedTask;

    // F1: per-session payload limit trackers — enforce PerMessageLimitBytes and
    // SessionHardLimitBytes advertised in SessionOpened.PayloadLimits. Created in
    // OpenSession with the policy from the session negotiation; removed in CloseSession.
    private readonly ConcurrentDictionary<SessionId, PayloadLimitTracker> _payloadTrackers = new();

    private readonly Timer _flushTimer;

    // MAJOR-2: background sweep timer — evicts route-cache entries for sessions the grain
    // reports as Closed. Prevents _routes / _payloadTrackers / _byteAccumulators from
    // leaking after a revoke/close that only evicted the home silo's local cache.
    private readonly Timer _sweepTimer;

    /// <summary>
    /// Production constructor: injects IClusterClient and wraps it as a grain factory delegate
    /// so tests can inject a lightweight stub without implementing the full IClusterClient interface.
    /// </summary>
    public SessionRoutingTable(
        IRelayBackplane backplane,
        ISessionRouteResolver routeResolver,
        McpToolCallInspector inspector,
        IClusterClient clusterClient,
        ILogger<SessionRoutingTable> logger,
        IDbContextFactory<KoratDbContext> databases)
        : this(backplane, routeResolver, inspector,
               key => clusterClient.GetGrain<ISessionGrain>(key),
               key => clusterClient.GetGrain<IHttpMcpProxyGrain>(key),
               logger, new MemberTransferStore(databases))
    {
    }

    /// <summary>
    /// Internal constructor used by unit tests to inject a grain stub without a real Orleans cluster.
    /// </summary>
    internal SessionRoutingTable(
        IRelayBackplane backplane,
        ISessionRouteResolver routeResolver,
        McpToolCallInspector inspector,
        Func<string, ISessionGrain> sessionGrainFactory,
        Func<string, IHttpMcpProxyGrain> httpMcpProxyGrainFactory,
        ILogger<SessionRoutingTable> logger,
        MemberTransferStore? transfers = null,
        IServiceScopeFactory? actionScopes = null)
    {
        _backplane = backplane;
        _transfers = transfers;
        _actionScopes = actionScopes;
        _routeResolver = routeResolver;
        _inspector = inspector;
        _sessionGrainFactory = sessionGrainFactory;
        _httpMcpProxyGrainFactory = httpMcpProxyGrainFactory;
        _logger = logger;
        // M2: one-shot + self-rearm timer prevents reentrancy when a flush takes
        // longer than the period. The timer fires once, FlushAllAccumulatorsAsync
        // runs to completion, then rearms at the end of its finally block.
        _flushTimer = new Timer(
            _ => _ = FlushAllAccumulatorsAsync(),
            state: null,
            dueTime: FlushIntervalMs,
            period: Timeout.Infinite);
        // MAJOR-2: one-shot + self-rearm sweep timer — evicts stale closed-session caches.
        // Starts after SweepIntervalMs so startup is not immediately burdened.
        _sweepTimer = new Timer(
            _ => _ = SweepClosedSessionsAsync(),
            state: null,
            dueTime: SweepIntervalMs,
            period: Timeout.Infinite);
    }

    public async ValueTask DisposeAsync()
    {
        AgentStreamEntry[] agents;
        lock (_agentRegistrationGate)
        {
            _agentRegistrationsClosed = true;
            agents = _agentRegistrations.ToArray();
            _agentStreamsByConnection.Clear();
        }
        foreach (var entry in agents)
            _ = CloseAgentRegistration(entry);

        foreach (var (id, entry) in _subscriptions)
            if (RemoveStream(id, entry.Stream.Epoch, out _))
                await entry.Sub.DisposeAsync();
        foreach (var stream in _retiring.Keys)
            stream.InboxDone.TrySetResult();

        // M3: flush any accumulated bytes before disposing the timer so up-to-5 s
        // of bytes aren't silently dropped on graceful shutdown. Errors are swallowed
        // (best-effort, ARCH-HIGH-3 preserved).
        try { await FlushAllAccumulatorsAsync(rearm: false); } catch { /* swallow */ }
        await _flushTimer.DisposeAsync();
        // MAJOR-2: dispose the sweep timer — no rearm after dispose.
        await _sweepTimer.DisposeAsync();

        foreach (var entry in agents)
        {
            try { await entry.Cleanup.Task.ConfigureAwait(false); } catch { /* best-effort */ }
        }
    }

    // ---------------------------------------------------------------------------
    // PUBLISHER stream registration
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Register a publisher node's outbound stream writer (it is connected to THIS machine)
    /// and subscribe the backplane inbox so frames from other machines reach this node.
    ///
    /// Returns the <paramref name="epoch"/> that identifies this specific registration.
    /// Pass the same epoch to <see cref="UnregisterStreamAsync"/> so that a reconnect under the
    /// same NodeId does not tear down the newer stream's registration.
    ///
    /// The newest stream of a node replaces an earlier one, on this machine or on another. The
    /// publisher cannot go on with a session of its earlier connection: the server's process and
    /// the keys went with it. So those sessions end here, and their apps hear it. Otherwise they would
    /// wait for answers that nobody can give.
    /// </summary>
    public Task<Guid> RegisterStreamAsync(NodeId nodeId, IAsyncStreamWriter<GatewayToNodeMessage> writer, CancellationToken cancellationToken)
        => RegisterStreamAsync(nodeId, writer, cancellationToken, null);

    internal async Task<Guid> RegisterStreamAsync(NodeId nodeId, IAsyncStreamWriter<GatewayToNodeMessage> writer,
        CancellationToken cancellationToken, MemberPublisherRegistration? registration, PublisherConnection? connection = null)
    {
        var epoch = Guid.NewGuid();
        var order = new PublisherOrder((connection?.At ?? DateTimeOffset.UtcNow).UtcTicks, epoch);
        bool Current() => _streamsByNode.TryGetValue(nodeId, out var entry) && entry.Epoch == epoch;
        var member = registration is null ? null :
            new MemberPublisherStream(nodeId, epoch, (PublisherWriter)writer, registration, Current, cancellationToken, _logger);
        var stream = new StreamEntry(writer, order, member, connection?.EndSessions);
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = _backplane as IPublisherAnnouncements;
        // Until this stream has its place or a newer one keeps it, messages belong to somebody else.
        var early = new HashSet<SessionId>();
        var started = false;
        bool IsEarly(SessionId? id)
        {
            lock (early)
            {
                if (!started && id is { } session) early.Add(session);
                return !started;
            }
        }
        SessionId[] Start()
        {
            lock (early)
            {
                started = true;
                return [.. early.Where(id => !_ended.ContainsKey(id))];
            }
        }

        // cloud-m6 fix: subscribe BEFORE inserting into the map so that if SubscribeNodeAsync
        // throws, _streamsByNode is not left with a dangling entry (the old code set the map
        // entry first, so any exception left a stale writer that would never be unregistered).
        var subscription = await _backplane.SubscribeNodeAsync(
            nodeId,
            async (message, ct) =>
            {
                if (PublisherAnnouncement.TryRead(message, out var other))
                {
                    if (other == order)
                    {
                        announced.TrySetResult();
                        // What follows is for this stream: the earlier ones stop at this message.
                        await registered.Task.WaitAsync(ct);
                    }
                    else if (other.IsNewerThan(order))
                    {
                        // This runs in the inbox's own loop, so somebody else has to dispose it.
                        var left = ReplaceStream(nodeId, stream);
                        stream.Member?.Cancel();
                        _ = EndAsync(stream, left);
                        stream.InboxDone.TrySetResult();
                    }
                    else if (!stream.Replaced)
                    {
                        // An earlier stream that was slow may have missed the announcement of this one.
                        _ = others!.AnnouncePublisherAsync(nodeId, order, ct);
                    }
                    return;
                }
                // An earlier stream got a message of this session. It cannot tell whether this one did, too.
                if (PublisherAnnouncement.TryReadUnserved(message, out var asked))
                {
                    if (stream.InboxDone.Task.IsCompleted || _ended.ContainsKey(asked) || IsEarly(asked)) return;
                    // The next one may have no inbox yet, so it has not been asked.
                    if (stream.Replaced) _ = LeaveAsync(nodeId, stream, [asked]);
                    else if (!stream.Sessions.ContainsKey(asked.Value)) _ = EndAsync(stream, [asked]);
                    return;
                }
                // Another instance ended the session. Its frames pass through this one, so drop
                // the cached route now instead of waiting for the sweep.
                if (message.CloseSession is { } close)
                    EndSession(new SessionId(close.SessionId), SessionCloseReason.Completed);
                if (message.MemberForward is not null || stream.InboxDone.Task.IsCompleted)
                    return; // for another inbox
                var session = SessionOf(message) is { } id ? new SessionId(id) : (SessionId?)null;
                if (IsEarly(session)) return;
                // The sender cannot see that a message found its stream gone. Without an end of the
                // session, the app would wait for the answer.
                if (await WriteLocalAsync(nodeId, message, ct, only: stream) is not FrameForwardOutcome.Delivered && session is { } unserved
                    && !_ended.ContainsKey(unserved))
                    _ = stream.Replaced ? LeaveAsync(nodeId, stream, [unserved]) : EndAsync(stream, [unserved]);
            },
            cancellationToken);

        var heard = false;
        var late = false;
        ExceptionDispatchInfo? failure = null;
        try
        {
            if (member is not null && _backplane is IMemberBackplane members)
            {
                var sub = await members.SubscribeMemberAsync(nodeId, (work, ct) => DispatchAsync(stream, work, ct), cancellationToken);
                subscription = new BothSubscriptions(subscription, sub);
            }
            // A machine with an earlier stream of this node would go on writing to that one.
            for (var attempt = 0; attempt < 4 && !heard && others is not null
                && await others.AnnouncePublisherAsync(nodeId, order, cancellationToken); attempt++)
            {
                await announced.Task.WaitAsync(AnnouncementLimit, cancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                cancellationToken.ThrowIfCancellationRequested();
                heard = announced.Task.IsCompleted;
            }
            // A publisher that does not serve is worse than an earlier stream that still does.
            if (!heard && others is not null)
                _logger.LogWarning("Publisher announcement did not come back node={NodeId}", nodeId.Value);
            // The publisher may have connected again meanwhile. Then that stream is the one in use.
            late = connection is not null && await connection.WasReplaced().WaitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Its inbox may already hold messages that nobody else got. The next stream decides about them.
            failure = ExceptionDispatchInfo.Capture(ex);
        }
        (StreamEntry Stream, IAsyncDisposable Sub) replaced;
        IReadOnlyCollection<SessionId> ended = [];
        SessionId[] before;
        lock (_registrationGate)
        {
            if ((_subscriptions.TryGetValue(nodeId, out replaced) && replaced.Stream.Order.IsNewerThan(order))
                || late || failure is not null)
            {
                stream.Replaced = true;
                replaced = (stream, subscription);
            }
            else
            {
                if (replaced.Stream is not null) ended = ReplaceStream(nodeId, replaced.Stream);
                if (!stream.Replaced) _streamsByNode[nodeId] = stream;
                _subscriptions[nodeId] = (stream, subscription);
            }
            before = Start();
        }
        registered.SetResult();
        // They belong to an earlier stream, so they are over. That stream may not have got the message:
        // NATS keeps the order of one sender only, and there it may have come after the announcement.
        _ = stream.Replaced ? LeaveAsync(nodeId, stream, before) : EndAsync(stream, before);
        if (replaced.Stream is not null)
        {
            // Not awaited: the publisher's new stream must not wait for the apps of the earlier one.
            _ = EndAsync(replaced.Stream, ended);
            replaced.Stream.Member?.Cancel();
            // Without the announcement its inbox cannot tell what is for the new stream.
            if (!heard) replaced.Stream.InboxDone.TrySetResult();
            _retiring[replaced.Stream] = replaced.Sub;
            _ = RetireAsync(replaced.Stream);
        }
        failure?.Throw();

        return epoch;
    }

    /// <summary>
    /// NATS delivers a message at most once. A machine that has missed the announcement goes on with
    /// an earlier stream, so the stream in use repeats it as long as its publisher is alive.
    /// </summary>
    internal Task AnnounceAgainAsync(NodeId nodeId, Guid epoch, CancellationToken cancellationToken) =>
        _backplane is IPublisherAnnouncements others
        && _streamsByNode.TryGetValue(nodeId, out var stream) && stream.Epoch == epoch
            ? others.AnnouncePublisherAsync(nodeId, stream.Order, cancellationToken)
            : Task.CompletedTask;

    // An announcement usually comes back in a millisecond.
    private static readonly TimeSpan AnnouncementLimit = TimeSpan.FromMilliseconds(500);
    // A write to a publisher that is gone fails after 20 seconds.
    private static readonly TimeSpan RetireLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The inbox of a replaced stream may hold first messages of sessions. They have to be handled,
    /// up to the announcement of the newer stream, so that their apps hear that the session is over.
    /// </summary>
    private async Task RetireAsync(StreamEntry stream)
    {
        await stream.InboxDone.Task.WaitAsync(RetireLimit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!_retiring.TryRemove(stream, out var inbox)) return;
        try { await inbox.DisposeAsync(); }
        catch (Exception ex)
        {
            _logger.LogWarning("Publisher inbox of a replaced stream was not removed errorType={ErrorType}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// A replaced stream got messages of these sessions and did not hand them to its publisher. The newer
    /// stream may serve the sessions, so that one ends those it does not know.
    /// </summary>
    private async Task LeaveAsync(NodeId nodeId, StreamEntry stream, IReadOnlyCollection<SessionId> sessions)
    {
        if (sessions.Count == 0 || _backplane is not IPublisherAnnouncements others) return;
        // Before its announcement the newer one may have no inbox yet.
        await stream.InboxDone.Task.WaitAsync(RetireLimit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var id in sessions)
            await others.AskForSessionAsync(nodeId, id, CancellationToken.None);
    }

    /// <summary>Takes the place from a stream and returns the sessions that it leaves behind.</summary>
    private IReadOnlyCollection<SessionId> ReplaceStream(NodeId nodeId, StreamEntry stream)
    {
        lock (_registrationGate)
        {
            stream.Replaced = true;
            _streamsByNode.TryRemove(new KeyValuePair<NodeId, StreamEntry>(nodeId, stream));
            return LeaveSessions(stream);
        }
    }

    /// <summary>
    /// The sessions that a stream leaves behind when it loses its place. This machine refuses them before
    /// another stream can take the place, so none of their messages reaches that one. Under the gate.
    /// </summary>
    private SessionId[] LeaveSessions(StreamEntry stream)
    {
        SessionId[] sessions = [.. stream.Sessions.Keys.Select(id => new SessionId(id))];
        stream.Sessions.Clear();
        foreach (var id in sessions)
            _ended.TryAdd(id, new EndedSession(SessionCloseReason.Completed, Confirmed: false, DateTimeOffset.UtcNow));
        return sessions;
    }

    /// <summary>Ends sessions that the stream cannot go on with. The sweep repeats a close that nobody confirmed.</summary>
    private Task EndAsync(StreamEntry stream, IReadOnlyCollection<SessionId> sessions)
    {
        if (sessions.Count == 0) return Task.CompletedTask;
        foreach (var id in sessions)
            EndSession(id, SessionCloseReason.Completed);
        _logger.LogInformation("Sessions end with their publisher stream sessions={Count}", sessions.Count);
        if (stream.Replaced) _ = CloseAtReplacedAsync(stream, sessions);
        return stream.EndSessions?.Invoke(sessions) ?? Task.CompletedTask;
    }

    /// <summary>
    /// The program behind a replaced stream may go on, beside the one that has taken over. Then it has to
    /// stop its servers. Everybody else tells the end of a session to the stream in use only.
    /// </summary>
    private async Task CloseAtReplacedAsync(StreamEntry stream, IReadOnlyCollection<SessionId> sessions)
    {
        try
        {
            await stream.Lock.WaitAsync();
            try
            {
                foreach (var id in sessions)
                    await stream.Writer.WriteAsync(new GatewayToNodeMessage
                    {
                        CloseSession = new CloseSession { SessionId = id.Value, Reason = nameof(SessionCloseReason.Completed) }
                    });
            }
            finally { stream.Lock.Release(); }
        }
        catch (Exception ex)
        {
            // Usually the program is gone, and its servers with it.
            _logger.LogDebug("Replaced publisher not told errorType={ErrorType}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// The local stream that a message goes to. A session belongs to the stream that gets its first
    /// message, and only the current one can get it. With <paramref name="only"/>, no other one gets it.
    /// </summary>
    private StreamEntry? StreamFor(NodeId nodeId, string? sessionId, StreamEntry? only)
    {
        if (!_streamsByNode.TryGetValue(nodeId, out var stream) || string.IsNullOrEmpty(sessionId)
            || stream.Sessions.ContainsKey(sessionId))
            return stream;
        lock (_registrationGate)
        {
            if (_streamsByNode.TryGetValue(nodeId, out stream) && (only is null || only == stream)
                && !_ended.ContainsKey(new SessionId(sessionId)))
                stream.Sessions.TryAdd(sessionId, default);
            return stream;
        }
    }

    /// <summary>
    /// Employee work. The publisher's registration and its answer decide whether this stream takes it,
    /// so only then the session belongs to the stream.
    /// </summary>
    private async Task<bool> DispatchAsync(StreamEntry stream, MemberForward work, CancellationToken cancellationToken)
    {
        if (stream.Member is null || !await stream.Member.DispatchAsync(work, cancellationToken)) return false;
        bool over;
        lock (_registrationGate)
        {
            over = stream.Replaced || stream.Removed;
            if (!over) stream.Sessions.TryAdd(work.Frame.SessionId, default);
        }
        if (over) _ = EndAsync(stream, [new SessionId(work.Frame.SessionId)]);
        return true;
    }

    /// <summary>The session that a message opens at the publisher, or goes on with. Employee work has its own way.</summary>
    private static string? SessionOf(GatewayToNodeMessage message) => message.PayloadCase switch
    {
        GatewayToNodeMessage.PayloadOneofCase.Frame => message.Frame.SessionId,
        GatewayToNodeMessage.PayloadOneofCase.E2EKeyOffer => message.E2EKeyOffer.SessionId,
        GatewayToNodeMessage.PayloadOneofCase.E2EKeyConfirm => message.E2EKeyConfirm.SessionId,
        _ => null
    };

    private sealed class BothSubscriptions(IAsyncDisposable normal, IAsyncDisposable member) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await member.DisposeAsync(); }
            finally { await normal.DisposeAsync(); }
        }
    }

    internal void AnswerPublisherOffer(NodeId publisher, Guid epoch, MemberDispatchCheck check)
    {
        if (_streamsByNode.TryGetValue(publisher, out var entry) && entry.Epoch == epoch)
            entry.Member?.Answer(check);
    }

    internal Task<bool> RenewPublisherLeaseAsync(NodeId publisher, Guid epoch,
        MemberLeaseCheck check, CancellationToken ct) =>
        _streamsByNode.TryGetValue(publisher, out var entry) && entry.Epoch == epoch && entry.Member is { } member
            ? member.RenewAsync(check, ct)
            : Task.FromResult(false);

    internal async Task<bool> ForwardMemberOutputAsync(NodeId publisher, Guid epoch,
        MemberOutput output, CancellationToken ct)
    {
        if (output.Frame is not { } frame || frame.SessionId.Length == 0 ||
            !_streamsByNode.TryGetValue(publisher, out var entry) || entry.Epoch != epoch ||
            entry.Member is not { } member) return false;
        return await ForwardFrameCoreAsync(publisher, frame, ct, false, member, output.LeaseId)
            == FrameForwardOutcome.Delivered;
    }

    /// <summary>
    /// Unregister a publisher node's stream writer and tear down its backplane subscription —
    /// but only if the stored epoch matches <paramref name="epoch"/>. A mismatch means a newer
    /// stream has already re-registered under the same NodeId; the old stream's teardown must
    /// NOT remove the new stream's entry.
    ///
    /// The sessions of this stream end here, and only those. Returns <c>false</c> when a newer stream
    /// is known to have taken over, here or on another machine. After <c>true</c> there may still be
    /// one, because this method waits, and that one may be on another machine. Only the publisher's
    /// grain knows, so ask it before the node goes offline (fix #2: presence TOCTOU).
    /// </summary>
    public async Task<bool> UnregisterStreamAsync(NodeId nodeId, Guid epoch)
    {
        if (!RemoveStream(nodeId, epoch, out var removed)) return false;
        var (stream, subscription, sessions) = removed;
        stream.Member?.Cancel();
        // The publisher may be back before the inbox is gone, so the sessions do not wait for that.
        var end = EndAsync(stream, sessions);
        try { await subscription.DisposeAsync(); }
        finally { await end; }
        return !stream.Replaced;
    }

    private bool RemoveStream(NodeId nodeId, Guid epoch,
        out (StreamEntry Stream, IAsyncDisposable Sub, SessionId[] Sessions) removed)
    {
        lock (_registrationGate)
        {
            removed = default;
            if (!_subscriptions.TryGetValue(nodeId, out var sub) || sub.Stream.Epoch != epoch) return false;
            _streamsByNode.TryRemove(nodeId, out _);
            _subscriptions.TryRemove(nodeId, out _);
            sub.Stream.Removed = true;
            removed = (sub.Stream, sub.Sub, LeaveSessions(sub.Stream));
            return true;
        }
    }

    // ---------------------------------------------------------------------------
    // 022: AGENT stream registration
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Register a bridge writer and await its connection inbox before processing any session
    /// requests. Distinct bridges sharing a NodeId use distinct ConnectionIds (022).
    /// </summary>
    public async Task RegisterAgentStreamAsync(
        ConnectionId connectionId,
        IAsyncStreamWriter<GatewayToNodeMessage> writer,
        CancellationToken cancellationToken) =>
        await BeginAgentStreamRegistration(connectionId, writer, cancellationToken).Registered;

    internal AgentStreamRegistration BeginAgentStreamRegistration(
        ConnectionId connectionId,
        IAsyncStreamWriter<GatewayToNodeMessage> writer,
        CancellationToken cancellationToken) =>
        BeginAgentStreamRegistration(new AgentStreamEntry(connectionId, writer, restrictToBackends: false), cancellationToken);

    internal AgentStreamRegistration BeginSpaceStreamRegistration(
        ConnectionId connectionId,
        IAsyncStreamWriter<GatewayToNodeMessage> writer,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? confirmDrained = null) =>
        BeginAgentStreamRegistration(new AgentStreamEntry(connectionId, writer, restrictToBackends: true, confirmDrained),
            cancellationToken);

    internal AgentStreamRegistration BeginMemberStreamRegistration(
        ConnectionId connectionId, IAsyncStreamWriter<GatewayToNodeMessage> writer,
        CancellationToken cancellationToken, MemberReceiverReservation receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver.AdmitFrameAsync);
        ArgumentNullException.ThrowIfNull(receiver.ConfirmAsync);
        return BeginAgentStreamRegistration(new AgentStreamEntry(connectionId, writer, restrictToBackends: true,
            receiver.ConfirmAsync, receiver.AdmitFrameAsync, receiver.TransferTarget), cancellationToken);
    }

    private AgentStreamRegistration BeginAgentStreamRegistration(AgentStreamEntry entry, CancellationToken cancellationToken)
    {
        AgentStreamEntry? previous;
        lock (_agentRegistrationGate)
        {
            ObjectDisposedException.ThrowIf(_agentRegistrationsClosed, this);
            cancellationToken.ThrowIfCancellationRequested();
            _agentStreamsByConnection.TryGetValue(entry.Connection, out previous);
            _agentRegistrations.Add(entry);
            _agentStreamsByConnection[entry.Connection] = entry;
        }

        if (previous is not null) _ = CloseAgentRegistration(previous);
        _ = CompleteAgentRegistrationAsync(entry, cancellationToken);
        return new(() => CloseAgentRegistrationFromCaller(entry), () =>
        {
            lock (_agentRegistrationGate) return CanWriteToAgentRegistration(entry);
        }, entry.Registered.Task, entry.Cleanup.Task, sessionId => TryBindBackend(entry, sessionId),
            sessionId => UnbindBackend(entry, sessionId));
    }

    private bool TryBindBackend(AgentStreamEntry entry, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        lock (_agentRegistrationGate)
        {
            return CanWriteToAgentRegistration(entry) && entry.BackendSessions?.Add(sessionId) == true;
        }
    }

    private void UnbindBackend(AgentStreamEntry entry, string sessionId)
    {
        lock (_agentRegistrationGate) entry.BackendSessions?.Remove(sessionId);
    }

    private async Task CompleteAgentRegistrationAsync(AgentStreamEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            Task Receive(GatewayToNodeMessage message, CancellationToken ct) => OnAgentMessageAsync(entry, message, ct);
            Task Transfer(GatewayToNodeMessage message, Guid? attempt, CancellationToken ct) =>
                OnAgentMessageAsync(entry, message, ct, attempt);
            var subscription = await (_backplane switch
            {
                NatsRelayBackplane nats when entry.TransferTarget is not null =>
                    SubscribeAgentTransfersAsync(nats, entry, Transfer, cancellationToken),
                NatsRelayBackplane nats when entry.ConfirmDrained is not null =>
                    nats.SubscribeObservedConnectionAsync(entry.Connection, Receive, cancellationToken),
                _ => _backplane.SubscribeConnectionAsync(entry.Connection, Receive, cancellationToken)
            }).ConfigureAwait(false);
            bool ended;
            lock (_agentRegistrationGate)
            {
                // The first inbox may have ended while the final one was being confirmed.
                ended = entry.ConfirmDrained is not null && subscription is IObservedSubscription { Listening: false };
                if (!ended && !cancellationToken.IsCancellationRequested && IsCurrentAgentRegistration(entry))
                {
                    entry.Subscription = subscription;
                    entry.Registered.SetResult();
                    return;
                }
            }
            // A closed or canceled attempt owns its late subscription until disposal.
            await DisposeSubscriptionAsync(entry, subscription).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (ended)
                throw new InvalidOperationException("A receiver inbox ended before registration completed.");
            entry.Registered.SetResult();
        }
        catch (OperationCanceledException ex)
        {
            _ = CloseAgentRegistration(entry);
            entry.Registered.SetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            _ = CloseAgentRegistration(entry);
            entry.Registered.SetException(ex);
        }
    }

    private async Task OnAgentMessageAsync(
        AgentStreamEntry entry, GatewayToNodeMessage message, CancellationToken cancellationToken, Guid? attempt = null)
    {
        var previous = _agentCallback.Value;
        _agentCallback.Value = entry;
        try
        {
            if (message.CloseSession is { } close)
                EndSession(new SessionId(close.SessionId), SessionCloseReason.Completed);
            if (entry.TransferTarget is { } target && message.Frame is { } frame)
            {
                // Never consume an untracked remote reply at a covered receiver.
                if (attempt is { } id && id != Guid.Empty && entry.Connection ==
                    SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle))
                    await ReceiveTransferAsync(entry, message, new(id, target, frame.SessionId), cancellationToken);
                return;
            }
            if (attempt is null)
                await WriteToAgentRegistrationAsync(entry, message, cancellationToken, authorize: null);
        }
        finally
        {
            _agentCallback.Value = previous;
        }
    }

    /// <summary>
    /// Remove the current bridge's writer and await disposal of an installed inbox. A pending
    /// subscription takes care of its own late result. Callers that can reuse a ConnectionId
    /// can close the exact registration via <see cref="BeginAgentStreamRegistration"/>.
    /// </summary>
    public Task UnregisterAgentStreamAsync(ConnectionId connectionId)
    {
        if (_agentCallback.Value is { } callback && callback.Connection == connectionId)
            return CloseAgentRegistrationFromCaller(callback);

        return _agentStreamsByConnection.TryGetValue(connectionId, out var entry)
            ? CloseAgentRegistrationFromCaller(entry)
            : Task.CompletedTask;
    }

    private Task CloseAgentRegistrationFromCaller(AgentStreamEntry entry)
    {
        // An inbox disposal can wait for this very callback.
        var inOwnCallback = ReferenceEquals(_agentCallback.Value, entry);
        var disposal = CloseAgentRegistration(entry);
        return inOwnCallback ? Task.CompletedTask : disposal;
    }

    private bool IsCurrentAgentRegistration(AgentStreamEntry entry) =>
        _agentStreamsByConnection.TryGetValue(entry.Connection, out var current) && ReferenceEquals(current, entry);

    private Task CloseAgentRegistration(AgentStreamEntry entry)
    {
        IAsyncDisposable? subscription;
        Task? write;
        lock (_agentRegistrationGate)
        {
            if (entry.Closed) return Task.CompletedTask;
            entry.Closed = true;
            _agentStreamsByConnection.TryRemove(new KeyValuePair<ConnectionId, AgentStreamEntry>(entry.Connection, entry));
            entry.BackendSessions?.Clear();
            subscription = entry.Subscription;
            entry.Subscription = null;
            write = entry.AdmittedWrite?.Task;
        }

        var disposal = subscription is null ? Task.CompletedTask : DisposeSubscriptionAsync(entry, subscription);
        _ = ObserveAgentCleanupAsync(entry, disposal, write ?? Task.CompletedTask);
        return disposal;
    }

    private static async Task DisposeSubscriptionAsync(AgentStreamEntry entry, IAsyncDisposable subscription)
    {
        // Some adapters preserve best-effort unsubscribe for ordinary connections.
        // Both a late and an installed receiver need the actual disposal outcome.
        if (entry.ConfirmDrained is not null && subscription is IObservedSubscription observed)
            await observed.DisposeObservedAsync().ConfigureAwait(false);
        else
            await subscription.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ObserveAgentCleanupAsync(AgentStreamEntry entry, Task disposal, Task write)
    {
        var cleanup = Task.WhenAll(entry.Registered.Task, disposal, write);
        try
        {
            await cleanup.ConfigureAwait(false);
            // Close sealed admission under the gate and the admitted writer has published
            // its outcome. A replacement at the same address has no part in this receipt.
            if (entry.ConfirmDrained is { } confirm && !entry.DrainUncertain)
                await ConfirmReceiverDrainedAsync(confirm).ConfigureAwait(false);
            entry.Cleanup.SetResult();
        }
        catch (OperationCanceledException ex) when (cleanup.IsCanceled)
        {
            entry.Cleanup.SetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            entry.Cleanup.SetException(cleanup.Exception!.InnerExceptions);
            // A replaced entry may have no caller awaiting its cleanup.
            _ = entry.Cleanup.Task.Exception;
            _logger.LogDebug("Agent registration cleanup failed errorType={ErrorType}", ex.GetType().Name);
        }
        finally
        {
            lock (_agentRegistrationGate) _agentRegistrations.Remove(entry);
        }
    }

    private static async Task ConfirmReceiverDrainedAsync(Func<CancellationToken, Task> confirm)
    {
        try
        {
            // Keep storage off the grain turn, including work done synchronously before
            // the first await. Bound our wait independently of the caller's cancellation.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var token = deadline.Token;
            await Task.Run(() => confirm(token), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Local cleanup succeeded. A lost acknowledgement remains unresolved in storage.
        }
    }

    // ---------------------------------------------------------------------------
    // RelaySession lifecycle
    // ---------------------------------------------------------------------------

    /// <summary>Record an opened session and its participants + MCP/space context (seeds the local cache).
    /// <paramref name="payloadPolicy"/> seeds the per-session payload limit tracker (F1); when null
    /// the default policy from <see cref="DomainPayloadLimitPolicy"/> is used.</summary>
    public void OpenSession(
        SessionId id,
        NodeId agent,
        NodeId publisher,
        McpServerId mcpServerId,
        SpaceId spaceId,
        ConnectionId agentConnectionId = default,
        DomainPayloadLimitPolicy? payloadPolicy = null,
        bool isHttpCloud = false,
        bool isMemberPublisher = false)
    {
        // 022: AgentConnectionId recorded so publisher→agent frames can be routed to the
        // exact bridge stream rather than to the shared NodeId slot.
        _routes[id] = new SessionRouteInfo(agent, publisher, mcpServerId, spaceId, agentConnectionId, isHttpCloud, isMemberPublisher);

        // F1: seed the per-session payload limit tracker with the negotiated policy.
        _payloadTrackers[id] = new PayloadLimitTracker(payloadPolicy);

        // A revoke can terminate the session between its admission and this registration.
        if (_ended.ContainsKey(id))
            CloseSession(id);
    }

    /// <summary>
    /// Increment 1 (HTTP MCP direct-to-Space): pushes HttpMcpProxyGrain's response bytes to its
    /// consumer. This is the ONLY http_cloud delivery path (the grain never returns bytes to its
    /// caller — Crux Finding 13), so it independently applies what ForwardFrameAsync's request
    /// leg gets for free: byte accounting into the same ByteAccumulator/flush-to-
    /// ISessionGrain.RecordBytesAsync pipeline, and delivery via the same local-fast-path-then-
    /// backplane primitive (SendToConnectionAsync) every other push in this file uses — NOT
    /// IRelayBackplane.PublishToConnectionAsync directly, which would silently no-op under
    /// NullRelayBackplane (single-silo/no-NATS — see Crux Finding 13).
    ///
    /// Finding 16 (M3) — corrected reasoning vs. the pre-review draft: the per-session
    /// PayloadLimitTracker looked up here is a BEST-EFFORT, byte-accounting-parity check only,
    /// not the authoritative response-leg cap. `_payloadTrackers` only has an entry on a silo
    /// that has already called OpenSession/GetRouteAsync for this session — under 2-silo random
    /// Orleans placement, HttpMcpProxyGrain's activation silo routinely has neither, so a missing
    /// tracker here is a NORMAL cross-silo placement outcome, not evidence the session is closed
    /// (the pre-review draft's comment claimed the opposite). The AUTHORITATIVE response-leg cap
    /// (PayloadLimitPolicy.DefaultSessionHardLimitBytes) is enforced inside the grain itself,
    /// per ConsumerUpstream, which is reliable regardless of which silo the grain activates on —
    /// see HttpMcpProxyGrain.ConsumerUpstream.BytesPushed. When a tracker IS present here
    /// (same-silo or a prior cache-fill), it still enforces/accounts exactly like the request leg
    /// for parity, and a violation here still tears the session down the same way.
    ///
    /// On a limit violation: sends PayloadLimitExceeded + CloseSession to the consumer, evicts
    /// the route (mirrors ForwardFrameAsync's existing violation handling), and returns false so
    /// the caller (HttpMcpProxyGrain) knows the response was NOT pushed.
    ///
    /// TODO(optional, Finding 16 S7 — not implemented, deliberately, per the reconciliation's
    /// "mark optional, don't force"): request-leg frames get McpToolCallInspector telemetry for
    /// free inside ForwardFrameAsync (frame.Enc/frame.Meta branch); this response-leg push
    /// bypasses that entirely, so http_cloud sessions' tool-call telemetry is currently
    /// request-only, not full-duplex. Parity would mean an _inspector.Observe/ObserveMetadata
    /// call here mirroring ForwardFrameAsync's — left undone this increment; not a correctness
    /// or security gap, purely an observability completeness one.
    /// </summary>
    public Task<bool> PushHttpCloudResponseAsync(
        SessionId sessionId, ConnectionId consumerConnectionId, byte[] responseBytes, CancellationToken cancellationToken) =>
        PushHttpCloudResponseAsync(sessionId, consumerConnectionId, responseBytes, cancellationToken, null);

    internal readonly record struct HttpLocalWrite(CancellationToken Token, bool IsReply);

    internal async Task<bool> PushHttpCloudResponseAsync(
        SessionId sessionId, ConnectionId consumerConnectionId, byte[] responseBytes, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? authorizeOutput, bool memberDispatchError = false,
        HttpLocalWrite? localWrite = null)
    {
        // Framing: deliver every http_cloud response as a NEWLINE-TERMINATED JSON-RPC line, matching
        // the newline-delimited framing every other backend already uses — a stdio publisher emits
        // "{...}\n", and SpaceBackendSession.SendLineAsync likewise appends '\n' on the REQUEST leg.
        // HttpMcpProxyGrain builds this response from a raw HTTP JSON body with NO trailing newline,
        // so without this a LINE-BUFFERED consumer — the Space aggregator's
        // SpaceBackendSession.OnInboundBytesAsync — never sees a COMPLETE line, buffers the response
        // forever, and the backend handshake hangs until PerBackendTimeout (the http_cloud ×
        // aggregator "a granted server surfaces no tools" bug: initialize/tools/list time out, the
        // open silently fails, the server vanishes from the catalog). Harmless to a per-frame JSON
        // consumer (a gRPC/CLI node bridge): trailing whitespace after a JSON value is ignored by
        // JSON parsers, and stdio MCP clients require newline delimiting anyway. Idempotent — the
        // length check never double-terminates a response that already ends in '\n'.
        //
        // Byte-accounting: the framing '\n' is added BEFORE the per-session PayloadLimitTracker
        // check below, so the (best-effort, half-the-silos) tracker counts the delivered wire size
        // — deliberate parity with the stdio path, whose frames already carry their own '\n' inside
        // the counted Ciphertext.Length. The authoritative grain-owned cap
        // (HttpMcpProxyGrain.ConsumerUpstream.BytesPushed) counts the unframed bytes; the 1-byte
        // difference only matters for a response whose compact JSON is EXACTLY the 16 MiB
        // per-message limit (frames to 16 MiB + 1 → a spurious PayloadLimitExceeded+reconnect, never
        // corruption). Left as documented parity — an stdio 16 MiB+'\n' line is gRPC-rejected before
        // the tracker anyway, so http_cloud is if anything more lenient here.
        if (responseBytes.Length == 0 || responseBytes[^1] != (byte)'\n')
        {
            var framed = new byte[responseBytes.Length + 1];
            Array.Copy(responseBytes, framed, responseBytes.Length);
            framed[^1] = (byte)'\n';
            responseBytes = framed;
        }

        if (AccountHttpResponse(sessionId, responseBytes.Length) is { } exceeded)
        {
            await NotifyHttpLimitAsync(sessionId, consumerConnectionId, exceeded, localWrite?.Token ?? cancellationToken);
            return false;
        }
        // Finding 16 (M3): a missing tracker here is a normal cross-silo placement outcome (see
        // this method's doc comment above) — still attempt best-effort delivery; the
        // AUTHORITATIVE cap was already enforced by the caller (HttpMcpProxyGrain) before this
        // method was ever invoked. SendToConnectionAsync/backplane also no-op harmlessly against
        // a long-gone consumer stream.

        var message = new GatewayToNodeMessage
        {
            Frame = new RelayFrame
            {
                SessionId = sessionId.Value,
                Direction = "server_to_client",
                Ciphertext = Google.Protobuf.ByteString.CopyFrom(responseBytes)
            }
        };
        return await DeliverToConnectionAsync(consumerConnectionId, message, cancellationToken, authorizeOutput,
            memberDispatchError, localWrite) == FrameForwardOutcome.Delivered;
    }

    // Accounting is synchronous at writer admission. Control messages need
    // the same writer and must be sent only after releasing its semaphore.
    private PayloadLimitExceeded? AccountHttpResponse(SessionId sessionId, int wireBytes)
    {
        if (!_payloadTrackers.TryGetValue(sessionId, out var tracker)) return null;
        var violation = tracker.RecordFrame(wireBytes);
        if (violation != PayloadLimitViolation.None)
        {
            var perMessage = violation == PayloadLimitViolation.PerMessage;
            return new PayloadLimitExceeded
            {
                SessionId = sessionId.Value,
                LimitName = perMessage ? "per_message_limit" : "session_hard_limit",
                LimitBytes = (ulong)(perMessage ? tracker.Policy.PerMessageLimitBytes : tracker.Policy.SessionHardLimitBytes)
            };
        }
        _byteAccumulators.GetOrAdd(sessionId, _ => new ByteAccumulator()).Add(0, wireBytes);
        return null;
    }

    private async Task NotifyHttpLimitAsync(SessionId sessionId, ConnectionId connection, PayloadLimitExceeded limit,
        CancellationToken ct)
    {
        _logger.LogWarning("Payload limit {LimitName} exceeded (http_cloud response push) session={SessionId}",
            limit.LimitName, sessionId.Value);
        EndSession(sessionId, SessionCloseReason.PayloadLimitExceeded);
        await SendToConnectionAsync(connection, new GatewayToNodeMessage { PayloadLimitExceeded = limit }, ct);
        await SendToConnectionAsync(connection, new GatewayToNodeMessage
        {
            CloseSession = new CloseSession { SessionId = sessionId.Value, Reason = limit.LimitName }
        }, ct);
    }

    /// <summary>
    /// Increment 1 (HTTP MCP direct-to-Space): releases ONE consumer session's upstream MCP
    /// session inside its HttpMcpProxyGrain (Crux Finding 14 — per-session upstream, so closing
    /// a session must release it, not rely on server-wide idle eviction). Called from Task 5's
    /// four authoritative session-close paths (Finding 16, M1 added the 4th): the payload-limit-
    /// violation branch inside `ForwardFrameAsync`, `NodeGatewayService.HandleCloseSessionAsync`
    /// (peer-initiated close), `SessionTerminator.TerminateSessionAsync` (revoke/delete), and
    /// `NodeGatewayService`'s agent-bridge-disconnect teardown loop (the most common close of
    /// all). Best-effort — swallows failures (mirrors SessionTerminator.SendBestEffortAsync's
    /// spirit) so a dead/unreachable grain activation never blocks session teardown. NOT called
    /// from the periodic SweepClosedSessionsAsync cache-eviction sweep — that only prunes a stale
    /// LOCAL cache on silos that never saw the authoritative close; the grain's entry was already
    /// released once by whichever of the four paths above did the authoritative close.
    /// </summary>
    public async Task CloseHttpCloudConsumerSessionAsync(McpServerId mcpServerId, SessionId consumerSessionId, CancellationToken cancellationToken)
    {
        try
        {
            await _httpMcpProxyGrainFactory(mcpServerId.Value).CloseConsumerSessionAsync(consumerSessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("CloseHttpCloudConsumerSessionAsync failed serverId={ServerId} session={SessionId} errorType={ErrorType}",
                mcpServerId.Value, consumerSessionId.Value, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Finding 16, M3: called by HttpMcpProxyGrain when ITS OWN grain-owned cumulative byte
    /// counter (reliable regardless of which silo the grain activated on) detects a
    /// session_hard_limit violation on the response leg. Mirrors PushHttpCloudResponseAsync's own
    /// violation-handling shape exactly (same two messages, same eviction) — just invoked
    /// directly from the grain instead of via a `_payloadTrackers` lookup that might not even
    /// exist on this silo (see PushHttpCloudResponseAsync's doc comment for why that lookup alone
    /// is not authoritative).
    /// </summary>
    public async Task CloseForResponsePayloadLimitAsync(SessionId sessionId, ConnectionId consumerConnectionId, CancellationToken cancellationToken)
    {
        const string limitName = "session_hard_limit";
        var limitBytes = (ulong)DomainPayloadLimitPolicy.DefaultSessionHardLimitBytes;
        _logger.LogWarning(
            "Payload limit {LimitName} exceeded (http_cloud response push, grain-owned) session={SessionId}",
            limitName, sessionId.Value);

        // Runs inside HttpMcpProxyGrain's push, which must not wait for the store. The route is
        // refused from here on (and on the consumer's instance once it gets the CloseSession);
        // the sweep records the close on the SessionGrain.
        EndSession(sessionId, SessionCloseReason.PayloadLimitExceeded);
        await SendToConnectionAsync(consumerConnectionId, new GatewayToNodeMessage
        {
            PayloadLimitExceeded = new PayloadLimitExceeded { SessionId = sessionId.Value, LimitName = limitName, LimitBytes = limitBytes }
        }, cancellationToken);
        await SendToConnectionAsync(consumerConnectionId, new GatewayToNodeMessage
        {
            CloseSession = new CloseSession { SessionId = sessionId.Value, Reason = limitName }
        }, cancellationToken);
    }

    /// <summary>
    /// Ends a session on this instance for good: evicts its route and refuses to resolve it again.
    /// Use <see cref="CloseSession"/> when only the local cache has to go and the session itself
    /// may continue (a publisher stream that reconnects).
    /// </summary>
    internal void EndSession(SessionId id, SessionCloseReason reason)
    {
        _ended.TryAdd(id, new EndedSession(reason, Confirmed: false, DateTimeOffset.UtcNow));
        CloseSession(id);
    }

    /// <summary>
    /// <see cref="EndSession"/>, then the authoritative close on the SessionGrain, so no other
    /// instance can resolve the session either. Returns false when the grain did not confirm; the
    /// session stays refused here and the sweep repeats the close.
    /// </summary>
    internal async Task<bool> EndSessionAsync(SessionId id, SessionCloseReason reason, Func<ISessionGrain>? grain = null)
    {
        EndSession(id, reason);
        try
        {
            await (grain?.Invoke() ?? _sessionGrainFactory(id.Value)).CloseAsync(reason).WaitAsync(EndSessionTimeout);
            _ended[id] = new EndedSession(reason, Confirmed: true, DateTimeOffset.UtcNow);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Session close was not confirmed session={SessionId} errorType={ErrorType}",
                id.Value, ex.GetType().Name);
            return false;
        }
    }

    // Callers include grains that must not be blocked by a slow store.
    private static readonly TimeSpan EndSessionTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Close a session: flush any remaining accumulated bytes to the SessionGrain, evict the
    /// local route, tool-call buffers, and payload limit tracker.
    /// </summary>
    public void CloseSession(SessionId id)
    {
        if (_routes.TryRemove(id, out var old))
        {
            if (old.IsMemberPublisher) CancelPublisherOffer(old.Publisher, id.Value);
            if (_streamsByNode.TryGetValue(old.Publisher, out var stream)) stream.Sessions.TryRemove(id.Value, out _);
        }
        _inspector.ForgetSession(id);

        // F1: evict the payload limit tracker so it does not leak memory for closed sessions.
        _payloadTrackers.TryRemove(id, out _);

        // 018-Bug3: flush any remaining bytes collected since the last periodic flush so the
        // final counters appear in the console Sessions view. Fire-and-forget (best-effort).
        if (_byteAccumulators.TryRemove(id, out var acc))
        {
            var (c2s, s2c) = acc.Drain();
            if (c2s > 0 || s2c > 0)
            {
                // F22: keep the discarded Task observable to tests via _lastCloseFlush so they
                // can await completion deterministically. Production behaviour is unchanged
                // (still fire-and-forget — no caller awaits CloseSession).
                _lastCloseFlush = FlushSessionAsync(id, c2s, s2c, isClose: true);
            }
        }
    }

    /// <summary>
    /// Find all sessions in which the given PUBLISHER node participates (from the local route
    /// cache). Used on PUBLISHER stream teardown so cache entries do not leak after disconnect.
    ///
    /// 022: do NOT call this for agent teardown — it would match all sessions for the shared
    /// NodeId, nuking sibling bridges' sessions. Use <see cref="FindSessionsForConnection"/>
    /// for agent teardown (LOCKED #4, 022).
    /// </summary>
    public IReadOnlyCollection<SessionId> FindSessionsForNode(NodeId nodeId)
    {
        var matches = new List<SessionId>();
        foreach (var kvp in _routes)
        {
            if (kvp.Value.Agent == nodeId || kvp.Value.Publisher == nodeId)
                matches.Add(kvp.Key);
        }
        return matches;
    }

    /// <summary>
    /// 022: Find all sessions opened by a specific agent bridge stream (from the local route
    /// cache). Used on AGENT stream teardown to close only the sessions that THIS specific
    /// bridge opened, not all sessions for the shared NodeId (LOCKED #4, 022).
    /// </summary>
    public IReadOnlyCollection<SessionId> FindSessionsForConnection(ConnectionId connectionId)
    {
        var matches = new List<SessionId>();
        foreach (var kvp in _routes)
        {
            if (kvp.Value.AgentConnectionId == connectionId)
                matches.Add(kvp.Key);
        }
        return matches;
    }

    /// <summary>
    /// The sessions of every consumer that this instance serves. Bridges end theirs with their
    /// stream; those of an app at <c>/mcp</c> have no stream here.
    /// </summary>
    internal IReadOnlyCollection<SessionId> FindSessionsOfLocalConsumers() =>
        [.. _routes.Where(route => _agentStreamsByConnection.ContainsKey(route.Value.AgentConnectionId))
            .Select(route => route.Key)];

    /// <summary>
    /// Local-cache peek of a session's participants — NO control-plane fallback. Returns null
    /// if the session is not cached on this machine. Used to assert the local route cache does
    /// not leak after stream teardown (ARCH-CRITICAL-1); routing itself uses <see cref="GetRouteAsync"/>.
    /// </summary>
    public (NodeId Agent, NodeId Publisher)? GetParticipants(SessionId id)
        => _routes.TryGetValue(id, out var route) ? (route.Agent, route.Publisher) : null;

    /// <summary>
    /// Resolve a session's route from the local cache, falling back to the Orleans control
    /// plane (and caching the result). Returns null for unknown sessions.
    /// </summary>
    public async Task<SessionRouteInfo?> GetRouteAsync(SessionId id, CancellationToken cancellationToken)
    {
        if (_ended.ContainsKey(id))
            return null;
        if (_routes.TryGetValue(id, out var cached))
            return cached;

        var resolved = await _routeResolver.ResolveAsync(id, cancellationToken);
        // The session can end while the resolver is answering with its last live state.
        if (_ended.ContainsKey(id))
            return null;
        if (resolved is { } route)
        {
            _routes[id] = route;
            // MAJOR-1 fix: when filling the route cache from the Orleans resolver (cross-silo path)
            // we must also seed a payload limit tracker so ForwardFrameAsync enforces limits.
            // OpenSession does this on the home silo; cross-silo activations miss it because
            // OpenSession was never called here. Use the default policy (same as NodeGatewayService
            // passes to OpenSession on the home silo — see NodeGatewayService.cs line ~1169).
            _payloadTrackers.TryAdd(id, new PayloadLimitTracker());
            if (_ended.ContainsKey(id))
            {
                CloseSession(id);
                return null;
            }
        }
        return resolved;
    }

    /// <summary>
    /// Send a message to a publisher node — local fast path if its stream is on this machine,
    /// otherwise over the backplane to whichever machine holds it. Returns false if undeliverable.
    /// </summary>
    public async Task<bool> SendToNodeAsync(NodeId nodeId, GatewayToNodeMessage message, CancellationToken cancellationToken)
    {
        if (message.MemberForward is not null || message.MemberDispatchOffer is not null ||
            message.MemberDispatchDecision is not null || message.MemberLeaseDecision is not null) return false;
        var local = await WriteLocalAsync(nodeId, message, cancellationToken);
        if (local.HasValue)
            return local.Value == FrameForwardOutcome.Delivered;
        return await _backplane.PublishToNodeAsync(nodeId, message, cancellationToken);
    }

    /// <summary>
    /// 022/Step-A: send a message to an AGENT bridge stream identified by ConnectionId —
    /// local fast path if its stream is on this machine, otherwise over the backplane to
    /// whichever machine holds it. Mirrors <see cref="SendToNodeAsync"/> for the agent end.
    /// Returns false if undeliverable.
    /// </summary>
    public async Task<bool> SendToConnectionAsync(ConnectionId connectionId, GatewayToNodeMessage message, CancellationToken cancellationToken) =>
        await DeliverToConnectionAsync(connectionId, message, cancellationToken, null) == FrameForwardOutcome.Delivered;

    private async Task<FrameForwardOutcome> DeliverToConnectionAsync(ConnectionId connectionId, GatewayToNodeMessage message,
        CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? authorizeOutput,
        bool memberDispatchError = false, HttpLocalWrite? localWrite = null)
    {
        var local = await WriteLocalToConnectionAsync(connectionId, message, cancellationToken, authorizeOutput, localWrite);
        if (local.HasValue)
            return local.Value ? FrameForwardOutcome.Delivered : FrameForwardOutcome.DeliveryUnknown;

        if (authorizeOutput is not null || memberDispatchError)
        {
            if (_backplane is NatsRelayBackplane nats)
                return await PublishTransferAsync(nats, connectionId, message, authorizeOutput, cancellationToken);
            // A single-node installation cannot reach a remote writer.
            if (_backplane is NullRelayBackplane) return FrameForwardOutcome.PeerUnavailable;
            // Network adapters must implement correlated employee delivery.
            if (_transfers is not null) return FrameForwardOutcome.Rejected;
        }
        if (authorizeOutput is not null)
        {
            if (!await AuthorizeOutputAsync(authorizeOutput, cancellationToken)) return FrameForwardOutcome.Rejected;
            cancellationToken.ThrowIfCancellationRequested();
        }
        return ClassifyBackplaneResult(await _backplane.PublishToConnectionAsync(connectionId, message, cancellationToken));
    }

    /// <summary>
    /// Forward a frame to the opposite end of the session. Resolves the peer from the control
    /// plane (never the wire target), records tool-call telemetry, then delivers locally or
    /// over the backplane. Returns false if the session is unknown, the sender is not part of
    /// it, or the peer is unreachable.
    ///
    /// ARCH-HIGH-3 preserved: a delivery failure to the peer must NOT take down the sender's
    /// stream — WriteLocalAsync/backplane swallow IO errors and report undeliverable.
    ///
    /// 018-Bug3: payload size (frame.Ciphertext.Length) is accumulated in-memory by direction
    /// (sender == Agent → client→server; sender == Publisher → server→client). The accumulator
    /// is flushed to ISessionGrain.RecordBytesAsync periodically and on CloseSession.
    ///
    /// 022: publisher→agent frames are routed to <see cref="SessionRouteInfo.AgentConnectionId"/>
    /// (connection-keyed) instead of the agent's NodeId, so the correct bridge stream among N
    /// concurrent bridges receives the frame.
    /// </summary>
    public async Task<bool> ForwardFrameAsync(
        NodeId senderNode,
        RelayFrame frame,
        CancellationToken cancellationToken) =>
        await ForwardFrameWithOutcomeAsync(senderNode, frame, cancellationToken) == FrameForwardOutcome.Delivered;

    /// <summary>
    /// Detailed forwarding result for retry-sensitive callers. Only
    /// <see cref="FrameForwardOutcome.PeerUnavailable"/> proves that the payload was not delivered
    /// and is therefore safe to retry. A failed local gRPC write or NATS publish is ambiguous: the
    /// peer may have accepted the frame before the failure became observable.
    /// </summary>
    internal Task<FrameForwardOutcome> ForwardFrameWithOutcomeAsync(
        NodeId senderNode,
        RelayFrame frame,
        CancellationToken cancellationToken,
        bool memberAuthorized = false,
        Func<CancellationToken, Task<bool>>? authorizePersonal = null, MemberToolDispatchStamp? memberTool = null) =>
        ForwardFrameCoreAsync(senderNode, frame, cancellationToken, memberAuthorized, null, "", authorizePersonal, memberTool);

    // The live route may already belong to a replacement session.
    internal Task CancelRestrictedMemberToolAsync(MemberActionDispatch dispatch, CancellationToken ct) =>
        _httpMcpProxyGrainFactory(dispatch.Evidence.ServerId).CancelRestrictedMemberToolAsync(dispatch, ct);

    internal async Task<FrameForwardOutcome> ForwardRestrictedMemberToolAsync(NodeId senderNode, RelayFrame frame,
        MemberActionDispatch dispatch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dispatch?.Evidence is not { } evidence || frame.Direction != "client_to_server")
            return FrameForwardOutcome.GrantUnavailable;

        var remaining = dispatch.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(5))
            return FrameForwardOutcome.GrantUnavailable;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining);
        try
        {
            return await ForwardFrameCoreAsync(senderNode, frame, deadline.Token, true, null, "",
                memberTool: evidence, restrictedAction: dispatch);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The start acknowledgement may be lost around the timeout.
            // Never treat this as proof of non-delivery or reopen the request.
            return FrameForwardOutcome.DeliveryUnknown;
        }
    }

    private async Task<FrameForwardOutcome> ForwardFrameCoreAsync(NodeId senderNode, RelayFrame frame,
        CancellationToken cancellationToken, bool memberAuthorized, MemberPublisherStream? outputSource,
        string leaseId, Func<CancellationToken, Task<bool>>? authorizePersonal = null,
        MemberToolDispatchStamp? memberTool = null, MemberActionDispatch? restrictedAction = null)
    {
        var sessionId = new SessionId(frame.SessionId);
        var route = await GetRouteAsync(sessionId, cancellationToken);
        if (route is not { } r)
            return restrictedAction is null ? FrameForwardOutcome.PeerUnavailable : FrameForwardOutcome.GrantUnavailable;

        // A witnessed choice belongs to one live employee HTTP session. Do not let a lost or
        // replaced route rebind it, forward it to a publisher or cause a retry on a new session.
        if (memberTool is not null && (!memberAuthorized || authorizePersonal is not null ||
            outputSource is not null || !r.IsHttpCloud || r.Agent != senderNode ||
            senderNode.Value != WellKnownNodeIds.AggregatorSentinelNodeId || frame.Enc != 0 || frame.Meta is not null ||
            memberTool.ServerId != r.McpServerId.Value || memberTool.ConnectionId != r.AgentConnectionId.Value ||
            memberTool.SessionId != sessionId.Value))
            return FrameForwardOutcome.GrantUnavailable;

        if (restrictedAction is not null && (memberTool != restrictedAction.Evidence ||
            !MemberActionOffer.Matches(restrictedAction, frame.Ciphertext.ToByteArray(), r.AgentConnectionId, sessionId)))
            return FrameForwardOutcome.GrantUnavailable;

        Func<CancellationToken, Task<bool>>? authorizeOutput = null;
        bool isClientToServer;
        if (r.Agent == senderNode)
        {
            if (outputSource is not null) return FrameForwardOutcome.Rejected;
            // The public frame entry point never supplies member authority.
            // A lost marker on either side cannot demote a local request.
            if (!r.IsHttpCloud && (r.IsMemberPublisher != memberAuthorized ||
                (memberAuthorized && senderNode.Value != WellKnownNodeIds.AggregatorSentinelNodeId)))
                return FrameForwardOutcome.Rejected;
            // Agent → publisher direction: route by publisher NodeId (unchanged).
            isClientToServer = true;
        }
        else if (r.Publisher == senderNode && !memberAuthorized)
        {
            if (r.IsMemberPublisher != (outputSource is not null)) return FrameForwardOutcome.Rejected;
            if (outputSource is not null)
            {
                authorizeOutput = outputSource.PrepareOutput(r, leaseId, frame);
                if (authorizeOutput is null) return FrameForwardOutcome.Rejected;
            }
            // Publisher → agent direction: route by AgentConnectionId (022).
            isClientToServer = false;
        }
        else
        {
            return FrameForwardOutcome.Rejected; // sender is not part of this session — drop
        }

        // F1: enforce payload limits BEFORE accounting and forwarding.
        // Check per-message and cumulative session limits using the tracker seeded at OpenSession.
        // On any violation: emit PayloadLimitExceeded + CloseSession to the sender, CloseSession
        // to the peer, evict the session, and return false (fail securely, do not just log).
        var payloadBytes = frame.Ciphertext.Length;
        if (_payloadTrackers.TryGetValue(sessionId, out var tracker))
        {
            var violation = tracker.RecordFrame(payloadBytes);
            if (violation != PayloadLimitViolation.None)
            {
                var limitName = violation == PayloadLimitViolation.PerMessage
                    ? "per_message_limit"
                    : "session_hard_limit";
                var limitBytes = violation == PayloadLimitViolation.PerMessage
                    ? (ulong)tracker.Policy.PerMessageLimitBytes
                    : (ulong)tracker.Policy.SessionHardLimitBytes;

                _logger.LogWarning(
                    "Payload limit {LimitName} exceeded session={SessionId} bytes={Bytes} violator={ViolatorNode}",
                    limitName, sessionId.Value, payloadBytes, senderNode.Value);

                // Build enforcement messages.
                var exceeded = new GatewayToNodeMessage
                {
                    PayloadLimitExceeded = new PayloadLimitExceeded
                    {
                        SessionId = sessionId.Value,
                        LimitName = limitName,
                        LimitBytes = limitBytes
                    }
                };
                var closeMsg = new GatewayToNodeMessage
                {
                    CloseSession = new CloseSession
                    {
                        SessionId = sessionId.Value,
                        Reason = limitName
                    }
                };

                // End the session first so any concurrent call also sees it as gone, here and on
                // the other instances.
                await EndSessionAsync(sessionId, SessionCloseReason.PayloadLimitExceeded);

                // Notify the violating sender (PayloadLimitExceeded then CloseSession).
                if (isClientToServer)
                {
                    // Agent is the sender.
                    if (r.AgentConnectionId != default)
                    {
                        await SendToConnectionAsync(r.AgentConnectionId, exceeded, cancellationToken);
                        await SendToConnectionAsync(r.AgentConnectionId, closeMsg, cancellationToken);
                    }
                    else
                    {
                        await SendToNodeAsync(r.Agent, exceeded, cancellationToken);
                        await SendToNodeAsync(r.Agent, closeMsg, cancellationToken);
                    }
                    // Increment 1 (Crux Finding 5/14): for an http_cloud session there is no
                    // publisher stream to notify — release this consumer's upstream MCP session
                    // inside HttpMcpProxyGrain instead of a wasted SendToNodeAsync(NodeId.Empty,
                    // ...) no-op (per-session upstream means a session close must always release
                    // it, not just leave it for idle GC).
                    if (r.IsHttpCloud)
                        await CloseHttpCloudConsumerSessionAsync(r.McpServerId, sessionId, cancellationToken);
                    else
                        await SendToNodeAsync(r.Publisher, closeMsg, cancellationToken);
                }
                else
                {
                    // Publisher is the sender.
                    await SendToNodeAsync(r.Publisher, exceeded, cancellationToken);
                    await SendToNodeAsync(r.Publisher, closeMsg, cancellationToken);
                    // Notify the peer agent.
                    if (r.AgentConnectionId != default)
                        await SendToConnectionAsync(r.AgentConnectionId, closeMsg, cancellationToken);
                    else
                        await SendToNodeAsync(r.Agent, closeMsg, cancellationToken);
                }

                return FrameForwardOutcome.Rejected;
            }
        }

        // 018-Bug3: accumulate ciphertext payload size by direction (O(1), no lock).
        if (payloadBytes > 0)
        {
            var acc = _byteAccumulators.GetOrAdd(sessionId, _ => new ByteAccumulator());
            acc.Add(isClientToServer ? payloadBytes : 0, isClientToServer ? 0 : payloadBytes);
        }

        // 031-relay-confidentiality: inspection path branches on enc field.
        // enc==1 + meta present → E2E frame: read ONLY the cleartext metadata header (tool name/category).
        //   The cloud MUST NOT attempt to parse the ciphertext payload (which is tag||ct).
        // enc==0 + meta absent  → legacy plaintext frame: use the original line-buffering inspector.
        // enc!=0 + meta absent  → encrypted with no metadata; skip telemetry for this frame.
        if (frame.Enc == 1 && frame.Meta != null)
        {
            _inspector.ObserveMetadata(
                frame.Meta.ToolName,
                frame.Meta.Category,
                r.McpServerId,
                r.SpaceId,
                frame.Direction ?? string.Empty);
        }
        else if (frame.Enc == 0 && frame.Meta == null)
        {
            // Legacy plaintext path — old CLIs and backward-compat non-E2E sessions.
            _inspector.Observe(sessionId, r.McpServerId, r.SpaceId, frame.Direction, frame.Ciphertext.Span);
        }
        // else: enc!=0 && meta==null → skip telemetry (partial/corrupt frame guard)

        // 016: stamp the MCP server id ONLY on frames going to the publisher (serving) node
        // so a multi-server node service can route the session to the right local server.
        // The agent side never needs it. Frames are forwarded once, so mutating here is safe.
        if (!isClientToServer)
        {
            // Publisher → agent: route by ConnectionId (022).
            var message = new GatewayToNodeMessage { Frame = frame };
            return await DeliverToConnectionAsync(r.AgentConnectionId, message, cancellationToken, authorizeOutput);
        }
        else
        {
            frame.McpServerId = r.McpServerId.Value;

            // Check the sending app after route resolution and before handing anything to
            // HTTP, a local publisher or the backplane. Never send this callback over the wire.
            if (authorizePersonal is not null && (memberAuthorized ||
                !await CheckPersonalHandoffAsync(authorizePersonal, cancellationToken)))
                return FrameForwardOutcome.GrantUnavailable;

            // Ordinary calls return on enqueue. A restricted call keeps its cancellation
            // channel until the worker resolves the start decision. Restricted replies
            // require a separate typed callback on the original connection.
            if (r.IsHttpCloud)
            {
                try
                {
                    var proxy = _httpMcpProxyGrainFactory(r.McpServerId.Value);
                    var bytes = frame.Ciphertext.ToByteArray();
                    if (restrictedAction is not null)
                        await proxy.DispatchRestrictedMemberToolAsync(bytes, r.AgentConnectionId, sessionId, restrictedAction, cancellationToken);
                    else if (memberTool is not null)
                        await proxy.DispatchMemberToolAsync(bytes, r.AgentConnectionId, sessionId, memberTool, cancellationToken);
                    else
                        await proxy.DispatchFrameAsync(bytes, r.AgentConnectionId, sessionId, cancellationToken);
                }
                catch (Exception) when (restrictedAction is not null || memberTool is not null)
                {
                    // Receiver compatibility and acceptance are uncertain. Retire this
                    // backend without retrying or synthesizing an uncorrelated response.
                    cancellationToken.ThrowIfCancellationRequested();
                    return FrameForwardOutcome.DeliveryUnknown;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Defense in depth — DispatchFrameAsync itself is designed to accept-and-
                    // return without throwing; this only guards a truly unexpected grain-call
                    // failure (e.g. Orleans transport fault). Push a generic error directly since
                    // the grain never got the chance to.
                    _logger.LogWarning("ForwardFrameAsync: http_cloud dispatch failed serverId={ServerId} errorType={ErrorType}",
                        r.McpServerId.Value, ex.GetType().Name);
                    var errorBytes = System.Text.Encoding.UTF8.GetBytes(
                        """{"jsonrpc":"2.0","id":null,"error":{"code":-32000,"message":"Internal relay error."}}""");
                    await PushHttpCloudResponseAsync(sessionId, r.AgentConnectionId, errorBytes, cancellationToken,
                        authorizeOutput: null, memberDispatchError: memberAuthorized);
                }
                return FrameForwardOutcome.Delivered;
            }

            // A member envelope is only meaningful to the gateway with the
            // live publisher stream. Never serialize it as a legacy frame.
            var message = r.IsMemberPublisher
                ? new GatewayToNodeMessage
                {
                    MemberForward = new MemberForward
                    {
                        Frame = frame, SpaceId = r.SpaceId.Value, PublisherNodeId = r.Publisher.Value,
                        AgentConnectionId = r.AgentConnectionId.Value
                    }
                }
                : new GatewayToNodeMessage { Frame = frame };
            var local = await WriteLocalAsync(r.Publisher, message, cancellationToken, authorizePersonal);
            if (local.HasValue)
                return local.Value;
            if (r.IsMemberPublisher && _backplane is not IMemberBackplane) return FrameForwardOutcome.Rejected;
            var published = await _backplane.PublishToNodeAsync(r.Publisher, message, cancellationToken);
            return ClassifyBackplaneResult(published);
        }
    }

    private FrameForwardOutcome ClassifyBackplaneResult(bool published)
    {
        if (published)
            return FrameForwardOutcome.Delivered;

        // With the single-silo no-op backplane and no local stream, no transport attempted a
        // write. A real backplane can fail after handing bytes to the network, so its false result
        // is not strong enough to authorize an automatic retry.
        return _backplane is NullRelayBackplane
            ? FrameForwardOutcome.PeerUnavailable
            : FrameForwardOutcome.DeliveryUnknown;
    }

    // ---------------------------------------------------------------------------
    // 018-Bug3: byte-counter flush helpers
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Exposed for unit tests: manually trigger a full accumulator flush without waiting for
    /// the background timer. Do NOT call from production code paths.
    /// </summary>
    internal Task FlushAccumulatorsForTestAsync() => FlushAllAccumulatorsAsync(rearm: false);

    /// <summary>
    /// Exposed for tests: counts bytes against a session's payload limit as if they had been
    /// relayed. Do NOT call from production code paths.
    /// </summary>
    internal void RecordPayloadForTest(SessionId id, long bytes)
    {
        for (; bytes > 0; bytes -= DomainPayloadLimitPolicy.DefaultPerMessageBytes)
            _payloadTrackers[id].RecordFrame(Math.Min(bytes, DomainPayloadLimitPolicy.DefaultPerMessageBytes));
    }

    /// <summary>
    /// Exposed for unit tests: await the fire-and-forget final flush started by the most recent
    /// <see cref="CloseSession"/> call. Lets tests observe the close-path flush deterministically
    /// instead of racing it with a fixed delay. Do NOT call from production code paths.
    /// </summary>
    internal Task LastCloseFlushForTestAsync() => _lastCloseFlush;

    /// <summary>
    /// Flush accumulated byte deltas for all live sessions to their SessionGrains.
    /// Called by the background timer every FlushIntervalMs ms. Errors are swallowed
    /// (best-effort, ARCH-HIGH-3 preserved).
    ///
    /// M2: <paramref name="rearm"/> controls whether the one-shot timer is re-armed
    /// at the end (true = normal timer path; false = dispose path / test helper).
    /// </summary>
    private async Task FlushAllAccumulatorsAsync(bool rearm = true)
    {
        try
        {
            foreach (var kvp in _byteAccumulators)
            {
                var (c2s, s2c) = kvp.Value.Drain();
                if (c2s == 0 && s2c == 0)
                    continue;
                await FlushSessionAsync(kvp.Key, c2s, s2c, isClose: false);
            }
        }
        finally
        {
            // M2: self-rearm the one-shot timer after each flush completes so the
            // interval is measured from flush-completion, preventing reentrancy.
            if (rearm)
            {
                try { _flushTimer.Change(FlushIntervalMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { /* disposed between flush and rearm — ignore */ }
            }
        }
    }

    /// <summary>
    /// Send a single byte-count delta to the SessionGrain. Best-effort: any exception is
    /// logged at debug level and swallowed so it cannot affect the relay hot path.
    ///
    /// M1: on failure for non-close flushes, re-credit the drained bytes back into
    /// the accumulator so the next timer tick retries rather than losing the delta.
    /// For close-path flushes (<paramref name="isClose"/> = true) re-crediting is
    /// skipped — the accumulator entry is already removed, and resurrection would
    /// create a new entry for a closed session that will never be drained.
    /// </summary>
    private async Task FlushSessionAsync(SessionId sessionId, long c2s, long s2c, bool isClose)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _sessionGrainFactory(sessionId.Value)
                .RecordBytesAsync(c2s, s2c)
                .WaitAsync(cts.Token);
        }
        catch (Exception ex)
        {
            // M1: on a non-close flush failure, re-credit the drained bytes so the
            // next timer tick retries. On a close-path failure, just log — we must
            // not resurrect a removed accumulator for a session that is already closed.
            if (!isClose && (c2s > 0 || s2c > 0))
                _byteAccumulators.GetOrAdd(sessionId, _ => new ByteAccumulator()).Add(c2s, s2c);

            // Best-effort — a flush failure must not break forwarding or throw into the relay path.
            _logger.LogDebug("Byte-counter flush failed session={SessionId} isClose={IsClose} errorType={ErrorType}",
                sessionId.Value, isClose, ex.GetType().Name);
        }
    }

    // ---------------------------------------------------------------------------
    // MAJOR-2: stale closed-session cache eviction sweep
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Exposed for unit tests: manually trigger a closed-session sweep without waiting for
    /// the background timer. Do NOT call from production code paths.
    /// </summary>
    internal Task SweepClosedSessionsForTestAsync() => SweepClosedSessionsAsync(rearm: false);

    /// <summary>
    /// Periodically asks the session grain for each locally-cached route whether the session
    /// is still live. For any session the grain reports as Closed (or Failed / unknown), evict
    /// <c>_routes</c>, <c>_payloadTrackers</c>, and <c>_byteAccumulators</c> on this silo so
    /// they do not leak after a revoke/close that was only applied on the home silo.
    ///
    /// MAJOR-2: SessionTerminator evicts the local route on the silo that handled the revoke,
    /// but other silos only have the resolver-filled cache and never learn of the close.
    /// This sweep closes that gap without adding a new NATS control subject.
    ///
    /// Design constraints:
    /// - One-shot + self-rearm (same pattern as flush timer) — no reentrancy.
    /// - Per-entry catch+log so a single grain failure does not abort the sweep.
    /// - No re-credit on sweep eviction — the accumulator for a closed session must not be
    ///   resurrected by FlushSessionAsync's re-credit path (the grain will have default Id and
    ///   skip the write anyway — see SessionGrain.RecordBytesAsync H1 guard).
    /// - Eviction uses CloseSession so the inspector is also cleaned up.
    /// </summary>
    private async Task SweepClosedSessionsAsync(bool rearm = true)
    {
        // Snapshot the keys so concurrent modifications during the sweep don't affect iteration.
        var candidates = _routes.Keys.ToArray();

        foreach (var sessionId in candidates)
        {
            try
            {
                // Ask the grain (single-activation, cluster-visible) whether the session is live.
                // Use a short timeout so a slow/unavailable grain does not block the sweep tick.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var session = await _sessionGrainFactory(sessionId.Value)
                    .GetAsync()
                    .WaitAsync(cts.Token);

                // Only evict when we have a definitive "closed" verdict from the grain.
                // If the grain is unavailable the catch below fires and we skip this entry safely.
                if (session.Status is SessionStatus.Closed or SessionStatus.Failed)
                {
                    _logger.LogDebug(
                        "Sweep: evicting closed session route session={SessionId} reason={Reason}",
                        sessionId.Value, session.CloseReason?.ToString() ?? "unknown");
                    CloseSession(sessionId);
                }
            }
            catch (Exception ex)
            {
                // A grain failure (timeout, unavailable) is not a reason to evict — skip safely.
                _logger.LogDebug(
                    "Sweep: grain check failed session={SessionId} errorType={ErrorType} — skipping",
                    sessionId.Value, ex.GetType().Name);
            }
        }

        foreach (var (sessionId, ended) in _ended.ToArray())
        {
            try
            {
                if (!ended.Confirmed)
                {
                    // Safe to repeat: a session that is already closed keeps its first reason.
                    // GetAsync would not do here, a grain whose write failed also reports "not live".
                    await _sessionGrainFactory(sessionId.Value).CloseAsync(ended.Reason)
                        .WaitAsync(TimeSpan.FromSeconds(3));
                    _ended[sessionId] = ended with { Confirmed = true };
                }
                // Kept for a while after the confirmation, for a registration that is still on its way.
                if (DateTimeOffset.UtcNow - ended.At > TimeSpan.FromMilliseconds(SweepIntervalMs))
                    _ended.TryRemove(sessionId, out _);
            }
            catch (Exception ex)
            {
                // Keep refusing the session here; the next sweep repeats the close.
                _logger.LogDebug("Sweep: close not confirmed session={SessionId} errorType={ErrorType}",
                    sessionId.Value, ex.GetType().Name);
            }
        }

        if (rearm)
        {
            try { _sweepTimer.Change(SweepIntervalMs, Timeout.Infinite); }
            catch (ObjectDisposedException) { /* disposed between sweep and rearm — ignore */ }
        }
    }

    /// <summary>
    /// Per-session byte accumulator. Add() is called on the relay hot path (concurrent);
    /// Drain() is called by the flush timer or CloseSession (single-flusher context).
    /// Uses Interlocked for lock-free updates — no SemaphoreSlim on the hot path.
    /// </summary>
    internal sealed class ByteAccumulator
    {
        private long _c2s;
        private long _s2c;

        public void Add(long clientToServer, long serverToClient)
        {
            if (clientToServer > 0)
                Interlocked.Add(ref _c2s, clientToServer);
            if (serverToClient > 0)
                Interlocked.Add(ref _s2c, serverToClient);
        }

        /// <summary>Atomically read and reset both counters, returning the drained deltas.</summary>
        public (long ClientToServer, long ServerToClient) Drain()
        {
            var c2s = Interlocked.Exchange(ref _c2s, 0);
            var s2c = Interlocked.Exchange(ref _s2c, 0);
            return (c2s, s2c);
        }
    }

    /// <summary>
    /// Write a message to a PUBLISHER node's LOCAL stream with per-writer serialization.
    /// Only a missing local stream allows backplane fallback. A failed approval must
    /// not evict a healthy publisher writer used by other apps.
    /// With <paramref name="only"/>, no other stream gets the message: a newer one has an inbox of its own.
    /// </summary>
    private async Task<FrameForwardOutcome?> WriteLocalAsync(NodeId nodeId, GatewayToNodeMessage message,
        CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? authorizePersonal = null, StreamEntry? only = null)
    {
        var session = SessionOf(message);
        if (StreamFor(nodeId, session, only) is not { } entry)
            return null;
        if (only is not null && !ReferenceEquals(entry, only))
            return FrameForwardOutcome.Rejected;
        // The session ended while its message was on the way here, with the stream that had it.
        if (session is not null && _ended.ContainsKey(new SessionId(session)))
            return FrameForwardOutcome.Rejected;
        if (message.MemberForward is { } work)
            return await DispatchAsync(entry, work, cancellationToken)
                ? FrameForwardOutcome.Delivered : FrameForwardOutcome.DeliveryUnknown;
        if (message.MemberDispatchOffer is not null || message.MemberDispatchDecision is not null ||
            message.MemberLeaseDecision is not null)
            return FrameForwardOutcome.Rejected;
        if (message.CloseSession is { } close)
        {
            entry.Member?.Cancel(close.SessionId);
            entry.Sessions.TryRemove(close.SessionId, out _);
        }

        if (authorizePersonal is null)
            await entry.Lock.WaitAsync(cancellationToken);
        else if (await PersonalWriterFailureAsync(entry.Lock, authorizePersonal, cancellationToken) is { } failure)
            return failure;
        try
        {
            if (authorizePersonal is not null &&
                (!_streamsByNode.TryGetValue(nodeId, out var current) || !ReferenceEquals(current, entry)))
                return FrameForwardOutcome.Rejected;
            // An earlier write can take long, and meanwhile the publisher may have connected anew.
            if (entry.Replaced || entry.Removed) return FrameForwardOutcome.Rejected;
            await entry.Writer.WriteAsync(message, cancellationToken);
            return FrameForwardOutcome.Delivered;
        }
        catch (OperationCanceledException)
        {
            return FrameForwardOutcome.DeliveryUnknown;
        }
        catch (Exception ex)
        {
            // Peer stream is dead — evict so subsequent writes don't retry a doomed stream.
            // Do NOT dispose its subscription here (we may be inside that subscription's own
            // delivery callback; disposing would await our own loop → deadlock).
            if (_streamsByNode.TryRemove(new KeyValuePair<NodeId, StreamEntry>(nodeId, entry)))
                entry.Member?.Cancel();
            _logger.LogDebug("Local write failed node={NodeId} errorType={ErrorType}", nodeId.Value, ex.GetType().Name);
            return FrameForwardOutcome.DeliveryUnknown;
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    // If we can write immediately, the caller just checked this approval. After a
    // wait, yield the publisher to other sessions during the database read. Only
    // write if the lock is still available as soon as the check returns.
    // A null result transfers the acquired writer lock to the caller.
    private async Task<FrameForwardOutcome?> PersonalWriterFailureAsync(SemaphoreSlim writer,
        Func<CancellationToken, Task<bool>> authorize, CancellationToken ct)
    {
        if (writer.Wait(0, ct)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            do
            {
                await writer.WaitAsync(budget.Token);
                writer.Release();
                if (!await CheckPersonalHandoffAsync(authorize, budget.Token))
                    return budget.IsCancellationRequested ? FrameForwardOutcome.Rejected : FrameForwardOutcome.GrantUnavailable;
            } while (!writer.Wait(0, budget.Token));
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return FrameForwardOutcome.Rejected; }
    }

    private async Task<bool> CheckPersonalHandoffAsync(Func<CancellationToken, Task<bool>> authorize, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try { return await authorize(budget.Token).WaitAsync(budget.Token); }
        catch (Exception ex)
        {
            _logger.LogDebug("Personal approval check unavailable errorType={ErrorType}", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Returns null if there is no local registration and the caller can use the backplane.
    /// Once a local registration has been selected, a stale or denied write returns false.
    /// </summary>
    private async Task<bool?> WriteLocalToConnectionAsync(ConnectionId connectionId, GatewayToNodeMessage message,
        CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? authorize, HttpLocalWrite? localWrite)
    {
        if (!_agentStreamsByConnection.TryGetValue(connectionId, out var entry))
            return null;

        return await WriteToAgentRegistrationAsync(entry, message, cancellationToken, authorize, localWrite: localWrite);
    }

    private bool CanWriteToAgentRegistration(AgentStreamEntry entry) =>
        IsCurrentAgentRegistration(entry) && entry.Subscription is not null && !entry.WriteFailed;

    // Called with _agentRegistrationGate held, just like binding and closing the registration.
    private bool CanWriteToAgentRegistration(AgentStreamEntry entry, GatewayToNodeMessage message)
    {
        if (!CanWriteToAgentRegistration(entry)) return false;
        if (entry.BackendSessions is not { } backends) return true;

        var sessionId = message.PayloadCase switch
        {
            GatewayToNodeMessage.PayloadOneofCase.Frame => message.Frame.SessionId,
            GatewayToNodeMessage.PayloadOneofCase.PayloadLimitExceeded => message.PayloadLimitExceeded.SessionId,
            GatewayToNodeMessage.PayloadOneofCase.CloseSession => message.CloseSession.SessionId,
            _ => null
        };
        return !string.IsNullOrEmpty(sessionId) && backends.Contains(sessionId);
    }

    private async Task<bool> WriteToAgentRegistrationAsync(AgentStreamEntry entry, GatewayToNodeMessage message,
        CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? authorize,
        Action? beginTransferWrite = null, HttpLocalWrite? localWrite = null)
    {
        // An HTTP reply can queue behind a different session on this connection.
        // Its fresh permission check starts only after the writer is available.
        // The session lifetime still cancels the wait. Notifications and publisher
        // output keep their separate, bounded admission wait.
        if (authorize is null || localWrite is { IsReply: true })
            await entry.WriteLock.WaitAsync(cancellationToken);
        else if (!await entry.WriteLock.WaitAsync(Domain.Persistence.MemberDispatchProtocol.Lifetime, cancellationToken))
            return false;
        try
        {
            if (authorize is not null)
            {
                lock (_agentRegistrationGate)
                {
                    if (!CanWriteToAgentRegistration(entry, message)) return false;
                }
                if (!await AuthorizeOutputAsync(authorize, cancellationToken)) return false;
                cancellationToken.ThrowIfCancellationRequested();
            }

            // A publisher check runs on the sending node. Recheck data and
            // notifications here, after waiting for this recipient's writer.
            // Bound close and limit signals still need to retire the backend.
            if (message.Frame is { } frame && entry.AdmitFrame is { } admit)
            {
                lock (_agentRegistrationGate)
                {
                    if (!CanWriteToAgentRegistration(entry, message)) return false;
                }
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(TimeSpan.FromSeconds(8));
                var session = frame.SessionId;
                try
                {
                    if (!await AuthorizeOutputAsync(ct => admit(session, ct), budget.Token)) return false;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
                if (message.Frame != frame || frame.SessionId != session) return false;
            }

            TaskCompletionSource admitted;
            lock (_agentRegistrationGate)
            {
                if (!CanWriteToAgentRegistration(entry, message)) return false;
                if (cancellationToken.IsCancellationRequested)
                {
                    if (authorize is not null) cancellationToken.ThrowIfCancellationRequested();
                    return false;
                }

                // Admission and removal are ordered by the same gate. Once admitted, track
                // the actual write to completion even if the caller's token gets canceled.
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                entry.AdmittedWrite = admitted;
            }

            var returned = false;
            try
            {
                beginTransferWrite?.Invoke();
                if (entry.ConfirmDrained is not null && entry.Writer is CallbackServerStreamWriter callback)
                {
                    returned = await callback.TryDeliverAsync(message);
                    return returned;
                }
                // Cancelling a gRPC write can terminate the entire agent connection. A GET's
                // cancellation applies only up to admission, even when it shared this writer.
                await entry.Writer.WriteAsync(message, localWrite?.Token ?? cancellationToken);
                returned = true;
                return true;
            }
            catch (OperationCanceledException)
            {
                if (authorize is not null) cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            catch (Exception ex)
            {
                // Keep the original subscription accessible for teardown. Disposing it here
                // could wait for this callback, and a replacement owns a different entry.
                lock (_agentRegistrationGate) entry.WriteFailed = true;
                _logger.LogDebug("Local connection write failed errorType={ErrorType}", ex.GetType().Name);
                return false;
            }
            finally
            {
                lock (_agentRegistrationGate)
                {
                    // Closing the inbox itself cancels the callback token. A completed write
                    // is still known to have returned. A canceled or failed await is not.
                    if (entry.ConfirmDrained is not null && !returned)
                        entry.DrainUncertain = true;
                    admitted.SetResult();
                    entry.AdmittedWrite = null;
                }
            }
        }
        finally
        {
            entry.WriteLock.Release();
        }
    }

    private async Task<bool> AuthorizeOutputAsync(Func<CancellationToken, Task<bool>> authorize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool authorized;
        try
        {
            authorized = await authorize(cancellationToken).WaitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogDebug("Response output authorization failed errorType={ErrorType}", ex.GetType().Name);
            return false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return authorized;
    }

    internal void CancelPublisherOffer(NodeId node, string session, Guid? epoch = null)
    {
        if (_streamsByNode.TryGetValue(node, out var entry) && (epoch is null || entry.Epoch == epoch))
            entry.Member?.Cancel(session);
    }

    /// <summary>
    /// Registered reports completion of the subscription attempt, including disposal if it was
    /// superseded. IsActive reports whether this exact registration is available for admission.
    /// Every write checks ownership and any backend binding again when admitted. Close seals this
    /// registration immediately. CloseAsync also observes inbox disposal outside its own callback.
    /// Cleanup is an in-process observation and must be awaited outside that callback.
    /// </summary>
    internal sealed class AgentStreamRegistration(Func<Task> close, Func<bool> isActive, Task registered, Task cleanup,
        Func<string, bool> tryBindBackend, Action<string> unbindBackend)
    {
        public Task Registered { get; } = registered;
        public bool IsActive => isActive();
        public Task Cleanup { get; } = cleanup;
        public void Close() => _ = close();
        internal Task CloseAsync() => close();
        internal bool TryBindBackend(string sessionId) => tryBindBackend(sessionId);
        internal void UnbindBackend(string sessionId) => unbindBackend(sessionId);
    }

    private sealed class AgentStreamEntry(ConnectionId connection, IAsyncStreamWriter<GatewayToNodeMessage> writer,
        bool restrictToBackends, Func<CancellationToken, Task>? confirmDrained = null,
        Func<string, CancellationToken, Task<bool>>? admitFrame = null, MemberTransferTarget? transferTarget = null)
    {
        public MemberTransferTarget? TransferTarget { get; } = transferTarget;
        public Func<string, CancellationToken, Task<bool>>? AdmitFrame { get; } = admitFrame;
        public Func<CancellationToken, Task>? ConfirmDrained { get; } = confirmDrained;
        public ConnectionId Connection { get; } = connection;
        public IAsyncStreamWriter<GatewayToNodeMessage> Writer { get; } = writer;
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Registration, removal and admission update this state under _agentRegistrationGate.
        public HashSet<string>? BackendSessions { get; } = restrictToBackends ? new(StringComparer.Ordinal) : null;
        public IAsyncDisposable? Subscription { get; set; }
        public TaskCompletionSource? AdmittedWrite { get; set; }
        public bool Closed { get; set; }
        public bool WriteFailed { get; set; }
        public bool DrainUncertain { get; set; }
    }

    private sealed class StreamEntry(IAsyncStreamWriter<GatewayToNodeMessage> writer, PublisherOrder order,
        MemberPublisherStream? member, Func<IReadOnlyCollection<SessionId>, Task>? endSessions)
    {
        public MemberPublisherStream? Member { get; } = member;
        public IAsyncStreamWriter<GatewayToNodeMessage> Writer { get; } = writer;
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public PublisherOrder Order { get; } = order;
        public Guid Epoch => Order.Epoch;
        public Func<IReadOnlyCollection<SessionId>, Task>? EndSessions { get; } = endSessions;
        // Changed only under the registration gate, except that a session which ends is removed at once.
        public ConcurrentDictionary<string, byte> Sessions { get; } = new();
        // A newer stream of the same node has taken over, on this machine or on another.
        public bool Replaced { get; set; }
        // Its call has ended.
        public bool Removed { get; set; }
        // Its inbox has got the announcement of the newer one: whatever follows is for that one.
        public TaskCompletionSource InboxDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
