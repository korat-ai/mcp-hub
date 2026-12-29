using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Push;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways.Admission;

/// <summary>
/// Extraction of <see cref="NodeGatewayService.HandleRequestSessionAsync"/>'s body (Space-MCP
/// increment 1, Task 2, BLOCKER-3). Every check below is copied verbatim from that method with
/// only the mechanical <c>conn.X</c> → <c>principal.X</c> / <c>request.X</c> → parameter
/// substitutions the plan specifies — same order, same early-returns, same comments (updated to
/// reference the new parameter names where the prose talks about them).
///
/// The aggregator-specific TOFU and E2E checks are gated on <see cref="ConsumerPrincipal.BindPolicy"/>:
///   1. A <see cref="ConsumerBindPolicy.NodeTofu"/> caller may never present a <c>cagg_</c>-
///      prefixed ConsumerId (reserved for the aggregator) — rejected before any grain lookup.
///   2. A <see cref="ConsumerBindPolicy.ServerMinted"/> caller binds against
///      <see cref="AggregatorSentinelNodeId"/> instead of its own NodeId, never stamps the
///      hosted-agent attribution link, and never queries/trusts publisher E2E capability
///      (forced <c>PeerSupportsE2e=false</c> — SF-8, the cloud is always the plaintext terminus).
/// Employee and personal service admission require fresh decisions for their pinned approvals.
/// </summary>
public sealed class SessionAdmission(
    IClusterClient clusterClient,
    IMetadataRepository repository,
    SessionRoutingTable routingTable,
    NodeWakeCoordinator wakeCoordinator,
    AccessRequestNotifier notifier,
    IConfiguration configuration,
    ILogger<SessionAdmission> logger,
    IMemberServicePolicy? memberPolicy = null) : ISessionAdmission
{
    /// <summary>
    /// Space-MCP aggregator (increment 1): the sentinel NodeId every <see cref="ConsumerBindPolicy.ServerMinted"/>
    /// consumer identity is bound to instead of a real bridge NodeId. There is no gRPC stream
    /// behind an aggregator-opened backend session — only the in-process delivery leg (Task 3) —
    /// so a stable, reserved sentinel stands in for "the node this identity is bound to".
    ///
    /// MUST-FIX 2 (adversarial review): the literal value now lives in
    /// <see cref="Korat.Domain.WellKnownNodeIds.AggregatorSentinelNodeId"/> — the single source of
    /// truth <c>Korat.Persistence</c>'s <c>EfMetadataRepository.ListReapableSessionsAsync</c> also
    /// references (it cannot see this Korat.Cloud type). Kept as a <c>NodeId</c>-typed field here
    /// (unchanged name/type) so every existing caller in this assembly is unaffected.
    /// </summary>
    public static readonly NodeId AggregatorSentinelNodeId = new(Korat.Domain.WellKnownNodeIds.AggregatorSentinelNodeId);
    private static readonly TimeSpan ServerMintedWakeWait = TimeSpan.FromSeconds(30);
    private static readonly AdmissionResult.Denied AccessDenied = new(KoratError.Message(KoratErrorCode.AccessDenied));

    // G2: stable gateway id for this silo instance derived from configuration or machine name.
    // Mirrors NodeGatewayService.StableGatewayId exactly (same config key, same fallback) so
    // session-home assignment is byte-for-byte unaffected by the extraction.
    private GatewayId StableGatewayId =>
        new(configuration["Korat:Cloud:GatewayId"] ?? Environment.MachineName);

    public async Task<AdmissionResult> AdmitAsync(McpServerId serverId, ConsumerPrincipal principal, CancellationToken cancellationToken)
    {
        var member = principal.Member;
        var memberHandle = principal.MemberHandle;
        if (member is null ? memberHandle is not null
            : memberPolicy is null || string.IsNullOrWhiteSpace(memberHandle)
                || !MatchesMemberIdentity(member, memberHandle, principal, serverId))
            return AccessDenied;

        var server = await repository.GetMcpServerAsync(serverId, cancellationToken);
        if (server is null)
        {
            return member is null ? new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.NotFound)) : AccessDenied;
        }

        // F45: cross-space isolation. server is loaded by GUID only (no space scoping), so a
        // consumer whose own space (principal.ConsumerSpaceId, authoritatively resolved server-side)
        // differs from the server's space must NOT be able to open a session OR inject a pending
        // access-request into another tenant's approval queue (confused-deputy / spam). Reject as
        // NotFound — mirroring the cross-space-as-404 convention used by the REST endpoints and the
        // SpaceGrain cross-space guards — so the server GUID is not confirmed to an outsider. This
        // runs BEFORE the agent-client TOFU bind and the grant/access-request branch, so no state
        // is created in the foreign space. There is no legitimate cross-space session flow.
        if (principal.ConsumerSpaceId != server.SpaceId)
        {
            return member is null ? new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.NotFound)) : AccessDenied;
        }

        // Server state is checked only after the cross-space guard above. A caller from another
        // Space must receive the same NotFound response for active, disabled, and reauth-required
        // servers; otherwise the server id becomes a state-probing side channel.
        if (server.Status == McpServerStatus.Disabled)
        {
            return member is null ? new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.ServerDisabled)) : AccessDenied;
        }

        // Increment 2 (HTTP MCP OAuth): a server awaiting owner re-authorization must not open
        // new sessions. Denied at SESSION-OPEN ONLY, not at access-request time — a pending-
        // consent server may legitimately accumulate access requests while the owner finishes
        // consenting (mirrors the 021 availability philosophy: admission ≠ catalog visibility).
        if (server.Status == McpServerStatus.NeedsReauth)
        {
            return member is null ? new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.ServerNeedsReauth)) : AccessDenied;
        }

        // Such a session would end in the hub. The runtime refuses it anyway, but without a reason
        // that the client can show.
        if (server.EncryptedOnly && principal.BindPolicy == ConsumerBindPolicy.ServerMinted)
        {
            return member is null ? new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.EncryptionRequired)) : AccessDenied;
        }

        // G9: use the targeted repository query instead of listing all grants and scanning.
        // GetActiveGrantAsync is already on IMetadataRepository (see SpaceGrain usage).
        var agentClientId = principal.ConsumerId;

        // Space-MCP (increment 1, plan correction S6/Task 2): the cagg_ namespace is reserved for
        // ServerMinted (aggregator-minted) identities only. A NodeTofu (gRPC) caller presenting a
        // cagg_-prefixed ConsumerId is rejected outright, BEFORE any grain lookup — otherwise a
        // malicious node could present the aggregator's own reserved identity and either hijack its
        // AggregatorSentinelNodeId bind or read/consume grants that belong to the aggregator.
        if (principal.BindPolicy == ConsumerBindPolicy.NodeTofu
            && agentClientId.Value.StartsWith("cagg_", StringComparison.Ordinal))
        {
            return new AdmissionResult.Denied("reserved_agent_client_namespace");
        }

        // Space-MCP (Task 2, fable should-fix SF2): the MIRROR of the guard above — a
        // ServerMinted (aggregator-minted) caller presenting a NON-cagg_ ConsumerId is denied
        // here too, BEFORE any grain lookup/bind. Without this, a ServerMinted admission could bind
        // an arbitrary CLI-namespace identity to AggregatorSentinelNodeId, and because
        // ConsumerGrain.RegisterAsync overwrites the whole state unconditionally, a race with a
        // NodeTofu caller's first-use TOFU bind could hijack the real node's agent-client identity.
        // NodeTofu may never present cagg_; the others may never present anything BUT cagg_.
        if (principal.BindPolicy != ConsumerBindPolicy.NodeTofu
            && !agentClientId.Value.StartsWith("cagg_", StringComparison.Ordinal))
        {
            return new AdmissionResult.Denied("reserved_agent_client_namespace");
        }

        // Capture the execution identity before any waits. A new definition, publisher, or
        // transport cannot inherit the existing admission, even if the server ID stays the same.
        ServerExecution? memberExecution = null;
        Grant? memberGrant = null;
        if (member is not null)
        {
            if (server.Id != serverId || !server.IsAsserted || server.Status != McpServerStatus.Published)
                return AccessDenied;

            memberExecution = ServerExecution.From(server);
            memberGrant = await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken);
            if (memberGrant is null)
                return AccessDenied;
        }

        var isPersonal = member is null && principal.BindPolicy == ConsumerBindPolicy.ServerMinted;
        var personalExecution = isPersonal ? ServerExecution.From(server) : null;
        Grant? personalGrant = null;
        PersonalApproval? personalApproval = null;
        if (personalExecution is not null)
        {
            if (server.Id != serverId)
                return AccessDenied;

            personalGrant = await repository.GetActiveGrantAsync(server.SpaceId, agentClientId, serverId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            personalApproval = PersonalApproval.Resolve(server, principal.ConsumerSpaceId, agentClientId, serverId, personalGrant);
            if (principal.ExpectedGrantId is { } expected && personalApproval?.Id != expected)
                return AccessDenied;

            // A stale definition without a selected approval may still request access.
            // Refuse a current-definition record that fails the other approval checks.
            if (personalGrant is not null && personalApproval is null
                && string.Equals(personalGrant.ApprovedDefinitionDigest, personalExecution.DefinitionDigest, StringComparison.Ordinal))
                return AccessDenied;

            if (personalApproval is not null && ServerExecution.From(server) != personalExecution)
                return AccessDenied;
        }

        // 023 / ARCH-CRITICAL-2: the agent-client this request acts for must be bound to the node
        // that owns it, so a malicious node A cannot spoof an agent-client owned by node B.
        // ConsumerGrain is durable (rehydrates from Postgres on activate, persists on Register),
        // so a bound NodeId survives silo restart. The production connect path never pre-registers
        // the agent-client (the CLI generates ConsumerId locally and only sends it here), so we
        // bind it TRUST-ON-FIRST-USE: the ConsumerId is a 122-bit unguessable value, so the first
        // authenticated caller to present it is taken to be its legitimate owner.
        //
        // What TOFU here does and does not buy (docs/security/threat-model.md, "Not protected" §1):
        // it stops node A from naming a ConsumerId owned by node B — that is the ARCH-CRITICAL-2
        // guarantee above, and it holds. It does NOT make the ConsumerId a secret between agents
        // on one machine: the CLI persists it in ~/.korat/config.json with owner-only permissions,
        // so every process running as that OS user can read it and present it. "Unguessable" is
        // therefore the accurate word; "unshared" would not be — a previous revision of this
        // comment said unshared, and that claim is what the threat model now contradicts.
        //   - bound & matches the target node → proceed (happy path)
        //   - bound & different node           → AccessDenied (spoof/hijack blocked)
        //   - unbound (never seen)             → bind it to the target node now (durable), then proceed
        // NodeTofu binds BEFORE the grant check so a first, still-ungranted RequestSession also binds
        // (it then returns Pending below) — closing the TOFU window on the very first session.
        // Personal ServerMinted admissions check the selected approval before binding as well.
        //
        // Space-MCP (ServerMinted fork): the "target node" is AggregatorSentinelNodeId instead of
        // principal.RequestingNodeId — same GetAsync-then-Register shape, never a blind overwrite
        // (ConsumerGrain.RegisterAsync replaces the whole state unconditionally), so a
        // ServerMinted identity already bound to a DIFFERENT, non-sentinel node (a hijack attempt,
        // or a stale bind from before this identity existed) is rejected rather than silently
        // re-pointed.
        // The stream of an app (AppStream) shares that bind: it is the same identity.
        var boundTargetNodeId = principal.BindPolicy == ConsumerBindPolicy.NodeTofu
            ? principal.RequestingNodeId
            : AggregatorSentinelNodeId;
        try
        {
            var agentClientState = await clusterClient.GetGrain<IConsumerGrain>(agentClientId.Value).GetAsync();
            var hasRegisteredNodeId = !string.IsNullOrEmpty(agentClientState.NodeId.Value);
            if (hasRegisteredNodeId && agentClientState.NodeId != boundTargetNodeId)
            {
                logger.LogWarning(
                    "RequestSession rejected — agent-client NodeId mismatch agentClientId={ConsumerId} expectedNode={ExpectedNode} senderNode={NodeId}",
                    agentClientId.Value, agentClientState.NodeId.Value, boundTargetNodeId.Value);
                return new AdmissionResult.Denied("agent_client_node_mismatch");
            }
            if ((memberExecution is not null || isPersonal) && hasRegisteredNodeId
                && agentClientState.SpaceId != principal.ConsumerSpaceId)
                return AccessDenied;

            var refreshDisplayName = hasRegisteredNodeId
                && DisplayNameRules.IsValid(principal.DisplayName ?? string.Empty, allowControlChars: false)
                && !string.Equals(agentClientState.DisplayName, principal.DisplayName, StringComparison.Ordinal);
            if (memberExecution is not null && (!hasRegisteredNodeId || refreshDisplayName)
                && await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken) is null)
                return AccessDenied;
            if (personalApproval is not null && server.IsAsserted && (!hasRegisteredNodeId || refreshDisplayName)
                && await ResolvePersonalGrantAsync(principal, serverId, personalExecution!, personalApproval, cancellationToken) is null)
                return AccessDenied;

            if (!hasRegisteredNodeId)
            {
                // First use — bind the agent-client to the target node (TOFU). Use
                // principal.ConsumerSpaceId (the consumer's own space), NOT server.SpaceId.
                // DisplayName is informational only. Prefer the caller's bounded friendly name;
                // server-minted consumers use a stable generic label rather than exposing cagg_ ids.
                await clusterClient.GetGrain<IConsumerGrain>(agentClientId.Value)
                    .RegisterAsync(
                        principal.ConsumerSpaceId,
                        boundTargetNodeId,
                        ConsumerDisplayName(principal));
                // Audit: a security-state transition (identity permanently pinned to a node).
                logger.LogInformation(
                    "Agent-client bound (first use) agentClientId={ConsumerId} nodeId={NodeId} spaceId={SpaceId}",
                    agentClientId.Value, boundTargetNodeId.Value, principal.ConsumerSpaceId.Value);
            }
            else if (refreshDisplayName)
            {
                // The security bind was already verified above. Refresh only informational
                // metadata so existing identities acquire the CLI's real consumer name.
                await clusterClient.GetGrain<IConsumerGrain>(agentClientId.Value)
                    .RegisterAsync(principal.ConsumerSpaceId, boundTargetNodeId, principal.DisplayName!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Grain lookup failed — log and reject to fail closed.
            logger.LogError("Agent-client grain lookup failed agentClientId={ConsumerId} errorType={ErrorType}",
                agentClientId.Value, ex.GetType().Name);
            return new AdmissionResult.Denied("agent_client_lookup_failed");
        }

        var activeGrant = isPersonal
            ? personalGrant
            : memberExecution is not null
                ? memberGrant
                : await repository.GetActiveGrantAsync(server.SpaceId, agentClientId, serverId, cancellationToken);

        // Р26: an active grant is not enough — it must be a grant for THIS definition of the
        // server. SpaceGrain already suspends permissions at the moment a re-publish changes the
        // launch definition, so in the normal flow this never fires. It is here because that is
        // not the only way a definition can move:
        //   • PATCH /api/mcp-servers/{id} changes RemoteUrl/AuthMode for HTTP servers;
        //   • a grant approved before Р26 carries no digest at all;
        //   • any future write path someone adds without remembering to suspend.
        // Treating "no digest" as a mismatch is deliberate. The alternative — pass when unknown —
        // would make every pre-Р26 grant permanently exempt from the check we just added, which is
        // the failure mode this whole decision exists to remove. The cost is one re-approval per
        // existing permission, once.
        if (activeGrant is not null)
        {
            var currentDigest = personalExecution?.DefinitionDigest ?? McpServerDefinition.Digest(server);
            if (!string.Equals(activeGrant.ApprovedDefinitionDigest, currentDigest, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "Grant does not match the server's current definition — treating as ungranted "
                    + "grantId={GrantId} serverId={ServerId} approvedDigest={ApprovedDigest} currentDigest={CurrentDigest}",
                    activeGrant.Id.Value,
                    serverId.Value,
                    string.IsNullOrEmpty(activeGrant.ApprovedDefinitionDigest) ? "(none)" : activeGrant.ApprovedDefinitionDigest,
                    currentDigest);
                activeGrant = null;
            }
        }

        if (activeGrant is null)
        {
            if (memberExecution is not null || personalApproval is not null || (isPersonal && principal.ExpectedGrantId is not null))
                return AccessDenied;

            // G1: use principal.RequestingNodeId as the requesting-node attribution, not the
            // agent client identity.
            // 031 (mobile-push increment 2, relocated into the admission seam that survives the
            // Space-MCP extraction): CreateAccessRequestWithStatusAsync (not the plain
            // CreateAccessRequestAsync wrapper) so we can see Created — the trigger for the
            // owner push notify below MUST fire only on a fresh insert, never on the idempotent
            // "already pending" replay.
            var createResult = await clusterClient.GetGrain<ISpaceGrain>(server.SpaceId.Value)
                .CreateAccessRequestWithStatusAsync(
                    agentClientId,
                    serverId,
                    principal.RequestingNodeId); // requesting node = the node that sent Hello on this stream

            if (createResult.Created)
            {
                // Detached, best-effort, NEVER awaited: notify the Space owner's push-enabled
                // devices of the new pending request. DetachedNotifyRunner passes its OWN
                // timeout-bound CancellationToken (NOT `cancellationToken`) — the caller typically
                // disconnects immediately after receiving Pending, which would cancel
                // `cancellationToken` before the notify's HTTP sends complete. Its internal token
                // also means a timeout actually CANCELS the fan-out (not just abandons the await),
                // and it swallows/logs every exception so a notify failure can never surface into
                // or slow this admission call.
                var notifySpaceId = server.SpaceId;
                _ = Task.Run(() => DetachedNotifyRunner.RunAsync(
                    ct => notifier.NotifyOwnerOfNewRequestAsync(notifySpaceId, createResult.Request, ct),
                    TimeSpan.FromSeconds(15),
                    logger,
                    notifySpaceId.Value));
            }

            return new AdmissionResult.Pending(createResult.Request.Id);
        }

        if (personalExecution is not null && personalApproval is null)
            return AccessDenied;

        // 021 (Layer 2, admission): a grant exists and we are about to OPEN a real session — gate
        // on server availability HERE (not earlier), so the access-request/Pending path above
        // is never blocked by a momentarily-offline publisher (a durable access request can be
        // approved and consumed later). These two checks turn the #13 silent failure ("session
        // ready" then empty stdout, frames dropped) into a fast, explicit denial.
        //
        // (a) Not asserted: the server was omitted from the publisher's last SyncMcpServers — the
        // daemon explicitly stopped serving it even if the node is still online. Soft-retire closes
        // the "node online but server removed on reconnect" ghost that pure node-presence misses.
        if (!server.IsAsserted)
        {
            return new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.ServerUnavailable));
        }

        var sessionId = SessionId.New();
        // Recovery must be able to find this attempt if a wake or open outlives the request.
        // Wait for the reservation to commit before even contacting a publisher.
        if (memberExecution is not null && !await ReserveMemberBackendAsync(member!, memberHandle!,
            agentClientId, sessionId, memberExecution, cancellationToken))
            return AccessDenied;

        var execution = memberExecution ?? personalExecution;
        var isHttpCloud = McpServerTransports.IsHttpCloud(execution?.Transport ?? server.Transport);
        if (!isHttpCloud)
        {
            // (b) Publisher node offline: use the EXPLICIT NodeGrain.Status (Online/Offline) — set
            // authoritatively by ConnectAsync/MarkOfflineAsync — NOT the stale-timestamp heuristic
            // (display-only per 019). This avoids the 019 false-negative: a publisher whose heartbeat
            // is momentarily late but whose gRPC stream is alive still has Status=Online and is admitted.
            // DELIBERATE divergence from the spec's "active-connection registry" wording: the gateway's
            // SessionRoutingTable._streamsByNode is SILO-LOCAL, so on a multi-silo Fly deploy a publisher
            // connected to silo B would false-negative this check on silo A. NodeGrain.Status is
            // cluster-global. Do NOT "fix" this back to the local registry.
            //
            // 030 (push-to-wake): if the node is Offline and has a push token, attempt a silent APNs
            // push and wait up to WakeWaitSeconds (default 12 s) for the node to come Online.
            // NodeWakeCoordinator.TryWakeAsync returns false immediately (zero added latency) for
            // non-wakeable nodes (CLI/Android/old iOS — no PushToken or APNs unconfigured).
            var publisherNodeId = execution?.PublisherNodeId ?? server.PublisherNodeId;
            var ownerNode = await clusterClient.GetGrain<INodeGrain>(publisherNodeId.Value).GetAsync();
            if (execution is not null && ownerNode.Id != publisherNodeId)
                return AccessDenied;

            if (ownerNode.Status == NodeStatus.Offline)
            {
                if (memberExecution is not null
                    && await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken) is null)
                    return AccessDenied;
                if (personalApproval is not null
                    && await ResolvePersonalGrantAsync(principal, serverId, personalExecution!, personalApproval, cancellationToken) is null)
                    return AccessDenied;

                // 030: attempt wake — returns true only if the node came Online within the window.
                // TryWakeAsync returns false immediately (zero added latency) for non-wakeable nodes
                // (CLI/Android/old iOS — no PushToken or APNs sender not configured).
                TimeSpan? wakeWaitOverride = principal.BindPolicy == ConsumerBindPolicy.ServerMinted
                    ? ServerMintedWakeWait
                    : null;
                var woke = await wakeCoordinator.TryWakeAsync(
                    ownerNode, cancellationToken, wakeWaitOverride);
                if (execution is not null)
                    cancellationToken.ThrowIfCancellationRequested();

                if (!woke)
                {
                    // Not wake-capable, or wake timed out.
                    // Distinguish the timeout case: if APNs is configured AND the node has a push token
                    // we attempted a wake (sent + waited), so surface the actionable node_waking code
                    // so the agent knows to retry in ~30 s. Otherwise standard server_unavailable.
                    var wakeWasAttempted = wakeCoordinator.IsConfigured
                        && !string.IsNullOrEmpty(ownerNode.PushToken);
                    return new AdmissionResult.Denied(
                        wakeWasAttempted
                            ? KoratError.Message(KoratErrorCode.NodeWaking)
                            : KoratError.Message(KoratErrorCode.ServerUnavailable));
                }

                // Node came Online within the wake window — proceed normally.
                // Re-fetch the authoritative node status so the grant-open path sees Online.
                ownerNode = await clusterClient.GetGrain<INodeGrain>(publisherNodeId.Value).GetAsync();

                // FIX: re-fetch the server and re-validate IsAsserted/Status post-wake.
                // The pre-wake snapshot (above) was taken before the 12 s wait; the server could
                // have been disabled or un-asserted while we were waiting. Using the stale snapshot
                // opens a session against a server that is no longer available.
                var serverAfterWake = await repository.GetMcpServerAsync(serverId, cancellationToken);
                if (serverAfterWake is null || serverAfterWake.Status == McpServerStatus.Disabled
                    || !serverAfterWake.IsAsserted)
                {
                    return new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.ServerUnavailable));
                }
                if (execution is not null && (ownerNode.Id != publisherNodeId || ownerNode.Status != NodeStatus.Online
                    || serverAfterWake.Id != serverId || serverAfterWake.SpaceId != principal.ConsumerSpaceId
                    || serverAfterWake.Status != McpServerStatus.Published || execution != ServerExecution.From(serverAfterWake)))
                    return AccessDenied;

                // Use the post-wake snapshot going forward.
                server = serverAfterWake;
            }
        }
        // Increment 1: an http_cloud server has no publisher node to be offline/wake — there is
        // nothing to check here. Availability for http_cloud is Published && IsAsserted only
        // (already checked above at the top of this method), which is always true for these rows
        // (Crux Finding: http_cloud has no SyncMcpServers soft-retire path).

        // Step-A defense-in-depth: re-validate the grant is STILL Active immediately before
        // opening — tightens the GetActiveGrantAsync→OpenSession window so a revoke landing
        // mid-open cannot produce a live session against a revoked grant. GetActiveGrantAsync
        // filters Status == Active, so a revoked grant returns null.
        var recheckGrant = personalApproval is not null
            ? await ResolvePersonalGrantAsync(principal, serverId, personalExecution!, personalApproval, cancellationToken)
            : memberExecution is not null
                ? await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken)
                : await repository.GetActiveGrantAsync(server.SpaceId, agentClientId, serverId, cancellationToken);
        // Р26: the same digest condition as the first check. A re-publish landing inside this
        // window suspends the grant, but a suspension that races the read would otherwise let a
        // session open against a definition nobody approved — the exact window this recheck exists
        // to close, now widened to cover definition changes as well as revokes.
        if (recheckGrant is not null
            && !string.Equals(recheckGrant.ApprovedDefinitionDigest, McpServerDefinition.Digest(server), StringComparison.Ordinal))
        {
            recheckGrant = null;
        }
        if (recheckGrant is null)
        {
            return new AdmissionResult.Denied(KoratError.Message(KoratErrorCode.AccessDenied));
        }
        activeGrant = recheckGrant; // use the freshest grant snapshot for OpenAsync

        // G2: use the stable gateway grain for session-home assignment.
        var gatewayGrain = clusterClient.GetGrain<IGatewayGrain>(StableGatewayId.Value);
        var homeGatewayId = await gatewayGrain.AssignSessionHomeAsync();
        if (memberExecution is not null)
        {
            activeGrant = await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken);
            if (activeGrant is null)
                return AccessDenied;
        }
        else if (personalApproval is not null)
        {
            activeGrant = await ResolvePersonalGrantAsync(principal, serverId, personalExecution!, personalApproval, cancellationToken);
            if (activeGrant is null)
                return AccessDenied;
        }

        var sessionGrain = clusterClient.GetGrain<ISessionGrain>(sessionId.Value);

        // Increment 1: an http_cloud session's "publisher" is NodeId.Empty — there is no relay
        // node (mirrors InferencePointGrain.PublishOutboundAsync's "outbound: no relay node").
        var effectivePublisherNodeId = isHttpCloud
            ? new NodeId(string.Empty)
            : execution?.PublisherNodeId ?? server.PublisherNodeId;

        // G4: pass the actual SpaceId from the server record instead of hardcoding "default".
        // 022: also pass principal.AgentConnectionId (the per-stream id of THIS agent bridge, or
        // the aggregator's synthetic ConnectionId) so the SessionGrain persists it (DB column).
        // The route resolver will include it in SessionRouteInfo so publisher→agent frames reach
        // the correct bridge stream.
        var admissionConfirmed = execution is null;
        try
        {
            await sessionGrain.OpenAsync(
                activeGrant.Id,
                activeGrant.ConsumerId,
                activeGrant.McpServerId,
                principal.RequestingNodeId,  // G1: client node = the node that sent Hello on this stream
                effectivePublisherNodeId,
                homeGatewayId,
                server.SpaceId,              // G4: real SpaceId from the resolved server
                principal.AgentConnectionId); // 022: per-bridge ConnectionId for publisher→agent routing

            if (memberExecution is not null
                && await ResolveMemberGrantAsync(principal, serverId, memberExecution, cancellationToken) is null)
                return AccessDenied;
            if (personalApproval is not null
                && await ResolvePersonalGrantAsync(principal, serverId, personalExecution!, personalApproval, cancellationToken) is null)
                return AccessDenied;

            admissionConfirmed = true;
        }
        finally
        {
            // No route or session ID is published until the post-open decision succeeds.
            if (!admissionConfirmed)
                await CloseUnreturnedSessionAsync(sessionGrain);
        }

        // 005-mvp-relay-minimal: record the session-to-node routing BEFORE responding so the
        // peer stream can begin sending frames as soon as it receives SessionOpened without
        // racing the routing table insertion.
        // 022: pass principal.AgentConnectionId so ForwardFrameAsync routes publisher→agent frames
        // to the exact bridge stream (not to the shared NodeId slot).
        // F1: pass the same PayloadLimitPolicy advertised in SessionOpened so the routing table
        // enforces the same limits it tells the node about.
        var advertizedPolicy = new PayloadLimitPolicy();
        routingTable.OpenSession(sessionId, principal.RequestingNodeId, effectivePublisherNodeId, serverId, server.SpaceId,
            principal.AgentConnectionId, advertizedPolicy, isHttpCloud: isHttpCloud,
            isMemberPublisher: memberExecution is not null && !isHttpCloud);

        // 031-relay-confidentiality: stamp advisory peer_supports_e2e flag on SessionOpened so the
        // agent can decide whether to attempt a handshake immediately. This is ADVISORY — the agent
        // MUST still validate the handshake outcome rather than trusting this flag blindly. Old cloud
        // omits the field (proto3 default false), which is the correct safe fallback.
        // Increment 1 (Crux Finding 9): E2E is semantically inapplicable to an http_cloud session
        // — the cloud IS the terminus (it must decrypt to make the outbound HTTP call), and there
        // is no publisher node to query a capability from. Force false without attempting the check.
        //
        // Space-MCP (SF-8): E2E is likewise inapplicable to a ServerMinted (aggregator-opened)
        // session — the cloud is again the plaintext terminus (it must decrypt to serve the HTTP
        // MCP responder), so force false and skip the capability query entirely, same as http_cloud.
        var publisherSupportsE2e = false;
        if (!isHttpCloud && principal.BindPolicy != ConsumerBindPolicy.ServerMinted)
        {
            try
            {
                publisherSupportsE2e = await clusterClient.GetGrain<INodeGrain>(server.PublisherNodeId.Value)
                    .HasCapabilityAsync("e2e-v1");
            }
            catch (OperationCanceledException) { throw; }
            catch { /* best-effort — advisory flag only; failure means false */ }
        }

        return new AdmissionResult.Opened(sessionId, homeGatewayId, publisherSupportsE2e)
        { AdmittedGrantId = activeGrant.Id };
    }

    private static bool MatchesMemberIdentity(MemberServicePin pin, string handle, ConsumerPrincipal principal, McpServerId serverId) =>
        principal.BindPolicy == ConsumerBindPolicy.ServerMinted && principal.RequestingNodeId == AggregatorSentinelNodeId
        && SpaceMcpConsumerIdentity.SyntheticConnectionId(handle) == principal.AgentConnectionId
        && principal.AgentId is null && pin.AccountId != Guid.Empty && pin.ActivationId != Guid.Empty
        && pin.OwnerId != Guid.Empty && pin.OwnerId != pin.AccountId && !string.IsNullOrWhiteSpace(pin.AuthorizationId)
        && !string.IsNullOrWhiteSpace(pin.ApplicationId) && !string.IsNullOrWhiteSpace(pin.ClientId)
        && !string.IsNullOrWhiteSpace(pin.SpaceId) && pin.SpaceId == principal.ConsumerSpaceId.Value
        && !string.IsNullOrWhiteSpace(pin.ServerId) && pin.ServerId == serverId.Value
        && !string.IsNullOrWhiteSpace(pin.GrantId) && pin.Stamp is { Length: 64 }
        && principal.ConsumerId == SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId, new UserId(pin.AccountId), principal.ConsumerSpaceId);

    private sealed record ServerExecution(NodeId PublisherNodeId, string Transport, string DefinitionDigest)
    {
        public static ServerExecution From(McpServer server) =>
            new(server.PublisherNodeId, server.Transport, McpServerDefinition.Digest(server));
    }

    private async Task<bool> ReserveMemberBackendAsync(MemberServicePin pin, string handle, ConsumerId consumer,
        SessionId sessionId, ServerExecution execution, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var reserved = await memberPolicy!.ReserveBackendAsync(pin, consumer, handle, sessionId,
                execution.PublisherNodeId, execution.Transport, execution.DefinitionDigest, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return reserved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Unable to reserve employee service admission errorType={ErrorType}", ex.GetType().Name);
            return false;
        }
    }

    private async Task<Grant?> ResolveMemberGrantAsync(ConsumerPrincipal principal, McpServerId serverId,
        ServerExecution execution, CancellationToken cancellationToken)
    {
        var pin = principal.Member!;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var target = await memberPolicy!.ResolveAsync(pin, principal.ConsumerId, principal.ConsumerSpaceId, serverId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (target is not { Server: { } server, Grant: { } grant }
                || server.Id != serverId || server.SpaceId != principal.ConsumerSpaceId
                || server.Status != McpServerStatus.Published || !server.IsAsserted
                || ServerExecution.From(server) != execution
                || grant.Id.Value != pin.GrantId || grant.ConsumerId != principal.ConsumerId
                || grant.SpaceId != server.SpaceId || grant.McpServerId != serverId
                || grant.Status != GrantStatus.Active || grant.RevokedAt is not null || grant.RevokedByUserId is not null
                || grant.CreatedFromAccessRequestId is not null || grant.ApprovedByUserId.Value != pin.OwnerId
                || !string.Equals(grant.ApprovedDefinitionDigest, execution.DefinitionDigest, StringComparison.Ordinal))
                return null;

            return grant;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Unable to verify employee service admission errorType={ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    private async Task<Grant?> ResolvePersonalGrantAsync(ConsumerPrincipal principal, McpServerId serverId,
        ServerExecution execution, PersonalApproval approval, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var server = await repository.GetMcpServerAsync(serverId, cancellationToken);
            if (server is null || !server.IsAsserted || ServerExecution.From(server) != execution)
                return null;

            var grant = await repository.GetActiveGrantAsync(principal.ConsumerSpaceId, principal.ConsumerId, serverId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return server.IsAsserted && ServerExecution.From(server) == execution
                && PersonalApproval.Resolve(server, principal.ConsumerSpaceId, principal.ConsumerId, serverId, grant) == approval
                ? grant : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Unable to verify personal service admission errorType={ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    private async Task CloseUnreturnedSessionAsync(ISessionGrain session)
    {
        try
        {
            // Close the attempted session even if a failed open has no visible route.
            await session.CloseAsync(SessionCloseReason.Revoked);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Unable to close unreturned admission session ({ErrorType})", ex.GetType().Name);
        }
    }

    private static string ConsumerDisplayName(ConsumerPrincipal principal)
    {
        if (DisplayNameRules.IsValid(principal.DisplayName ?? string.Empty, allowControlChars: false))
            return principal.DisplayName!;

        if (principal.BindPolicy == ConsumerBindPolicy.ServerMinted)
            return "Connected MCP client";

        var value = principal.ConsumerId.Value;
        var shortId = value.Length >= 8 ? value[..8] : value;
        return $"consumer-{shortId}";
    }
}
