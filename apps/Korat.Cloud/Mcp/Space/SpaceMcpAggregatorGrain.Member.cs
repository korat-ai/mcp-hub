using System.Text.Json.Nodes;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    private MemberServicePin? Member => _binding?.Member;
    // A denied generation never recovers on this activation, even if cleanup is delayed or
    // another approval is issued. The client must initialize a fresh session with its new pin.
    private bool _memberInvalidated;
    private Func<Task>? _memberDropConsumer;

    private bool HasActiveMemberDelivery(MemberServicePin pin) =>
        !_tornDown && !_memberInvalidated && Member == pin && _delivery is { IsActive: true };

    private async Task<MemberServiceTarget?> ResolveMemberTargetAsync(string serverId, CancellationToken ct)
    {
        var pin = Member;
        if (pin is null || _tornDown || _memberInvalidated) return null;
        MemberServiceTarget? target = null;
        try
        {
            if (memberPolicy is not null && pin.SpaceId == _spaceId.Value && pin.ServerId == serverId
                && pin.OwnerId == _owner.Value && pin.AccountId != Guid.Empty && pin.ActivationId != Guid.Empty
                && !string.IsNullOrWhiteSpace(pin.Stamp) && !string.IsNullOrWhiteSpace(pin.AuthorizationId)
                && !string.IsNullOrWhiteSpace(pin.ApplicationId) && !string.IsNullOrWhiteSpace(pin.ClientId))
                target = await memberPolicy.ResolveAsync(pin, _consumerIdentity, _spaceId, new McpServerId(serverId), ct);
        }
        catch (Exception)
        {
            // Do not expose policy exceptions or fall back to legacy/owner grants.
        }
        if (ct.IsCancellationRequested || _tornDown || _memberInvalidated || Member != pin
            // Initial authorization and registry setup precede delivery registration.
            || _delivery is { IsActive: false }
            || target is null || target.Server.Id.Value != pin.ServerId || target.Server.SpaceId != _spaceId
            || target.Server.Status != McpServerStatus.Published
            || target.Grant.Id.Value != pin.GrantId || target.Grant.SpaceId != _spaceId
            || target.Grant.ConsumerId != _consumerIdentity || target.Grant.McpServerId != target.Server.Id
            || target.Grant.Status != GrantStatus.Active
            || !string.Equals(target.Grant.ApprovedDefinitionDigest, McpServerDefinition.Digest(target.Server), StringComparison.Ordinal))
        {
            InvalidateMemberLocal();
            return null;
        }
        return target;
    }

    private void InvalidateMemberLocal()
    {
        _memberInvalidated = true;
        _delivery?.Close();
        _reconcileTimer?.Dispose();
        _reconcileTimer = null;
        _cursorBump.TrySetResult();
        _notificationSignal.TrySetResult();
        // Close pending requests synchronously, before any best-effort cleanup awaits.
        var backends = _backendsBySessionId.Values.ToArray();
        foreach (var backend in backends) backend.OnClosed("member authority unavailable");
        _backendsBySessionId.Clear();
        _backendsBySlug.Clear();
        _catalog.RemoveGrantedExcept(new HashSet<string>(StringComparer.Ordinal));
        _catalog.SetUngranted([]);
        _reservedSlugsByServerId.Clear();
        _takenSlugs.Clear();
        _content.RemoveExcept(new HashSet<string>(StringComparer.Ordinal));
        _subscriptions.Clear();
        _pendingSubscriptions.Clear();
        _notifications.Clear();
        _dirtyCatalogs.Clear();
        foreach (var backend in backends)
            _ = TerminateBackendBestEffortAsync(backend, SessionCloseReason.Revoked);
        _ = CleanupMemberConsumerAsync();
    }

    private async Task<MemberReceiverReservation> ReserveMemberHandleAsync(MemberServicePin pin, string handle,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MemberReceiverReservation? reserved = null;
        try
        {
            if (memberPolicy is IMemberReceiverPolicy policy)
                reserved = await policy.ReserveReceiverAsync(pin, _consumerIdentity, handle, ct);
        }
        catch (Exception)
        {
            // A failed or uncertain commit gives this activation no permission to register.
        }

        ct.ThrowIfCancellationRequested();
        // Withdrawal can commit between the handle write and its acknowledgement.
        // A reservation records work to reconcile, it cannot renew authority.
        if (reserved is null || _tornDown || _memberInvalidated || Member != pin ||
            await ResolveMemberTargetAsync(pin.ServerId, ct) is null)
            throw new InvalidOperationException("Session authority is unavailable.");
        return reserved;
    }

    private static async Task StartMemberReceiverAsync(MemberReceiverReservation receiver, CancellationToken ct)
    {
        try
        {
            if (await receiver.StartAsync(ct)) return;
        }
        catch (Exception)
        {
            // An uncertain start may already have committed. Never retry it or confirm it.
        }
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Session authority is unavailable.");
    }

    // Capture the exact compensating action even if registration partially succeeds
    // and then throws. Re-arm after an interleaved invalidation: the consumer index
    // entry may have been added after the first unregister already ran.
    private async Task RegisterMemberConsumerAsync(MemberServicePin pin, Func<Task> register, Func<Task> undo,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_tornDown || _memberInvalidated || Member != pin)
            throw new InvalidOperationException("Session has ended.");
        _memberDropConsumer = undo;
        try
        {
            // Observe the actual completion before compensating. WaitAsync alone
            // would miss a registration that installs its entry after cancellation.
            await register();
            ct.ThrowIfCancellationRequested();
            if (_tornDown || _memberInvalidated || Member != pin)
                throw new InvalidOperationException("Session has ended.");
        }
        catch
        {
            _memberDropConsumer = undo;
            InvalidateMemberLocal();
            throw;
        }
        if (await ResolveMemberTargetAsync(pin.ServerId, ct) is null)
            throw new InvalidOperationException("Session has ended.");
    }

    private async Task CleanupMemberConsumerAsync()
    {
        var consumer = _memberDropConsumer;
        _memberDropConsumer = null;
        if (consumer is not null)
        {
            try { await consumer(); }
            catch (Exception) { logger.LogWarning("Space-MCP: member session registration cleanup failed."); }
        }
    }

    private async Task<IReadOnlyList<BackendServer>> DiscoverForSessionAsync(CancellationToken ct)
    {
        if (Member is not { } pin)
            return await SpaceServerDiscovery.DiscoverAsync(clusterClient, repository, _spaceId, _consumerIdentity, ct);
        var target = await ResolveMemberTargetAsync(pin.ServerId, ct);
        return target is null ? [] : [new(target.Server.Id, target.Server.DisplayName, target.Server.IsAsserted, true)];
    }

    private async Task<bool> PrepareMemberCatalogAsync()
    {
        if (Member is not { } pin || await ResolveMemberTargetAsync(pin.ServerId, CancellationToken.None) is null)
            return false;
        // Projection precedes serialization, labels and route lookup; remove even previously
        // populated foreign caches and synthetic access-request tools.
        var allowed = new HashSet<string>(StringComparer.Ordinal) { pin.ServerId };
        _catalog.RemoveGrantedExcept(allowed);
        _catalog.SetUngranted([]);
        _content.RemoveExcept(new HashSet<string>(StringComparer.Ordinal));
        _subscriptions.Clear();
        _pendingSubscriptions.Clear();
        _notifications.Clear();
        return !_tornDown && !_memberInvalidated && Member == pin;
    }

    private async Task<bool> AuthorizeMemberSendAsync(string serverId, string? method, JsonObject? parameters, CancellationToken ct)
    {
        // Null is reserved by SpaceBackendSession for its locally generated -32601
        // response to a server-initiated request. Recheck the same pin for that reply too.
        if (method is not (null or "initialize" or "notifications/initialized" or "tools/list" or "tools/call" or "ping"))
            return false;
        var target = await ResolveMemberTargetAsync(serverId, ct);
        if (target is null || _tornDown || _memberInvalidated) return false;
        if (method == "tools/call")
        {
            var name = StringValue(parameters?["name"]);
            // A reopen/refresh may have removed a tool after dispatch resolved its old name.
            var slug = _reservedSlugsByServerId.GetValueOrDefault(serverId);
            if (name is null || slug is null
                || !_catalog.TryResolve(ToolNamespacer.Namespaced(slug, name), out var current)
                || current is null || current.Kind != RouteKind.Tool || current.ServerId != serverId
                || current.OriginalName != name) return false;
        }
        return true;
    }

    private async Task<string?> DispatchMemberAsync(JsonRpcMessage msg)
    {
        if (_tornDown || !_initialized)
            return JsonRpcMessage.Error(msg.Id, -32002, "not initialized");
        if (!await PrepareMemberCatalogAsync())
            return JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable.");
        if (msg.Id is null)
            return null; // Only normal acknowledgement; never forward client notifications.
        if (msg.IsResponse) return null;
        if (msg.Method == "initialize")
            return _cachedInitializeResultJson is null
                ? JsonRpcMessage.Error(msg.Id, -32002, "not initialized")
                : JsonRpcMessage.Result(msg.Id, _cachedInitializeResultJson);
        if (msg.Method == "tools/list")
        {
            if (msg.Params?["cursor"] is not null)
                return JsonRpcMessage.Error(msg.Id, -32602, "This catalog has no continuation cursor.");
            StartDirtyCatalogRefreshes(CancellationToken.None);
            return JsonRpcMessage.Result(msg.Id, _catalog.ToolsListJson());
        }
        if (msg.Method == "tools/call")
            return (await HandleToolCallAsync(msg, attributeTool: false)).Response;
        return msg.Method == "ping" ? JsonRpcMessage.Result(msg.Id, "{}")
            : JsonRpcMessage.Error(msg.Id, -32601, "Method not found.");
    }

    private static string BuildMemberInitializeResultJson(string protocolVersion) => new JsonObject
    {
        ["protocolVersion"] = protocolVersion,
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["serverInfo"] = new JsonObject { ["name"] = "korat-space", ["version"] = "1" },
    }.ToJsonString();
}
