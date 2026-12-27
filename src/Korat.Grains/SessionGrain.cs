using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Domain.Persistence;
using Microsoft.Extensions.Logging;

namespace Korat.Grains;

/// <summary>
/// Grain сессии: метаданные relay (статус, байты, причина закрытия).
/// MCP-payload в БД не попадает.
/// </summary>
public sealed class SessionGrain(IMetadataRepository repository, ILogger<SessionGrain> logger)
    : Grain, ISessionGrain, IPublisherSessionGrain
{
    private ISessionStateStore Store => repository as ISessionStateStore
        ?? throw new InvalidOperationException("Session persistence is unavailable.");
    private bool _member;
    private Guid _publisherEpoch;
    private ulong _publisherSequence;
    private RelaySession? _closing;
    private RelaySession _state = Empty();

    private static RelaySession Empty() => new()
    {
        Id = default,
        // SweepClosedSessionsAsync also needs a definitive non-routable result.
        Status = SessionStatus.Failed,
        SpaceId = default,
        GrantId = default,
        ConsumerId = default,
        McpServerId = default,
        ClientNodeId = default,
        PublisherNodeId = default,
        HomeGatewayId = default,
        StartedAt = DateTimeOffset.UtcNow
    };

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var sessionId = new SessionId(this.GetPrimaryKeyString());
        var persisted = await repository.GetSessionAsync(sessionId, cancellationToken);
        if (persisted is not null)
        {
            _state = persisted;

            // TODO(cloud-M4): A smarter liveness gate would query node presence/heartbeat
            // freshness and avoid closing sessions that are still live on another silo
            // (benign cross-silo reactivation). That gate requires stream-presence awareness
            // (e.g. HomeGatewayGrain.HasLiveRelayAsync) which is out of scope for the
            // current hardening pass. NodePresenceRules + IsSessionAbandonedAsync are kept
            // in place (NodePresenceTests, SessionReaperServiceTests) and can be wired in
            // here once stream-presence is surfaced through the grain interface.
            //
            // For now we revert to the known-good origin/dev behavior: force-close any
            // Active/Opening session on activation. The idle-reactivation UX bug this
            // reintroduces is pre-existing and accepted until the liveness gate lands.
            if (_state.Status is SessionStatus.Active or SessionStatus.Opening)
            {
                logger.LogInformation(
                    "SessionGrain.OnActivateAsync: force-closing session={SessionId} on activation (ServiceRestart)",
                    sessionId.Value);
                _state = Empty();
                _state = await Store.EndSessionAsync(sessionId, persisted, SessionCloseReason.ServiceRestart,
                    cancellationToken) ?? Empty();
            }
        }

        await base.OnActivateAsync(cancellationToken);
    }

    public async Task<RelaySession> OpenAsync(
        GrantId grantId,
        ConsumerId agentClientId,
        McpServerId mcpServerId,
        NodeId clientNodeId,
        NodeId publisherNodeId,
        GatewayId homeGatewayId,
        SpaceId spaceId,
        ConnectionId agentConnectionId = default)
    {
        var now = DateTimeOffset.UtcNow;
        var candidate = new RelaySession
        {
            Id = new SessionId(this.GetPrimaryKeyString()),
            SpaceId = spaceId,
            GrantId = grantId,
            ConsumerId = agentClientId,
            McpServerId = mcpServerId,
            ClientNodeId = clientNodeId,
            PublisherNodeId = publisherNodeId,
            HomeGatewayId = homeGatewayId,
            Status = SessionStatus.Active,
            StartedAt = now,
            // 022/Step-A: AgentConnectionId is now persisted via EntityMapping.ToRecord
            // (EF column on Sessions table) so any silo can address the agent stream for
            // cross-silo teardown.
            AgentConnectionId = agentConnectionId
        };

        // Keep the proposed route private until the receiver confirms persistence.
        // A lost acknowledgement leaves the original state intact.
        SessionAdmissionKind decision;
        try
        {
            decision = await Store.CreateSessionAsync(candidate);
        }
        catch (Exception ex)
        {
            // An owner open can also lose its commit reply. A reaper must be
            // able to close this exact row even if the route was never published.
            if (_state.Id == default) _closing ??= candidate;
            if (ex is IOException)
                throw new InvalidOperationException("Session creation could not be confirmed.");
            throw; // Preserve provider failures for DataExceptionTranslationFilter.
        }
        if (decision is not (SessionAdmissionKind.Legacy or SessionAdmissionKind.Member))
            throw new InvalidOperationException("Session admission was denied.");

        _closing = null;
        _member = decision == SessionAdmissionKind.Member;
        _state = candidate;
        return _state;
    }

    public async Task RecordBytesAsync(long clientToServer, long serverToClient)
    {
        // The final flush can arrive after close. Only its counters may change.
        if (_state.Id == default) return;
        if (!await Store.AddSessionBytesAsync(_state, clientToServer, serverToClient))
        {
            _state = Empty();
            return;
        }
        _state.BytesClientToServer += clientToServer;
        _state.BytesServerToClient += serverToClient;
    }

    public async Task MarkEncryptedAsync()
    {
        if (_state.Status != SessionStatus.Active || _state.Encrypted) return;
        if (await Store.MarkSessionEncryptedAsync(_state)) _state.Encrypted = true;
    }

    public async Task CloseAsync(SessionCloseReason reason)
    {
        var id = new SessionId(this.GetPrimaryKeyString());
        // Retain the expected identity across a failed write for a subsequent retry,
        // even for owner sessions that have no member reservation.
        if (_state.Id == id) _closing = _state;
        // Even an early close seals a reserved ID. Never expose a stale
        // route when persistence fails during teardown.
        _state = Empty();
        _state = await Store.EndSessionAsync(id, _closing, reason) ?? Empty();
        _closing = null;
    }

    public Task RevokeAsync() => CloseAsync(SessionCloseReason.Revoked);

    private bool ActivePublisher(ConnectionId connection, NodeId publisher) =>
        _state.Status == SessionStatus.Active && _closing is null &&
        _state.ClientNodeId.Value == WellKnownNodeIds.AggregatorSentinelNodeId &&
        !string.IsNullOrEmpty(connection.Value) && connection == _state.AgentConnectionId &&
        NodeId.IsWellFormed(publisher.Value) && publisher == _state.PublisherNodeId;

    public Task<bool?> IsMemberPublisherAsync(ConnectionId connection, NodeId publisher) =>
        Task.FromResult<bool?>(ActivePublisher(connection, publisher) ? _member : null);

    // A renewal or an output may only refer to an existing admission. It
    // cannot create a claim or consume a sequence on the input side.
    public Task<bool> HasPublisherClaimAsync(ConnectionId connection, NodeId publisher, Guid epoch) =>
        Task.FromResult(_member && ActivePublisher(connection, publisher) &&
            epoch != Guid.Empty && epoch == _publisherEpoch && _publisherSequence > 0);

    // Consume once, including when the reply is lost. A new activation
    // terminates the previous session in OnActivateAsync before serving it.
    // This orders deliveries but does not replace a fresh authority check.
    public Task<bool> ClaimPublisherFrameAsync(ConnectionId connection, NodeId publisher, Guid epoch, ulong sequence)
    {
        if (!_member || !ActivePublisher(connection, publisher) || epoch == Guid.Empty ||
            (_publisherEpoch != Guid.Empty && _publisherEpoch != epoch) ||
            sequence == 0 || sequence != _publisherSequence + 1) return Task.FromResult(false);
        _publisherEpoch = epoch;
        _publisherSequence = sequence;
        return Task.FromResult(true);
    }

    public async Task<RelaySession> GetAsync()
    {
        if (!_member || _state.Status != SessionStatus.Active) return _state;
        var current = await Store.ReadActiveMemberSessionAsync(_state);
        return current ?? Empty();
    }
}
