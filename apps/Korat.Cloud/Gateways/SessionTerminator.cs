using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Domain.Persistence;
using Korat.Relay.V1;
using Orleans;

namespace Korat.Cloud.Gateways;

/// <summary>
/// Step-A security: tears down an in-flight relay session in response to a lifecycle event
/// (grant revoke / server delete). Evicts the local route cache, persists Closed on the
/// SessionGrain, then pushes a CloseSession control message to BOTH ends — the publisher (by
/// NodeId) and the agent bridge (by ConnectionId) — each over the local fast path or the
/// backplane, so the close reaches the owning silo in a multi-silo cluster.
///
/// Idempotent / best-effort: an already-closed or unknown session is a no-op. Sends are
/// best-effort (a dead peer stream must not throw into the caller).
///
/// OnActivateAsync force-close hazard: we deliberately call ONLY CloseAsync on the SessionGrain
/// (single-activation cluster-wide). We do NOT enumerate/activate other grains speculatively,
/// so the activation-time force-close in SessionGrain.OnActivateAsync is not tripped by teardown.
/// </summary>
public sealed class SessionTerminator
{
    private readonly SessionRoutingTable _routingTable;
    private readonly IMetadataRepository _repository;
    private readonly Func<string, ISessionGrain> _sessionGrainFactory;
    private readonly ILogger<SessionTerminator> _logger;

    /// <summary>
    /// Test constructor: inject a grain factory delegate to avoid needing a real IClusterClient.
    /// </summary>
    internal SessionTerminator(
        SessionRoutingTable routingTable,
        IMetadataRepository repository,
        Func<string, ISessionGrain> sessionGrainFactory,
        ILogger<SessionTerminator> logger)
    {
        _routingTable = routingTable;
        _repository = repository;
        _sessionGrainFactory = sessionGrainFactory;
        _logger = logger;
    }

    /// <summary>
    /// Production DI constructor: resolves the session grain factory off IClusterClient.
    /// Registered as Singleton so it is shared between the gRPC gateway and minimal-API endpoints
    /// over the same routing state.
    /// </summary>
    public SessionTerminator(
        SessionRoutingTable routingTable,
        IMetadataRepository repository,
        IClusterClient clusterClient,
        ILogger<SessionTerminator> logger)
        : this(routingTable, repository,
               key => clusterClient.GetGrain<ISessionGrain>(key),
               logger)
    {
    }

    /// <summary>
    /// Tear down a relay session: end it on this instance, persist the terminal state on the
    /// SessionGrain, then push CloseSession to both ends. Safe to call multiple times (idempotent).
    ///
    /// The grain is closed BEFORE the ends are told: every other instance resolves routes through
    /// it, so from that moment none of them can revive the session. A peer that hears the close
    /// first could otherwise send one more frame into a session that still resolves.
    /// </summary>
    /// <returns>False when the terminal state was not confirmed. The session is refused on this
    /// instance all the same, and the routing table's sweep repeats the close.</returns>
    public async Task<bool> TerminateSessionAsync(SessionId sessionId, SessionCloseReason reason, CancellationToken cancellationToken)
    {
        var session = await _repository.GetSessionAsync(sessionId, cancellationToken);
        if (session is null)
            return true; // unknown — nothing to tear down

        // Already terminal — only ensure the local route is gone (idempotent, no-op otherwise).
        // But a restarted session grain and the reaper of abandoned sessions close them and tell nobody.
        if (session.Status is SessionStatus.Closed or SessionStatus.Failed &&
            session.CloseReason is not (SessionCloseReason.ServiceRestart or SessionCloseReason.Abandoned))
        {
            _routingTable.CloseSession(sessionId);
            return true;
        }

        var reasonText = reason.ToString();

        // Increment 1 (Crux Finding 5): resolve IsHttpCloud via the routing table (cache-first,
        // falls back to the Orleans resolver — the same GetRouteAsync Task 5 already grounds
        // IsHttpCloud resolution in) so this authoritative close path releases the consumer's
        // upstream MCP session inside HttpMcpProxyGrain instead of notifying a publisher node
        // that, for an http_cloud session, was never there to begin with.
        // Resolved first: once the session has ended there is no route to resolve.
        var route = await _routingTable.GetRouteAsync(sessionId, cancellationToken);

        // 1. Evict the local route so any in-flight ForwardFrameAsync returns false here, and
        //    persist the terminal state on the grain (single cluster-wide activation).
        var confirmed = await _routingTable.EndSessionAsync(
            sessionId, reason, () => _sessionGrainFactory(sessionId.Value));

        if (route is { IsHttpCloud: true } r)
        {
            await _routingTable.CloseHttpCloudConsumerSessionAsync(r.McpServerId, sessionId, cancellationToken);
        }
        else if (!string.IsNullOrEmpty(session.PublisherNodeId.Value))
        {
            // 2. Publisher end (by NodeId). Best-effort.
            await SendBestEffortAsync(
                () => _routingTable.SendToNodeAsync(session.PublisherNodeId,
                    BuildClose(sessionId, reasonText), cancellationToken),
                $"publisher node={session.PublisherNodeId.Value}");
        }

        // 3. Agent end (by ConnectionId). Best-effort; may be "" for pre-migration rows.
        if (!string.IsNullOrEmpty(session.AgentConnectionId.Value))
            await SendBestEffortAsync(
                () => _routingTable.SendToConnectionAsync(session.AgentConnectionId,
                    BuildClose(sessionId, reasonText), cancellationToken),
                $"agent conn={session.AgentConnectionId.Value}");

        return confirmed;
    }

    /// <summary>
    /// Tears down every session a revoke, delete or redefinition affected. Deliberately takes no
    /// cancellation token: the permission is already gone, so a closed browser tab must not leave
    /// the rest of the sessions open. One failure does not stop the others.
    /// </summary>
    /// <returns>How many sessions could not be confirmed as closed.</returns>
    public async Task<int> TerminateSessionsAsync(IReadOnlyCollection<SessionId> sessionIds, SessionCloseReason reason)
    {
        var failed = 0;
        await Parallel.ForEachAsync(sessionIds, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (sessionId, _) =>
        {
            try
            {
                // Bounds a dead peer stream or a slow store, not the caller's request.
                using var timeout = new CancellationTokenSource(TeardownTimeout);
                if (await TerminateSessionAsync(sessionId, reason, timeout.Token))
                    return;
            }
            catch (Exception ex)
            {
                _routingTable.EndSession(sessionId, reason);
                _logger.LogError("Terminate failed session={SessionId} errorType={ErrorType}",
                    sessionId.Value, ex.GetType().Name);
            }
            Interlocked.Increment(ref failed);
        });
        return failed;
    }

    private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(15);

    private static GatewayToNodeMessage BuildClose(SessionId id, string reason) => new()
    {
        CloseSession = new CloseSession { SessionId = id.Value, Reason = reason }
    };

    private async Task SendBestEffortAsync(Func<Task<bool>> send, string target)
    {
        try
        {
            await send();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Terminate: CloseSession send failed target={Target} errorType={ErrorType}",
                target, ex.GetType().Name);
        }
    }
}
