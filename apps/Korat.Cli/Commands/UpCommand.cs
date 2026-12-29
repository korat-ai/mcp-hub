using System.CommandLine;
using Grpc.Core;
using Korat.Cli.Auth;
using Korat.Cli.Config;
using Korat.Cli.Gateway;
using Korat.Cli.Mcp;
using Korat.Cli.Service;
using Korat.Cli.Util;
using Korat.Protocol;
using Korat.Relay.V1;

namespace Korat.Cli.Commands;

/// <summary>
/// <c>korat up</c> — foreground debug mode.
///
/// Serves ALL locally-registered MCP servers (reads from config.json).
/// Reuses <see cref="NodeServiceHost"/> for publish/route/reconcile so the foreground
/// mode and the background daemon share identical logic.
///
/// Optional <c>--serve &lt;name&gt;</c> limits bridging to a single server (back-compat).
/// </summary>
public static class UpCommand
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);

    public static Command Create()
    {
        var command = new Command("up", "Start the local publisher runtime (foreground debug mode)");
        var nameOption = new Option<string?>("--name", "Publisher runtime display name (defaults to machine name)");
        var serveOption = new Option<string?>("--serve",
            "Limit bridging to a single registered server by name (optional; default is all).");
        command.AddOption(nameOption);
        command.AddOption(serveOption);
        command.SetHandler(RunAsync, nameOption, serveOption);
        return command;
    }

    /// <summary>
    /// Both publish the servers of this computer, and the hub uses only the one that has connected last.
    /// <see langword="null"/> without a running service, and also when the system does not tell in time.
    /// </summary>
    internal static async Task<string?> ServiceNoticeAsync(IServiceController? service, TimeSpan limit)
    {
        try
        {
            using var timeout = new CancellationTokenSource(limit);
            if (service is null || !(await service.GetStatusAsync(timeout.Token).WaitAsync(limit)).IsRunning) return null;
        }
        catch (Exception)
        {
            return null;
        }
        return "The korat service is running and publishes the MCP servers of this computer, too. While `korat up` runs, " +
               "it serves them instead of the service. The service takes over again within a minute after `korat up` has ended. " +
               "If you do not need the service, `korat service uninstall` removes it.";
    }

    private static async Task RunAsync(string? displayName, string? serveName)
    {
        ProgramFile.LoadAll();
        // SP4: load CliCredentials (Bearer) — used for gRPC authentication.
        var credStore = new CredentialStore();
        var cliCreds = await credStore.LoadAsync();

        var store = new LocalIdentityStore();
        var identity = store.LoadOrCreate();
        if (string.IsNullOrWhiteSpace(identity.CloudUrl))
        {
            Console.Error.WriteLine("Cloud URL is missing. Run `korat login` first.");
            Environment.ExitCode = 1;
            return;
        }

        // Determine the server list to bridge (resolved once; survives reconnects).
        List<LocalMcpServer> servers;
        if (!string.IsNullOrWhiteSpace(serveName))
        {
            var match = identity.McpServers.FirstOrDefault(s =>
                string.Equals(s.DisplayName, serveName, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                Console.Error.WriteLine(
                    $"MCP server '{serveName}' is not registered on this machine. " +
                    "Run `korat mcp add <name> --command \"...\"` first.");
                Environment.ExitCode = 1;
                return;
            }
            servers = [match];
        }
        else
        {
            servers = identity.McpServers;
        }

        if (LoadPublisherKey("") is not { } publisherKey) return;
        using var publisherKeyLifetime = publisherKey;
        if (await ServiceNoticeAsync(ServiceCommand.TryGetController(), TimeSpan.FromSeconds(5)) is { } notice)
            Console.Error.WriteLine(notice);

        var nodeName = string.IsNullOrWhiteSpace(displayName) ? Environment.MachineName : displayName;
        using var cts = new CancellationTokenSource();
        using var signals = new ShutdownSignals(cts);
        using var job = WindowsJob.Start();

        // ── Outer reconnect loop (Bug 2) ─────────────────────────────────────
        // On stream loss (cloud restart) reconnect rather than exiting — mirrors
        // the daemon's reconnect loop. Exit ONLY on real Ctrl+C / SIGTERM.
        var backoff = new ReconnectBackoff();
        var credentialRejected = false; // why the hub ended the last stream

        while (!cts.IsCancellationRequested)
        {
            NodeGatewayConnection connection;
            try
            {
                // Пропуск перечитывается на каждой попытке, а не берётся снимком со старта.
                // Провайдер выдаёт его на часы, а этот цикл живёт сутками: со снимком первое
                // же переподключение после истечения ушло бы к шлюзу с мёртвым пропуском.
                // Чтение заодно обновляет истёкший (см. CredentialStore.LoadAsync).
                cliCreds = await credStore.LoadAsync(cts.Token) ?? cliCreds;
                identity = store.FollowSignIn(identity, cliCreds);
                connection = await NodeGatewayConnection.ConnectAsync(
                    identity, nodeName, cts.Token, cliCreds, nodeKind: "publisher");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (GatewayRefusedException ex) when (credentialRejected && cliCreds is not null && !CredentialStore.IsExpiring(cliCreds))
            {
                // The hub ended the last stream because of its credential and turned down the one
                // on disk now. Only a person can fix that. An expired one is different: the provider
                // may have failed to renew it just now, so the runtime tries again below.
                Console.Error.WriteLine(
                    $"The hub at {identity.CloudUrl} no longer accepts this sign-in: {ex.Reason}. " +
                    "Run `korat login` to sign in again.");
                Environment.ExitCode = 1;
                break;
            }
            catch (Exception ex)
            {
                var delay = backoff.OnDisconnect();
                Console.Error.WriteLine(
                    $"Could not reach Korat cloud at {identity.CloudUrl}: {ex.Message} — retrying in {delay.TotalSeconds:F0}s");
                try { await Task.Delay(delay, cts.Token); } catch (OperationCanceledException) { break; }
                continue;
            }

            Korat.Cli.Util.UpgradeNotice.MaybeWarn(connection.GatewayHello.CurrentCliVersion);
            // fix/default-space-placeholder: persist the server-authoritative SpaceId on first
            // successful connect so the client no longer stores the "default" placeholder.
            try
            {
                store.PersistResolvedSpaceId(identity, connection.GatewayHello.ResolvedSpaceId);
            }
            catch (Exception ex)
            {
                // The connection works without it. The next one tries again.
                Console.Error.WriteLine($"Could not save the Space id: {ex.Message}");
            }
            Console.WriteLine($"Publisher runtime {identity.NodeId} ({nodeName}) online -> {identity.CloudUrl}");
            Console.WriteLine($"Serving {servers.Count} server(s). Press Ctrl+C to stop.");
            Console.WriteLine("Note: agents/inference points added after startup require a restart of 'korat up' (the daemon 'korat service' picks them up live).");

            bool lostConnection = false;
            try
            {
                await using (connection)
                {
                    var emptyMap = new Dictionary<string, McpServerSpec>();
                    await using var bridge = new SessionBridge(connection, emptyMap,
                        readServers: connection.MemberDispatchEnabled
                            ? () => store.ReadPublisherServers(identity)
                            : null,
                        identity: publisherKey,
                        exitUnconfirmed: () => job?.KeepForUnconfirmedExit());
                    var host = new NodeServiceHost(connection, bridge, identity.NodeId);

                    List<GatewayToNodeMessage>? buffered = null;
                    try
                    {
                        buffered = new List<GatewayToNodeMessage>(
                            await host.PublishAllAsync(servers, connection.IncomingMessages, cts.Token));
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Failed to publish MCP servers: {ex.Message}");
                        // C1: treat publish failure as connection-loss for this iteration —
                        // do NOT return (which exits the method). The serve block below is
                        // guarded by `if (!lostConnection)` so we fall through to the
                        // bottom-of-loop backoff and reconnect.
                        lostConnection = true;
                    }

                    if (!lostConnection)
                    {
                        // H2: OnConnected only after publish succeeds — the connection is
                        // genuinely serving at this point. Moving it here prevents a
                        // connect-then-publish-fail hot-loop from wrongly resetting backoff.
                        backoff.OnConnected();

                        // C2: per-iteration linked CTS — cancels frame/heartbeat tasks on
                        // stream loss without touching the outer cts (so the loop reconnects).
                        using var iterCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

                        var frameTask = Task.Run(() =>
                            FrameDispatchLoopAsync(connection, bridge, identity, buffered!, iterCts.Token));
                        var heartbeatTask = Task.Run(() =>
                            HeartbeatLoopAsync(connection, iterCts.Token));
                        var signedInWith = cliCreds;
                        var renewalTask = Task.Run(() => SignInRenewal.RunAsync(connection, credStore, signedInWith,
                            Console.Error.WriteLine, iterCts.Token));

                        try
                        {
                            await Task.WhenAny(heartbeatTask, frameTask);
                        }
                        finally
                        {
                            // C2: cancel the loser task without cancelling the outer cts.
                            iterCts.Cancel();
                            try { await frameTask; } catch { /* swallow on shutdown */ }
                            try { await heartbeatTask; } catch { /* swallow on shutdown */ }
                            try { await renewalTask; } catch { /* swallow on shutdown */ }
                        }

                        if (cts.IsCancellationRequested)
                            break;

                        lostConnection = true;
                    }
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Connection lost: {ex.Message}");
                lostConnection = true;
            }

            if (!lostConnection || cts.IsCancellationRequested)
                break;

            credentialRejected = connection.CredentialRejected;
            var retryDelay = backoff.OnDisconnect();
            Console.Error.WriteLine(
                $"Disconnected from cloud — reconnecting in {retryDelay.TotalSeconds:F0}s");
            try { await Task.Delay(retryDelay, cts.Token); } catch (OperationCanceledException) { break; }
        }

        Console.WriteLine("Publisher runtime stopped.");
    }

    /// <summary>
    /// The key this computer signs encrypted sessions with. Null after a message to the user:
    /// starting with another key would look like an attack to every connector.
    /// </summary>
    internal static E2ePublisherIdentity? LoadPublisherKey(string prefix)
    {
        try
        {
            var key = PublisherIdentityStore.LoadOrCreate();
            Console.WriteLine($"{prefix}Publisher key: {key.Fingerprint}");
            return key;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(prefix + ex.Message);
            Environment.ExitCode = 1;
            return null;
        }
    }

    private static async Task HeartbeatLoopAsync(NodeGatewayConnection connection, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, ct);
                await connection.SendHeartbeatAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (GatewayDisconnectedException ex)
            {
                Console.Error.WriteLine($"Lost connection to cloud gateway: {ex.Message}");
                return; // triggers reconnect via Task.WhenAny → iterCts.Cancel()
            }
            catch (RpcException ex)
            {
                Console.Error.WriteLine($"Lost connection to cloud gateway: {ex.Status.Detail}");
                return;
            }
        }
    }

    private static async Task FrameDispatchLoopAsync(
        NodeGatewayConnection connection,
        SessionBridge bridge,
        LocalIdentity identity,
        IReadOnlyList<GatewayToNodeMessage> bufferedMessages,
        CancellationToken ct)
    {
        try
        {
            foreach (var msg in bufferedMessages)
                await DispatchMessageAsync(bridge, identity, msg, ct);

            await foreach (var msg in connection.IncomingMessages.ReadAllAsync(ct))
                await DispatchMessageAsync(bridge, identity, msg, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* shutdown */ }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Frame dispatch failed errorType={ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static Task DispatchMessageAsync(
        SessionBridge bridge,
        LocalIdentity identity,
        GatewayToNodeMessage msg,
        CancellationToken ct)
    {
        try
        {
            Dispatch(bridge, identity, msg, ct);
        }
        catch (Exception ex)
        {
            // Every session shares this loop, so one message must not end it.
            Console.Error.WriteLine(
                $"Could not handle {msg.PayloadCase} errorType={ex.GetType().Name}: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    // Runs on the dispatch loop: hand work over, never wait for it here.
    private static void Dispatch(
        SessionBridge bridge,
        LocalIdentity identity,
        GatewayToNodeMessage msg,
        CancellationToken ct)
    {
        switch (msg.PayloadCase)
        {
            case GatewayToNodeMessage.PayloadOneofCase.MemberDispatchOffer:
                _ = bridge.HandleMemberOffer(msg.MemberDispatchOffer, ct);
                break;
            case GatewayToNodeMessage.PayloadOneofCase.MemberDispatchDecision:
                bridge.HandleMemberDecision(msg.MemberDispatchDecision);
                break;
            case GatewayToNodeMessage.PayloadOneofCase.MemberLeaseDecision:
                bridge.HandleMemberLeaseDecision(msg.MemberLeaseDecision);
                break;
            case GatewayToNodeMessage.PayloadOneofCase.Frame:
                // 031: pass enc + meta + sequenceNumber so the bridge can decrypt E2E frames.
                _ = bridge.OnFrameReceivedAsync(
                    msg.Frame.SessionId,
                    msg.Frame.McpServerId,
                    msg.Frame.Ciphertext.Memory,
                    msg.Frame.Enc,
                    msg.Frame.Meta,
                    msg.Frame.SequenceNumber,
                    ct);
                break;
            // 031: E2E handshake offer forwarded from the cloud to the publisher.
            // BLOCKING-1 fix: HandleE2eKeyOfferAsync internally awaits E2eKeyConfirm
            // (up to 10 s) which arrives on this same IncomingMessages channel.
            // Awaiting it inline would park the dispatch loop and prevent delivery of
            // E2EKeyConfirm → deadlock. Task.Run keeps the loop free to consume and
            // deliver the confirm.
            case GatewayToNodeMessage.PayloadOneofCase.E2EKeyOffer:
            {
                var offerMsg = msg.E2EKeyOffer;
                var capturedIdentity = identity;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await bridge.HandleE2eKeyOfferAsync(
                            offerMsg,
                            agentClientId: offerMsg.AgentClientId,
                            publisherNodeId: capturedIdentity.NodeId,
                            ct);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(
                            $"[e2e] HandleE2eKeyOfferAsync faulted session={offerMsg.SessionId}: {ex.Message}");
                    }
                });
                break;
            }
            // 031: E2E confirm forwarded from the cloud to the publisher.
            case GatewayToNodeMessage.PayloadOneofCase.E2EKeyConfirm:
                bridge.HandleE2eKeyConfirm(msg.E2EKeyConfirm);
                break;
            case GatewayToNodeMessage.PayloadOneofCase.CloseSession:
                _ = bridge.CloseSessionAsync(msg.CloseSession.SessionId);
                break;
            // PublishMcpServerAck may arrive after initial publish; ignore here.
            case GatewayToNodeMessage.PayloadOneofCase.PublishMcpServerAck:
                break;
        }
    }
}
