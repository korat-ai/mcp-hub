using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cli.Commands;
using Korat.Domain.Persistence;
using Korat.Protocol;
using Korat.Relay.V1;

namespace Korat.Cli.Mcp;

/// <summary>
/// Lazily spawns one <see cref="McpServerProcess"/> per relay session and wires
/// frame↔stdio in both directions.
///
/// Multi-server routing: the cloud stamps the first inbound frame for each session
/// with <c>RelayFrame.mcp_server_id</c>. The bridge uses this to pick the matching
/// <see cref="McpServerSpec"/> from the routing map, then caches the resolved spec
/// for the session so subsequent frames (which may have an empty <c>mcp_server_id</c>)
/// are dispatched correctly.
///
/// The routing map is updated live (add/remove) via <see cref="UpdateRoutingMap"/>
/// without tearing down sessions for unchanged servers.
///
/// 031: Publisher-side E2E. When the cloud forwards an E2eKeyOffer for a session,
/// <see cref="HandleE2eKeyOfferAsync"/> performs the publisher-side ECDH handshake:
/// sends E2eKeyAnswer, waits for E2eKeyConfirm (arrives as a GatewayToNodeMessage),
/// then installs a per-session cipher. Outgoing frames are encrypted; incoming
/// E2E frames are decrypted before forwarding to the subprocess stdin.
///
/// Direction notes:
///   - <see cref="OnFrameReceivedAsync"/> is called for every inbound Frame on the
///     gateway stream. On first frame for a given session_id, the bridge resolves
///     the target spec, spawns the subprocess, and starts one pump per direction.
///   - Outbound frames carry server-to-client direction and an incrementing sequence
///     per session.
///
/// One dispatch loop feeds every session, so nothing it calls here may wait for a subprocess:
/// a server that hangs, dies or cannot start costs its own session and no other.
/// </summary>
internal sealed partial class SessionBridge : IAsyncDisposable
{
    private readonly ISessionBridgeGateway _gateway;

    // Routing map: mcp_server_id → spec. Replaced atomically on reconcile.
    private volatile IReadOnlyDictionary<string, McpServerSpec> _routingMap;

    // RelaySession cache: session_id → resolved spec (set on first frame, used for subsequent
    // frames that may arrive with empty mcp_server_id).
    private readonly ConcurrentDictionary<string, McpServerSpec> _sessionSpecs = new();

    // ARCH-HIGH-4: hold Lazy<SessionContext> so the factory function is invoked at most
    // once per session, even when multiple frames for the same session_id arrive
    // concurrently and race on GetOrAdd.
    private readonly ConcurrentDictionary<string, Lazy<SessionContext>> _sessions = new();

    // 031: per-session E2E ciphers on the publisher side.
    // Installed after the three-way handshake completes.
    private readonly ConcurrentDictionary<string, E2eSessionCipher> _e2eCiphers = new();

    // 031: pending E2eKeyConfirm data: session_id → record holding the pre-computed cipher
    // and expected agent tag so HandleE2eKeyConfirm (which runs INLINE on the dispatch loop)
    // can install the cipher synchronously before the next frame is dispatched.
    // MAJOR-1 fix: cipher installation must happen on the dispatch loop to close the
    // confirm-to-cipher-install race window (detached Task.Run was too late).
    private sealed record E2ePendingConfirm(
        E2eSessionCipher Cipher,
        byte[] ExpectedAgentTag,
        TaskCompletionSource ConfirmSignal);

    private readonly ConcurrentDictionary<string, E2ePendingConfirm> _e2eConfirmPending = new();

    // What one session may queue for a server that is not reading its stdin. Room for two
    // messages of the largest size the cloud relays; the overhead bounds a flood of tiny ones.
    private const long MaxQueuedInputBytes = 34 * 1024 * 1024;
    private const int QueuedFrameOverhead = 256;

    // How long a closing session waits for the server to read what arrived before the close.
    private static readonly TimeSpan InputDrainTimeout = TimeSpan.FromSeconds(3);

    // Ordinary sessions that are still ending. Guarded by _memberGate.
    private readonly HashSet<Task> _ending = new();

    private volatile bool _disposed;
    private Task? _disposeTask;

    // Signs the handshake, so that a connector can tell this runtime from a relay in between.
    private readonly E2ePublisherIdentity? _identity;

    // Sessions whose consumer asked for encryption. They never carry plaintext, also when the
    // handshake fails: otherwise a relay could drop one message of it and continue in the open.
    private readonly ConcurrentDictionary<string, byte> _encryptedSessions = new();

    public SessionBridge(ISessionBridgeGateway gateway, IReadOnlyDictionary<string, McpServerSpec> routingMap,
        Func<McpServerSpec, IMcpServerProcess>? launch = null, TimeProvider? clock = null,
        Func<IReadOnlyList<LocalMcpServer>>? readServers = null, E2ePublisherIdentity? identity = null,
        Action? exitUnconfirmed = null)
    {
        _reportUnconfirmedExit = exitUnconfirmed;
        _identity = identity;
        _gateway = gateway;
        _routingMap = new Dictionary<string, McpServerSpec>(routingMap);
        _launch = launch;
        _clock = clock ?? TimeProvider.System;
        _readServers = readServers;
    }

    /// <summary>
    /// Backward-compat constructor for single-server use (e.g. <c>korat up --serve</c>).
    /// </summary>
    public SessionBridge(ISessionBridgeGateway gateway, McpServerSpec spec)
        : this(gateway, new Dictionary<string, McpServerSpec> { [spec.DisplayName] = spec })
    {
    }

    /// <summary>Total number of live subprocess-backed sessions.</summary>
    public int ActiveSessionCount
    {
        get { lock (_memberGate) return _sessions.Count + _members.Values.Count(m => m.Context != null); }
    }

    /// <summary>
    /// Ordinary sessions retain their cached spec. A removed or replaced member
    /// launch binding is terminal, including while a dispatch decision is pending.
    /// So is a plaintext session of a server that has become encrypted-only.
    /// </summary>
    public void UpdateRoutingMap(IReadOnlyDictionary<string, McpServerSpec> newMap)
    {
        List<string> inTheOpen;
        lock (_memberGate)
        {
            _routingMap = new Dictionary<string, McpServerSpec>(newMap);
            foreach (var (id, member) in _members.ToArray())
                if (!IsCurrentRoute(member.Spec))
                    EndMemberLocked(id);

            var encryptedOnly = newMap.Values.Where(s => s.EncryptedOnly).Select(s => s.DisplayName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            inTheOpen = [.. _sessionSpecs
                .Where(s => encryptedOnly.Contains(s.Value.DisplayName) && !_encryptedSessions.ContainsKey(s.Key))
                .Select(s => s.Key)];
        }
        foreach (var id in inTheOpen)
            Refuse(id, "encryption-required");
    }

    // ── 031: E2E publisher-side handshake ────────────────────────────────────────────────────────

    /// <summary>
    /// 031: Called (via a detached Task.Run) when the cloud forwards an E2eKeyOffer for a
    /// session that this publisher owns. Performs the publisher-side ECDH key derivation and
    /// stashes the pre-computed cipher + expected agent tag into <c>_e2eConfirmPending</c>.
    /// The cipher is NOT installed here — installation happens synchronously in
    /// <see cref="HandleE2eKeyConfirm"/> which runs inline on the dispatch loop.
    ///
    /// <para>MAJOR-1 fix: the prior design installed the cipher inside this detached task
    /// (after awaiting the confirm TCS). A frame dispatched immediately after the confirm
    /// arrived on the loop could race the pool continuation and see <c>cipher==null</c> →
    /// fail-closed → session killed. By splitting responsibilities — derivation here, install
    /// there — the install is guaranteed to happen before any subsequent frame is dispatched.</para>
    ///
    /// <para>Trust model: passive cloud cannot derive K_payload. Active cloud (key-swap MITM)
    /// is a DOCUMENTED RESIDUAL; confirm tags bind the transcript but a key-swapping relay
    /// produces consistent forged tags. See CRYPTO.md §2.</para>
    ///
    /// <para>Threading: called from a detached Task.Run (NOT from the dispatch loop directly).
    /// The dispatch loop fires this off and immediately returns to consuming IncomingMessages,
    /// so E2eKeyConfirm can arrive on the same channel and be delivered inline without
    /// deadlock. <c>_e2eConfirmPending</c> reads/writes are safe via ConcurrentDictionary;
    /// only one offer per session in normal operation so the write path has no contention.</para>
    /// </summary>
    public async Task HandleE2eKeyOfferAsync(
        E2eKeyOffer offer,
        string? agentClientId,
        string publisherNodeId,
        CancellationToken ct)
    {
        if (_disposed) return;
        var sessionId = offer.SessionId;

        if (offer.Version != 1 || offer.Curve != "p256")
        {
            Console.Error.WriteLine(
                $"[e2e] Unsupported key offer for session {sessionId} (version {offer.Version}, curve '{offer.Curve}').");
            Refuse(sessionId, "unsupported-key-offer");
            return;
        }

        McpServerSpec? spec;
        lock (_memberGate)
        {
            if (_disposed || _closed.Contains(sessionId) || _members.ContainsKey(sessionId)) return;
            if (_encryptedSessions.ContainsKey(sessionId))
            {
                Console.Error.WriteLine(
                    $"[e2e] Duplicate E2eKeyOffer for session {sessionId} — ignoring.");
                return;
            }
            // The server is settled here and signed below. The relay names a server in every frame
            // too, and could otherwise start a different one than the consumer was told about.
            if (!_sessions.ContainsKey(sessionId)
                && (_sessionSpecs.TryGetValue(sessionId, out spec) || _routingMap.TryGetValue(offer.McpServerId, out spec)))
            {
                _sessionSpecs[sessionId] = spec;
                _encryptedSessions[sessionId] = 0;
            }
            else spec = null;
        }
        if (spec is null)
        {
            Console.Error.WriteLine($"[e2e] Key offer for session {sessionId} names no server that can start — refusing.");
            Refuse(sessionId, "unexpected-key-offer");
            return;
        }

        var agentSpki = offer.PubKey.ToByteArray();
        var salt      = offer.Salt.ToByteArray();

        byte[] kPayloadFinal;
        byte[] publisherTagFinal;
        byte[] expectedAgentTag;
        byte[] publisherSpki;

        using var handshake = E2eHandshake.CreateEphemeral();
        publisherSpki = handshake.ExportSpki();

        var transcriptHash = E2eHandshake.BuildTranscriptHash(
            sessionId, agentClientId ?? string.Empty, publisherNodeId,
            salt, agentSpki, publisherSpki);

        try
        {
            // Compute both confirm tags AND extract KPayload inside a single using block
            // so K_conf is still valid for both confirm computations.
            using var keys = handshake.Derive(agentSpki, salt, transcriptHash);
            publisherTagFinal = E2eHandshake.ComputeConfirm(
                keys.KConf, E2eHandshake.PublisherConfirmLabel, transcriptHash);
            expectedAgentTag = E2eHandshake.ComputeConfirm(
                keys.KConf, E2eHandshake.AgentConfirmLabel, transcriptHash);
            kPayloadFinal = (byte[])keys.KPayload.Clone();
            // keys.Dispose() zeroes KConf + original KPayload here.
        }
        catch (CryptographicException ex)
        {
            Console.Error.WriteLine(
                $"[e2e] ECDH derivation failed for session {sessionId}: {ex.Message}");
            Refuse(sessionId, "encryption-failed");
            return;
        }

        // Build the cipher NOW (while kPayload is in scope) so the dispatch-loop
        // HandleE2eKeyConfirm can install it without touching raw key material.
        var cipher = new E2eSessionCipher(kPayloadFinal, sessionId);
        CryptographicOperations.ZeroMemory(kPayloadFinal);

        // ConfirmSignal: HandleE2eKeyConfirm (inline on the dispatch loop) signals this
        // when it has verified the agent tag and installed (or rejected) the cipher.
        // We wait here only to honour the timeout and log the outcome; the critical
        // cipher installation has already happened synchronously on the loop by then.
        var confirmSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = new E2ePendingConfirm(cipher, expectedAgentTag, confirmSignal);
        lock (_memberGate)
        {
            if (_disposed || _closed.Contains(sessionId) || _members.ContainsKey(sessionId) ||
                !_e2eConfirmPending.TryAdd(sessionId, pending))
            {
                cipher.Dispose();
                return;
            }
        }

        // Send the answer.
        try
        {
            var answer = new E2eKeyAnswer
            {
                SessionId = sessionId,
                Version = 1,
                Curve = "p256",
                PubKey = ByteString.CopyFrom(publisherSpki),
                ConfirmTag = ByteString.CopyFrom(publisherTagFinal),
            };
            if (_identity is not null)
            {
                answer.ServerName = spec.DisplayName;
                answer.IdentityKey = ByteString.CopyFrom(_identity.PublicKey);
                answer.IdentitySignature = ByteString.CopyFrom(_identity.Sign(transcriptHash, spec.DisplayName));
            }
            await _gateway.SendE2eKeyAnswerAsync(answer, ct);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[e2e] Failed to send E2eKeyAnswer for session {sessionId}: {ex.Message}");
            Refuse(sessionId, "encryption-failed");
            return;
        }

        // Wait for HandleE2eKeyConfirm to signal completion (up to 10 seconds).
        // The signal fires after the cipher has already been installed (or rejected)
        // synchronously on the dispatch loop — we are just waiting for the outcome log.
        using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        confirmCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await confirmSignal.Task.WaitAsync(confirmCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Closing the session cancels the signal as well; then there is nothing left to do.
            if (!_e2eConfirmPending.ContainsKey(sessionId)) return;
            Console.Error.WriteLine(
                $"[e2e] Timed out waiting for E2eKeyConfirm for session {sessionId} — closing session.");
            Refuse(sessionId, "encryption-timeout");
        }
    }

    /// <summary>
    /// 031: Called INLINE on the dispatch loop when the cloud delivers an E2eKeyConfirm
    /// from the agent. Verifies the agent confirm tag (constant-time) and, on success,
    /// installs the pre-built cipher synchronously before returning.
    ///
    /// <para>MAJOR-1 fix: installation happens HERE (on the dispatch loop), not in the
    /// detached <see cref="HandleE2eKeyOfferAsync"/> continuation. Any frame dispatched
    /// immediately after this call sees the installed cipher.</para>
    ///
    /// <para>MINOR-1 fix: uses <c>TrySetResult</c> to avoid an exception if a second
    /// completer races (e.g. timeout + late confirm).</para>
    /// </summary>
    public void HandleE2eKeyConfirm(E2eKeyConfirm confirm)
    {
        var sessionId = confirm.SessionId;
        if (!_e2eConfirmPending.TryRemove(sessionId, out var pending))
        {
            Console.Error.WriteLine(
                $"[e2e] Unexpected E2eKeyConfirm for session {sessionId} — no pending handshake.");
            return;
        }

        var agentTag = confirm.ConfirmTag.ToByteArray();

        // Verify agent confirm tag (constant-time) synchronously on the dispatch loop.
        if (!CryptographicOperations.FixedTimeEquals(agentTag, pending.ExpectedAgentTag))
        {
            pending.Cipher.Dispose();
            Console.Error.WriteLine(
                $"[e2e] Agent confirm tag FAILED for session {sessionId} — closing session.");
            pending.ConfirmSignal.TrySetResult();
            Refuse(sessionId, "encryption-failed");
            return;
        }

        // Install the cipher synchronously — the next frame on this loop will see it.
        _e2eCiphers[sessionId] = pending.Cipher;
        Korat.Cli.Gateway.E2eConsole.Detail($"session {sessionId} is E2E-encrypted (publisher side)");

        // Signal the detached HandleE2eKeyOfferAsync that we're done (for timeout accounting).
        pending.ConfirmSignal.TrySetResult();
    }

    // ── Frame dispatch ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Queues one inbound frame for the matching subprocess's stdin. Lazily spawns
    /// the subprocess on first frame for a previously-unseen session_id.
    ///
    /// On the FIRST frame for a session, <paramref name="mcpServerId"/> must be
    /// non-empty (stamped by the cloud) so the bridge can resolve the target spec.
    /// Subsequent frames for the same session may have an empty <paramref name="mcpServerId"/>;
    /// the cached spec is used instead.
    ///
    /// If the mcp_server_id is unknown (not in the routing map), the session is logged
    /// and dropped gracefully.
    ///
    /// 031: if the frame has enc==1 and a cipher is installed for this session, decrypt
    /// before forwarding to stdin.
    ///
    /// The returned task is complete once the frame is queued. A server that reads slowly must
    /// not hold up the dispatch loop, which also carries every other session.
    /// </summary>
    public Task OnFrameReceivedAsync(
        string sessionId,
        string mcpServerId,
        ReadOnlyMemory<byte> bytes,
        uint enc,
        FrameMetadata? meta,
        ulong sequenceNumber,
        CancellationToken cancellationToken)
    {
        if (_disposed || cancellationToken.IsCancellationRequested) return Task.CompletedTask;

        McpServerSpec capturedSpec;
        lock (_memberGate)
        {
            // A member session can never enter the ordinary lazy-launch path.
            if (_disposed || _closed.Contains(sessionId) || _members.ContainsKey(sessionId)) return Task.CompletedTask;
            if (!_sessionSpecs.TryGetValue(sessionId, out var spec))
            {
                if (string.IsNullOrEmpty(mcpServerId) || !_routingMap.TryGetValue(mcpServerId, out spec))
                {
                    Console.Error.WriteLine(
                        $"[bridge] session={sessionId} unknown mcp_server_id='{mcpServerId}' — dropping session.");
                    return Task.CompletedTask;
                }
                _sessionSpecs[sessionId] = spec;
            }
            capturedSpec = spec;
        }

        // cli-m4: validate enc/cipher BEFORE materializing the subprocess.
        // A forged/mismatched frame must NOT spawn a subprocess before being rejected.
        // BLOCKING-2 fix: fail-closed on enc/cipher mismatch — never forward raw bytes when
        // the enc indicator and installed cipher disagree (injection/downgrade prevention).
        ReadOnlyMemory<byte> plaintext;
        _e2eCiphers.TryGetValue(sessionId, out var cipher);

        if (enc == 1 && cipher is not null)
        {
            // Expected path: E2E established, frame is encrypted.
            try
            {
                var metaBytes = meta?.ToByteArray() ?? Array.Empty<byte>();
                var decrypted = cipher.Open(
                    bytes.Span,
                    E2eSessionCipher.DirClientToServer,
                    sequenceNumber,
                    metaBytes);
                plaintext = decrypted;
            }
            catch (CryptographicException ex)
            {
                Console.Error.WriteLine(
                    $"[e2e] AEAD decryption failed session={sessionId}: {ex.Message} — closing session.");
                Refuse(sessionId, "encryption-failed");
                return Task.CompletedTask;
            }
        }
        else if (enc == 0 && cipher is null && capturedSpec.EncryptedOnly)
        {
            Console.Error.WriteLine(
                $"[e2e] session={sessionId} is not encrypted, but '{capturedSpec.DisplayName}' accepts only encrypted sessions — refusing.");
            Refuse(sessionId, "encryption-required");
            return Task.CompletedTask;
        }
        else if (enc == 0 && cipher is null && !_encryptedSessions.ContainsKey(sessionId))
        {
            // Plaintext path — the consumer never asked for encryption.
            plaintext = bytes;
        }
        else
        {
            // Any mismatch: enc==1 but no cipher installed (injection attempt on non-E2E session),
            // enc==0 but cipher installed (downgrade/injection on established E2E session),
            // or unexpected enc value. Fail closed without spawning any subprocess.
            Console.Error.WriteLine(
                $"[e2e] enc/cipher mismatch session={sessionId} enc={enc} cipher={cipher is not null} — closing session (fail-closed).");
            Refuse(sessionId, "encryption-mismatch");
            return Task.CompletedTask;
        }

        // Now that the frame is validated (and decrypted if needed), materialize the session.
        // Lazy<T> with ExecutionAndPublication makes the factory idempotent under
        // concurrent calls — at most one McpServerProcess is spawned per session_id
        // even if multiple frames arrive in parallel for a previously-unseen session.
        Lazy<SessionContext> lazy;
        lock (_memberGate)
        {
            // The session's own pumps close it from other threads. Reopening it here would
            // start a second subprocess that nothing ever closes.
            if (_disposed || !_sessionSpecs.ContainsKey(sessionId)) return Task.CompletedTask;
            lazy = _sessions.GetOrAdd(
                sessionId,
                id => new Lazy<SessionContext>(() => CreateSession(id, capturedSpec), LazyThreadSafetyMode.ExecutionAndPublication));
        }

        SessionContext ctx;
        try
        {
            ctx = lazy.Value;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[bridge] session={sessionId} could not start MCP server '{capturedSpec.DisplayName}': {ex.Message} — closing session.");
            _ = CloseSessionAsync(sessionId);
            return Task.CompletedTask;
        }

        if (!ctx.TryQueueInput(plaintext) && !ctx.Closing)
        {
            Console.Error.WriteLine(
                $"[bridge] session={sessionId} MCP server '{capturedSpec.DisplayName}' is not reading its input — closing session.");
            _ = CloseSessionAsync(sessionId);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Backward-compat overload: no E2E metadata (plaintext frames).
    /// </summary>
    public async Task OnFrameReceivedAsync(
        string sessionId,
        string mcpServerId,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        await OnFrameReceivedAsync(sessionId, mcpServerId, bytes, 0, null, 0, cancellationToken);
    }

    /// <summary>
    /// Backward-compat overload for single-server callers that don't supply mcp_server_id.
    /// Uses the first (and only) entry in the routing map.
    /// </summary>
    public Task OnFrameReceivedAsync(
        string sessionId,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        // For single-server usage the routing map has exactly one entry; use its key.
        var firstKey = _routingMap.Keys.FirstOrDefault() ?? string.Empty;
        return OnFrameReceivedAsync(sessionId, firstKey, bytes, 0, null, 0, cancellationToken);
    }

    private SessionContext CreateSession(string sessionId, McpServerSpec spec)
    {
        Console.WriteLine(
            $"[bridge] spawning MCP server '{spec.DisplayName}' for session {sessionId}");

        var process = _launch is null
            ? new McpServerProcess(spec.LaunchCommand, spec.LaunchArguments)
            : _launch(spec);
        var ctx = new SessionContext(sessionId, process);
        ctx.InputTask = Task.Run(() => FrameToStdinPumpAsync(ctx));
        ctx.PumpTask = Task.Run(() => StdoutToFramePumpAsync(ctx));
        return ctx;
    }

    private async Task FrameToStdinPumpAsync(SessionContext ctx)
    {
        try
        {
            await foreach (var frame in ctx.Input.Reader.ReadAllAsync())
            {
                await ctx.Process.WriteStdinAsync(frame, CancellationToken.None);
                ctx.InputWritten(frame);
            }
        }
        catch (Exception ex)
        {
            // Ending a session closes stdin under a write that may still be waiting.
            if (ctx.Closing) return;
            Console.Error.WriteLine(
                $"[bridge] session={ctx.SessionId} stdin write failed errorType={ex.GetType().Name}");
            _ = CloseSessionAsync(ctx.SessionId);
        }
    }

    private async Task StdoutToFramePumpAsync(SessionContext ctx)
    {
        try
        {
            await foreach (var chunk in ctx.Process.StdoutChunks.ReadAllAsync())
            {
                // 031: encrypt if E2E is established for this session.
                // Use the out-seqUsed overload so the wire SequenceNumber matches
                // the cipher's internal counter (starting at 0) rather than the
                // independent ctx.NextSequence (which starts at 1 after the first
                // increment and would cause a nonce mismatch on the receiver).
                var encrypted = _e2eCiphers.TryGetValue(ctx.SessionId, out var cipher);
                // Ending a session drops its cipher. Checked after the lookup, so late output
                // of an encrypted session is discarded and never leaves as plaintext.
                if (ctx.Closing) continue;
                if (encrypted)
                {
                    var meta = FrameMetadataFactory.FromPlaintext(
                        chunk.AsSpan(), E2eSessionCipher.DirectionServerToClient, (ulong)chunk.Length);
                    var metaBytes = meta.ToByteArray();
                    var wire = cipher!.Seal(
                        chunk.AsSpan(),
                        E2eSessionCipher.DirServerToClient,
                        metaBytes,
                        out var seqUsed);
                    await _gateway.SendE2eFrameAsync(
                        sessionId: ctx.SessionId,
                        wirePayload: wire,
                        sequenceNumber: seqUsed,
                        direction: E2eSessionCipher.DirectionServerToClient,
                        meta: meta,
                        cancellationToken: CancellationToken.None);
                }
                else
                {
                    ctx.NextSequence++;
                    await _gateway.SendFrameAsync(
                        sessionId: ctx.SessionId,
                        ciphertext: chunk,
                        sequenceNumber: ctx.NextSequence,
                        direction: "server_to_client",
                        cancellationToken: CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            if (ctx.Closing) return;
            Console.Error.WriteLine(
                $"[bridge] session={ctx.SessionId} stdout pump terminated errorType={ex.GetType().Name}");
        }

        if (ctx.Closing) return;
        // Nothing can answer this session any more. Say so, or the consumer waits for a reply
        // until its own timeout.
        Console.Error.WriteLine($"[bridge] session={ctx.SessionId} MCP server stopped — closing session.");
        _ = CloseSessionAsync(ctx.SessionId);
    }

    /// <summary>
    /// Ends a session and returns without waiting for its subprocess, so the dispatch loop can
    /// call it. The returned task completes when the subprocess is gone and never faults;
    /// <see cref="ShutdownAllAsync"/> waits for every session that is still ending.
    /// </summary>
    public Task CloseSessionAsync(string sessionId)
    {
        var ending = Task.CompletedTask;
        lock (_memberGate)
        {
            if (_members.ContainsKey(sessionId))
            {
                EndMemberLocked(sessionId);
                return Task.CompletedTask;
            }
            RememberClosed(sessionId);
            _sessionSpecs.TryRemove(sessionId, out _);
            // CLI-MINOR-1: only the call that removed the session entry tells the cloud. A
            // redundant SendCloseSessionAsync on an already-removed (or never-existed) session
            // wastes a round-trip and can confuse the cloud reaper.
            if (_sessions.TryRemove(sessionId, out var lazy))
            {
                if (lazy.IsValueCreated) lazy.Value.StopInput();
                ending = Task.Run(() => EndSessionAsync(sessionId, lazy));
                _ending.RemoveWhere(t => t.IsCompleted);
                _ending.Add(ending);
            }
        }
        // MAJOR-1: pending record holds a pre-built cipher; cancel the signal so the
        // detached HandleE2eKeyOfferAsync unblocks, and dispose the unused cipher.
        if (_e2eConfirmPending.TryRemove(sessionId, out var pending))
        {
            pending.ConfirmSignal.TrySetCanceled();
            pending.Cipher.Dispose();
        }
        if (_e2eCiphers.TryRemove(sessionId, out var cipher))
            cipher.Dispose();
        _encryptedSessions.TryRemove(sessionId, out _);
        return ending;
    }

    /// <summary>
    /// Ends a session that must not continue and tells the consumer why. Closing alone reports
    /// only sessions that have a subprocess, and a refused one usually has none yet.
    /// </summary>
    private void Refuse(string sessionId, string reason)
    {
        var started = _sessions.ContainsKey(sessionId);
        _ = CloseSessionAsync(sessionId);
        if (!started) _ = NotifyClosedAsync(sessionId, reason);
    }

    private async Task EndSessionAsync(string sessionId, Lazy<SessionContext> lazy)
    {
        // cli-m8: notify the cloud that we are closing this session so it can tear
        // down the cloud-side routing entry instead of waiting for the reaper.
        var notification = NotifyClosedAsync(sessionId, "publisher-initiated");
        SessionContext? ctx = null;
        // A server can exit so early that its launch has not returned yet: wait for it here.
        try { ctx = lazy.Value; }
        catch { /* it never started, so there is nothing to dispose */ }
        if (ctx is not null)
        {
            ctx.StopInput();
            // A request sent right before the close still reaches a server that is reading.
            await Task.WhenAny(ctx.InputTask, Task.Delay(InputDrainTimeout));
            try { await ctx.Process.DisposeAsync(); }
            catch { ExitUnconfirmed(); }
        }
        await notification;
    }

    private void ExitUnconfirmed()
    {
        _exitUnconfirmed = true;
        _reportUnconfirmedExit?.Invoke();
    }

    // Best effort and bounded: a send that cannot finish must not hold up local teardown.
    private async Task NotifyClosedAsync(string sessionId, string reason)
    {
        try
        {
            using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
            await _gateway.SendCloseSessionAsync(sessionId, reason, timeout.Token).WaitAsync(timeout.Token);
        }
        catch { /* best effort */ }
    }

    public async Task ShutdownAllAsync()
    {
        lock (_memberGate)
        {
            foreach (var id in _members.Keys.ToArray()) EndMemberLocked(id);
        }
        // Start independent cleanup even when a member is still launching.
        // A failed exit must not skip the other sessions or leak process details.
        foreach (var key in _sessions.Keys.ToArray())
            _ = CloseSessionAsync(key);

        Task[] closing;
        lock (_memberGate) closing = [.. _closing, .. _ending];
        await Task.WhenAll(closing);
        if (_exitUnconfirmed)
            throw new InvalidOperationException("Could not confirm local process shutdown.");
    }

    public ValueTask DisposeAsync()
    {
        lock (_memberGate)
        {
            _disposed = true;
            return new(_disposeTask ??= Task.Run(ShutdownAllAsync));
        }
    }

    private sealed class SessionContext(string sessionId, IMcpServerProcess process)
    {
        public string SessionId { get; } = sessionId;
        public IMcpServerProcess Process { get; } = process;
        public ulong NextSequence;
        public Task? PumpTask;

        // The rest serves ordinary sessions; a member session orders its own writes.
        private long _queuedInputBytes;
        private volatile bool _closing;

        public Channel<ReadOnlyMemory<byte>> Input { get; } = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
            new UnboundedChannelOptions { SingleReader = true });
        public Task InputTask { get; set; } = Task.CompletedTask;
        public bool Closing => _closing;

        public bool TryQueueInput(ReadOnlyMemory<byte> frame) =>
            Interlocked.Add(ref _queuedInputBytes, frame.Length + QueuedFrameOverhead) <= MaxQueuedInputBytes &&
            Input.Writer.TryWrite(frame);

        public void InputWritten(ReadOnlyMemory<byte> frame) =>
            Interlocked.Add(ref _queuedInputBytes, -(frame.Length + QueuedFrameOverhead));

        public void StopInput()
        {
            _closing = true;
            Input.Writer.TryComplete();
        }
    }
}
