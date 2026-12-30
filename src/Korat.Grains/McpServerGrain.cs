using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Domain.Persistence;
using Microsoft.Extensions.Logging;
using UserId = Korat.Domain.Auth.UserId;

namespace Korat.Grains;

/// <summary>Grain одного MCP-сервера: команда запуска и флаг Disabled.</summary>
public sealed class McpServerGrain(IMetadataRepository repository, ILogger<McpServerGrain> logger) : Grain, IMcpServerGrain
{
    private McpServer _state = new()
    {
        Id = default,
        SpaceId = default,
        PublisherNodeId = default,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var persisted = await repository.GetMcpServerAsync(new McpServerId(this.GetPrimaryKeyString()), cancellationToken);
        if (persisted is not null)
            _state = persisted;
        await base.OnActivateAsync(cancellationToken);
    }

    /// <summary>
    /// Saves <paramref name="next"/> and only then makes it the grain's state. Changing
    /// <c>_state</c> first would make a failed write look like success to every later reader.
    /// </summary>
    private async Task<McpServer> SaveAsync(McpServer next)
    {
        await repository.UpsertMcpServerAsync(next);
        _state = next;
        return _state;
    }

    public async Task<McpServer> PublishAsync(SpaceId spaceId, NodeId publisherNodeId, string displayName, string command, string args,
        bool encryptedOnly = false)
    {
        var now = DateTimeOffset.UtcNow;
        return await SaveAsync(new McpServer
        {
            Id = new McpServerId(this.GetPrimaryKeyString()),
            SpaceId = spaceId,
            PublisherNodeId = publisherNodeId,
            DisplayName = displayName,
            LaunchCommand = command,
            LaunchArguments = args,
            EncryptedOnly = encryptedOnly,
            Status = McpServerStatus.Published,
            // 021: a (re)publish always asserts the server — the node is explicitly declaring it.
            IsAsserted = true,
            LastSeenAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
    }

    public async Task<McpServer> UpdateCommandAsync(string command, string args, bool currentWasApproved = true,
        bool encryptedOnly = false)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);

        var now = DateTimeOffset.UtcNow;
        var next = _state.Copy();

        // Р27: remember what this server WAS, so the owner approving the resulting access request
        // can see a diff instead of a bare "something changed". Only recorded on an actual change —
        // a daemon re-declaring the identical definition on every reconnect must not overwrite the
        // history with "was X, now X" and bury the real change.
        if (!string.Equals(_state.LaunchCommand, command, StringComparison.Ordinal)
            || !string.Equals(_state.LaunchArguments, args, StringComparison.Ordinal))
        {
            // Until the owner approves again, the baseline stays at the definition before the
            // FIRST unapproved change. Moving it on every change would let a second, trivial edit
            // hide the first one from the diff.
            if (currentWasApproved || _state.DefinitionChangedAt is null)
            {
                next.PreviousLaunchCommand = _state.LaunchCommand;
                next.PreviousLaunchArguments = _state.LaunchArguments;
            }
            next.DefinitionChangedAt = now;
        }

        next.LaunchCommand = command;
        next.LaunchArguments = args;
        next.EncryptedOnly = encryptedOnly;
        // Disable goes straight to this grain, so it can land after SpaceGrain read the server as
        // enabled. A publisher's re-declaration must not undo the owner's decision.
        if (next.Status != McpServerStatus.Disabled)
            next.Status = McpServerStatus.Published;
        // 021: an update (reconnect re-publish of the same server) re-asserts it.
        next.IsAsserted = true;
        next.LastSeenAt = now;
        next.UpdatedAt = now;
        return await SaveAsync(next);
    }

    /// <summary>
    /// 021 (Layer 1): flip the IsAsserted bit without touching Status or other fields.
    /// Called by SpaceGrain.SyncMcpServersAsync during the soft-retire pass (asserted=false)
    /// after the upsert pass so a server present in the set is never transiently retired.
    /// </summary>
    public async Task<McpServer> SetAssertedAsync(bool asserted)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);

        var next = _state.Copy();
        next.IsAsserted = asserted;
        next.UpdatedAt = DateTimeOffset.UtcNow;
        return await SaveAsync(next);
    }

    // UNWIRED/DEFERRED: the `userId` parameter is not used — DisableAsync does not record who
    // disabled the server (no audit column on McpServerRecord). Adding an audit column requires
    // a migration that is outside this agent's scope. The parameter is kept in the interface
    // signature (touching it would ripple into apps/Korat.Cloud callers, which another agent owns).
    // TODO: add DisabledByUserId column to McpServerRecord + migration to wire up the audit trail.
    //
    // Returns true if this call actually transitioned the server to Disabled, false if it was
    // already Disabled (idempotent no-op — no repository write). Callers (the /disable endpoint)
    // use this to skip the audit-log write + UpdatedAt bump on a repeat disable.
    public async Task<bool> DisableAsync(UserId userId)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);

        var next = _state.Copy();
        var changed = StateTransitions.DisableMcpServer(next, DateTimeOffset.UtcNow);
        if (changed)
        {
            await SaveAsync(next);
            // Increment 1 (spec §6): disabling an http_cloud server closes its upstream MCP
            // session so a re-enable re-initializes cleanly instead of reusing stale state.
            // The caller goes on when this fails: it has to close the sessions and to record the change.
            // The proxy sends nothing to a disabled server, and it restarts when the server is enabled.
            try { await RestartProxyAsync(); }
            catch (Exception ex)
            {
                logger.LogWarning("The proxy of a disabled server did not restart server={ServerId} errorType={ErrorType}",
                    _state.Id.Value, ex.GetType().Name);
            }
        }
        return changed;
    }

    // Symmetric re-enable (mirrors IInferencePointGrain.EnableAsync). Same UNWIRED/DEFERRED note
    // as DisableAsync above applies to the unused `userId` parameter (no audit column yet).
    //
    // Returns true if this call actually transitioned the server to Published, false if it was
    // already Published (idempotent no-op — no repository write), same convention as
    // DisableAsync above.
    public async Task<bool> EnableAsync(UserId userId)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);

        var hasUsableOAuthToken = true;
        if (Korat.Domain.McpServerAuthModes.IsOAuth(_state.AuthMode))
            hasUsableOAuthToken = await repository.GetMcpServerOAuthTokenCiphertextAsync(_state.Id) is not null;

        var next = _state.Copy();
        var changed = StateTransitions.EnableMcpServer(next, DateTimeOffset.UtcNow, hasUsableOAuthToken);
        if (changed)
        {
            var before = _state;
            await SaveAsync(next);
            // The proxy may have started again while the server was disabled, because a session was
            // closed or an app sent something. It would go on refusing with the status it read then.
            try { await RestartProxyAsync(); }
            catch
            {
                // An enabled server that refuses everything would look finished, also to a repeat.
                await SaveAsync(before);
                throw;
            }
        }
        return changed;
    }

    /// <summary>The proxy of an HTTP server reads its status and settings only when it starts.</summary>
    private Task RestartProxyAsync() => McpServerTransports.IsHttpCloud(_state.Transport)
        ? GrainFactory.GetGrain<IHttpMcpProxyGrain>(_state.Id.Value).EvictAsync()
        : Task.CompletedTask;

    public async Task<McpServer> PublishHttpCloudAsync(
        SpaceId spaceId, string displayName, string remoteUrl, string authMode, string? authHeaderName, string? secretHint)
    {
        var now = DateTimeOffset.UtcNow;
        return await SaveAsync(new McpServer
        {
            Id = new McpServerId(this.GetPrimaryKeyString()),
            SpaceId = spaceId,
            PublisherNodeId = new NodeId(string.Empty), // http_cloud: no relay node
            DisplayName = displayName,
            Transport = McpServerTransports.HttpCloud,
            RemoteUrl = remoteUrl,
            AuthMode = authMode,
            AuthHeaderName = authHeaderName,
            SecretHint = secretHint,
            Status = McpServerAuthModes.IsOAuth(authMode) ? McpServerStatus.NeedsReauth : McpServerStatus.Published,
            IsAsserted = true, // http_cloud has no SyncMcpServers soft-retire path — always asserted
            LastSeenAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
    }

    public async Task<McpServer> RenameAsync(string displayName)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);
        if (_state.DisplayName == displayName)
            return _state;
        if (await repository.GetMcpServerByDisplayNameAsync(_state.SpaceId, displayName) is not null)
            throw new KoratDomainException(KoratErrorCode.DuplicateServerName);

        var next = _state.Copy();
        next.DisplayName = displayName;
        next.UpdatedAt = DateTimeOffset.UtcNow;
        return await SaveAsync(next);
    }

    public async Task<McpServer> UpdateHttpCloudConfigAsync(
        string? remoteUrl, string? authMode, string? authHeaderName, string? secretHint,
        bool clearAuthHeaderName = false, bool clearSecretHint = false)
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);

        var next = _state.Copy();
        if (remoteUrl is not null)
            next.RemoteUrl = remoteUrl;
        if (authMode is not null)
            next.AuthMode = authMode;
        if (clearAuthHeaderName)
            next.AuthHeaderName = null;
        else if (authHeaderName is not null)
            next.AuthHeaderName = authHeaderName;
        // Finding 16, M4: clearSecretHint is checked BEFORE the "secretHint is not null" branch
        // so a clear always wins over a stale non-null hint — the two flags are never both
        // meaningful in the same call (the caller passes secretHint only when setting a NEW
        // secret, clearSecretHint only when clearing), but this ordering makes clear the
        // deliberate precedent, exactly mirroring the clearAuthHeaderName branch above.
        if (clearSecretHint)
            next.SecretHint = null;
        else if (secretHint is not null)
            next.SecretHint = secretHint;
        next.UpdatedAt = DateTimeOffset.UtcNow;
        return await SaveAsync(next);
    }

    public async Task<McpServer> MarkOAuthConnectedAsync()
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);
        // T1 opus-nit, closed in Task 4: a server the owner has since Disabled must stay
        // Disabled — a completed OAuth callback (possibly delayed/replayed) must never fail-open
        // a disabled server back to Published just because a token arrived. Admission (Status)
        // and dispatch-time token presence are independent gates; this is the admission gate's
        // own guard, not a substitute for HttpMcpProxyGrain's oauth-missing-token check (Task 5).
        if (_state.Status == McpServerStatus.Disabled)
            return _state;
        if (_state.Status != McpServerStatus.Published)
        {
            var next = _state.Copy();
            next.Status = McpServerStatus.Published;
            next.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveAsync(next);
        }
        // Also when the server worked before: the proxy would go on with the sign-in that was replaced.
        await RestartProxyAsync();
        return _state;
    }

    public async Task<McpServer> MarkNeedsReauthAsync()
    {
        if (_state.Id == default)
            throw new KoratDomainException(KoratErrorCode.NotFound);
        // A disabled server stays disabled. Enabling it looks for a usable sign-in.
        if (_state.Status is not (McpServerStatus.NeedsReauth or McpServerStatus.Disabled))
        {
            var next = _state.Copy();
            next.Status = McpServerStatus.NeedsReauth;
            next.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveAsync(next);
            await GrainFactory.GetGrain<IHttpMcpProxyGrain>(_state.Id.Value).EvictAsync();
        }
        return _state;
    }

    public async Task<bool> EndSignInAsync(string ciphertext)
    {
        // The sign-in goes first. Enabling a server looks only for a stored one, so if the hub stops
        // in between, a dead sign-in must not be left behind.
        if (_state.Id == default || !await repository.ReplaceMcpServerOAuthTokenAsync(_state.Id, ciphertext, null))
            return false;
        // One turn does both. A sign-in that is finished meanwhile publishes the server after this.
        await MarkNeedsReauthAsync();
        return true;
    }

    // `korat mcp remove` / unpublish: hard-delete the row (distinct from DisableAsync, which
    // keeps the server in the catalog as Disabled). After this the server is gone for good —
    // a grain rehydrate won't find a row to reload. Reset state + deactivate this grain.
    public async Task RemoveAsync()
    {
        if (_state.Id == default)
            return; // never published / already removed — nothing to delete.

        var wasHttpCloud = Korat.Domain.McpServerTransports.IsHttpCloud(_state.Transport);
        var serverId = _state.Id;
        await repository.DeleteMcpServerAsync(new McpServerId(this.GetPrimaryKeyString()));
        _state = new McpServer
        {
            Id = default,
            SpaceId = default,
            PublisherNodeId = default,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        if (wasHttpCloud)
            await GrainFactory.GetGrain<IHttpMcpProxyGrain>(serverId.Value).EvictAsync();
        DeactivateOnIdle();
    }

    public Task<McpServer> GetAsync() => Task.FromResult(_state);
}
