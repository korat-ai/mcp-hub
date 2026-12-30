using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading.Channels; // Finding 16, M6
using System.Threading.RateLimiting; // Increment 2 (HTTP MCP OAuth), Task 5: per-server egress cap
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Mcp.Oauth; // Increment 2 (HTTP MCP OAuth), Task 5
using Korat.Cloud.Security.Envelope;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Orleans.Runtime;

namespace Korat.Cloud.Gateways;

/// <summary>
/// Increment 1 (HTTP MCP direct-to-Space): see IHttpMcpProxyGrain. Loads the McpServer's
/// RemoteUrl/AuthMode/AuthHeaderName/secret ciphertext once per activation (OnActivateAsync) —
/// the secret/auth identity IS shared across all of this server's consumers (spec §11 decision
/// 1), decrypts it via IEnvelopeCrypto (fail-closed on decrypt failure), and holds ONE
/// HttpMcpClient PER CONSUMER SESSION (Crux Finding 14) in `_consumers`.
///
/// One-way dispatch (Crux Finding 13): DispatchFrameAsync itself does almost no work — it
/// get-or-creates the consumer's FIFO channel + worker task (starting one on first use) and
/// synchronously enqueues the frame, extending this activation's lifetime past Orleans' idle-GC
/// window (DelayDeactivation plus a live-consumer grain timer) — then returns immediately. The actual upstream call + push runs on
/// that consumer's own long-lived worker task (Finding 16, M6 — see RunConsumerWorkerAsync),
/// never on this activation's Orleans turn, so one consumer's slow upstream call cannot block
/// Orleans from processing this grain's NEXT call (another consumer's DispatchFrameAsync,
/// CloseConsumerSessionAsync, or EvictAsync).
///
/// Finding 16, M6 — per-consumer FIFO replaces the pre-review SemaphoreSlim gate. The old design
/// detached EACH FRAME onto its own independent Task.Run, gated only by a SemaphoreSlim inside
/// BuildResponseAsync — SemaphoreSlim.WaitAsync continuations are not a documented FIFO queue, so
/// a consumer's "notifications/initialized" (sent first) could lose the race to the very next
/// frame ("tools/list") reaching the gate first. Now each ConsumerUpstream owns a Channel and
/// EXACTLY ONE worker task draining it in arrival order — DispatchFrameAsync's synchronous
/// enqueue (this activation processes its own calls one at a time, so enqueue order == arrival
/// order) is what makes ordering reliable, which Finding 16's B2 pass-through-initialize design
/// depends on. This also removes the SemaphoreSlim entirely — nothing left to dispose racily
/// (Crux Finding S6 is subsumed by this fix).
///
/// Finding 16, B2 — pass-through initialize. The consumer already speaks real MCP end-to-end
/// (BackendSession.cs:293-294 confirms its first two frames are always "initialize" then
/// "notifications/initialized"). BuildResponseAsync forwards the consumer's OWN "initialize"
/// request AS the upstream initialize (HttpMcpClient.InitializeAsync(HttpMcpMessage, ...)) —
/// never a second, protocol-violating one — and keeps a lazy own-initialize fallback
/// (InitializeWithOwnRequestAsync) ONLY for a consumer that skips the handshake entirely. A
/// request between "initialize" and "notifications/initialized" is rejected with a JSON-RPC
/// error; a notification (no "id") is forwarded upstream via SendNotificationAsync (which
/// tolerates the spec's own 202/empty-body response) and never gets a push back.
///
/// Response-path limits (Crux Finding 15; Finding 16 M3 — corrected ownership): the PER-MESSAGE
/// cap is enforced at the HTTP layer (HttpMcpClient's bounded read, incl. the SSE reader,
/// PayloadLimitPolicy.DefaultPerMessageBytes). The SESSION-hard-limit (250 MB) cap is now
/// GRAIN-OWNED — see ConsumerUpstream.BytesPushed and PushResponseWithGrainOwnedCapAsync — rather
/// than relying on SessionRoutingTable's `_payloadTrackers`, which only has an entry on a silo
/// that has already handled THIS session's OpenSession/GetRouteAsync; under 2-silo random Orleans
/// placement, this grain's activation silo routinely has neither, so a silo-side-only check would
/// silently not apply to roughly half of all sessions. SessionRoutingTable.PushHttpCloudResponseAsync
/// is still called for delivery + best-effort byte-accounting parity with stdio_node sessions.
///
/// DI note: SessionRoutingTable is injected directly (not IRelayBackplane) so the push goes
/// through the local-fast-path-then-backplane delivery every other frame in this codebase uses —
/// calling IRelayBackplane.PublishToConnectionAsync directly would silently no-op under
/// NullRelayBackplane (single-silo/no-NATS — the mode this repo's own test suite runs in).
/// </summary>
public sealed partial class HttpMcpProxyGrain(
    IMetadataRepository repository,
    IEnvelopeCrypto envelopeCrypto,
    IOutboundHttpClientFactory httpClientFactory,
    SessionRoutingTable routingTable,
    IGrainFactory grainFactory,
    ILogger<HttpMcpProxyGrain> logger,
    MemberToolStreams? toolStreams = null,
    IServiceScopeFactory? actionScopes = null) : Grain, IHttpMcpProxyGrain
{
    // Bound on a single upstream HTTP call (initialize or send). Generous, independently chosen —
    // NOT the old 30s figure, which was implicitly calibrated to Orleans' grain-call ceiling that
    // one-way dispatch removes (Crux Finding 15). This codebase's own hosted-agent tools commonly
    // run minutes; 5 minutes leaves headroom without letting a truly hung remote leak forever.
    private static readonly TimeSpan UpstreamCallTimeout = TimeSpan.FromMinutes(5);
    // Dispatch grace protects startup/in-flight POSTs. External GET I/O is not Orleans
    // activity: a KeepAlive grain timer preserves quiet sessions after this grace expires.
    private static readonly TimeSpan ActivationKeepAlive = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LastingNotificationStream = TimeSpan.FromSeconds(30);
    private const int QuickNotificationRetries = 3;
    // 1, 2, 4 seconds and so on, five minutes at most.
    private static TimeSpan NotificationPause(int failures) =>
        TimeSpan.FromSeconds(Math.Min(300, 1 << Math.Min(failures - 1, 9)));
    private IGrainTimer? _consumerKeepAliveTimer;

    private McpServer? _server;
    private string? _decryptedSecret;
    private readonly ConcurrentDictionary<string, ConsumerUpstream> _consumers = new();
    // Long-lived GETs have a separate budget so they cannot consume all POST permits.
    private readonly SemaphoreSlim _notificationStreams = new(32, 32);
    internal TimeProvider NotificationClock { get; init; } = TimeProvider.System;
    internal int AvailableNotificationSlots => _notificationStreams.CurrentCount;
    internal Task? NotificationCompletion(SessionId id) =>
        _consumers.TryGetValue(id.Value, out var consumer) && consumer.NotificationsStarted
            ? consumer.NotificationTask : null;

    // Capture while the exact worker is still attached. Removal from _consumers
    // says nothing about its lifetime, and a new worker may reuse the session ID.
    internal ConsumerExecution? ObserveExecution(SessionId sessionId, ConnectionId connectionId) =>
        _consumers.TryGetValue(sessionId.Value, out var consumer) && consumer.ConnectionId == connectionId
            ? consumer.Execution : null;

    internal sealed class ConsumerExecution(SessionId sessionId, ConnectionId connectionId, Task stopped)
    {
        public Guid ExecutionId { get; } = Guid.NewGuid();
        public SessionId SessionId { get; } = sessionId;
        public ConnectionId ConnectionId { get; } = connectionId;
        public Task Stopped { get; } = stopped;
    }

    // Increment 2 (HTTP MCP OAuth), Task 5.
    private McpOAuthTokenDocument? _oauthToken;
    private readonly object _refreshLock = new();
    private Task<bool>? _refreshTask;

    // Increment 2 egress cap (spec §"Abuse / egress protection", FOLLOWUPS #4): bounds the number
    // of concurrent in-flight CONSUMER-DRIVEN upstream MCP calls per server (across all of this
    // server's per-consumer workers). Token refresh calls do NOT acquire a permit (see
    // BuildResponseAsync — refresh happens INSIDE an already-acquired lease's retry path, never as
    // a second dispatched frame). One ConcurrencyLimiter (not a PartitionedRateLimiter) because
    // there is exactly one partition: "this grain activation."
    private const int EgressConcurrencyCeiling = 8;
    private const int EgressQueueLimit = 32;
    private readonly ConcurrencyLimiter _egressLimiter = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = EgressConcurrencyCeiling,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = EgressQueueLimit,
    });

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var serverId = new McpServerId(this.GetPrimaryKeyString());
        _server = await repository.GetMcpServerAsync(serverId, cancellationToken);
        if (_server is not null && _server.AuthMode is McpServerAuthModes.Bearer or McpServerAuthModes.Header)
        {
            var ciphertext = await repository.GetMcpServerSecretCiphertextAsync(serverId, cancellationToken);
            if (ciphertext is not null)
            {
                try
                {
                    _decryptedSecret = await envelopeCrypto.DecryptAsync(
                        _server.SpaceId, McpServerSecretCrypto.Aad(serverId), ciphertext, cancellationToken);
                }
                catch (Exception ex)
                {
                    // Fail-closed: leave _decryptedSecret null. BuildResponseAsync below refuses
                    // to call upstream without the required auth rather than falling back to
                    // unauthenticated.
                    logger.LogWarning(ex, "HttpMcpProxyGrain: secret decrypt failed serverId={ServerId}", serverId.Value);
                }
            }
        }
        else if (_server is not null && McpServerAuthModes.IsOAuth(_server.AuthMode))
        {
            // Increment 2 (HTTP MCP OAuth), Task 5: load the stored token document once per
            // activation, same fail-closed shape as the Bearer/Header branch above — a decrypt
            // failure leaves _oauthToken null, and BuildResponseAsync's oauth-missing-token guard
            // refuses to dial upstream unauthenticated.
            var ciphertext = await repository.GetMcpServerOAuthTokenCiphertextAsync(serverId, cancellationToken);
            if (ciphertext is not null)
            {
                try
                {
                    var json = await envelopeCrypto.DecryptAsync(
                        _server.SpaceId, McpServerSecretCrypto.OAuthAad(serverId), ciphertext, cancellationToken);
                    _oauthToken = McpOAuthTokenDocument.Deserialize(json);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "HttpMcpProxyGrain: oauth token decrypt failed serverId={ServerId}", serverId.Value);
                }
            }
        }
        await base.OnActivateAsync(cancellationToken);
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        _consumerKeepAliveTimer?.Dispose();
        _consumerKeepAliveTimer = null;
        foreach (var consumer in _consumers.Values) ShutdownConsumer(consumer);
        _consumers.Clear();
        // Workers drain cancellation off-turn; they still own their leases and client disposal.
        return base.OnDeactivateAsync(reason, cancellationToken);
    }

    public Task DispatchFrameAsync(byte[] frameBytes, ConnectionId consumerConnectionId, SessionId consumerSessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Crux Finding 13: keep this activation alive past the idle-GC window while this
        // consumer's worker task is in flight, then return immediately.
        DelayDeactivation(ActivationKeepAlive);

        EnqueueFrame(frameBytes, consumerConnectionId, consumerSessionId);
        _consumerKeepAliveTimer ??= this.RegisterGrainTimer(
            static (grain, _) => grain.MaintainConsumerLifetimeAsync(), this,
            new GrainTimerCreationOptions
            {
                DueTime = TimeSpan.Zero,
                Period = TimeSpan.FromSeconds(30),
                KeepAlive = true
            });
        return Task.CompletedTask;
    }

    internal void EnqueueFrame(byte[] frameBytes, ConnectionId consumerConnectionId, SessionId consumerSessionId)
    {
        // This runs on the grain turn, so the FIFO enqueue order is the frame arrival order.
        var consumer = _consumers.GetOrAdd(consumerSessionId.Value,
            _ => StartConsumer(consumerSessionId, consumerConnectionId));
        // A warm worker's check uses its original connection. Do not let another connection
        // borrow that worker or stop the legitimate consumer.
        if (consumer.ConnectionId != consumerConnectionId || consumer.Stopping) return;
        if (!consumer.Inbox.Writer.TryWrite(new(frameBytes, null)))
            logger.LogWarning("HttpMcpProxyGrain: consumer inbox closed, frame dropped serverId={ServerId} session={SessionId}",
                this.GetPrimaryKeyString(), consumerSessionId.Value);
    }

    public Task DispatchMemberToolAsync(byte[] frameBytes, ConnectionId consumerConnectionId, SessionId consumerSessionId,
        MemberToolDispatchStamp evidence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnqueueMemberTool(frameBytes, consumerConnectionId, consumerSessionId, evidence);
        return Task.CompletedTask;
    }

    public async Task DispatchRestrictedMemberToolAsync(byte[] frameBytes, ConnectionId consumerConnectionId,
        SessionId consumerSessionId, MemberActionDispatch dispatch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Copy before validating: the original request bytes and the selected action travel
        // together, including when a local caller still has a reference to its byte array.
        var bytes = frameBytes.ToArray();
        if (actionScopes is null || dispatch?.Evidence is not { } evidence ||
            !MemberActionOffer.Matches(dispatch, bytes, consumerConnectionId, consumerSessionId))
            throw new InvalidOperationException("The observed tool is unavailable.");

        var consumer = FindMemberToolWorker(consumerConnectionId, consumerSessionId, evidence);
        var remaining = dispatch.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("The observed tool is unavailable.");
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, consumer.Lifetime.Token);
        pending.CancelAfter(remaining);
        var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame = new QueuedFrame(bytes, evidence, dispatch, pending.Token, decision);
        pending.Token.ThrowIfCancellationRequested();
        if (!consumer.Inbox.Writer.TryWrite(frame)) throw new InvalidOperationException("The observed tool is unavailable.");

        // A returned Orleans call no longer receives caller cancellation. Keep it alive
        // through the start decision, but leave the remote reply with the detached worker.
        await decision.Task.WaitAsync(pending.Token);
        pending.Token.ThrowIfCancellationRequested();
    }

    internal void EnqueueMemberTool(byte[] frameBytes, ConnectionId connection, SessionId session, MemberToolDispatchStamp evidence)
    {
        var consumer = FindMemberToolWorker(connection, session, evidence);
        if (!consumer.Inbox.Writer.TryWrite(new(frameBytes, evidence)))
            throw new InvalidOperationException("The observed tool is unavailable.");
    }

    private ConsumerUpstream FindMemberToolWorker(ConnectionId connection, SessionId session, MemberToolDispatchStamp evidence)
    {
        // The observed worker already owns its keepalive. A missing or incompatible worker
        // declines the handoff so the sender can complete the original RPC locally.
        if (evidence?.Worker is null || evidence.SessionId != session.Value || evidence.ConnectionId != connection.Value ||
            !_consumers.TryGetValue(session.Value, out var consumer) || consumer.ConnectionId != connection ||
            !consumer.Employee || consumer.Execution.ExecutionId != evidence.Worker.ExecutionId || consumer.Stopping)
            throw new InvalidOperationException("The observed tool is unavailable.");
        return consumer;
    }

    private sealed record QueuedFrame(byte[] Bytes, MemberToolDispatchStamp? Evidence,
        MemberActionDispatch? Action = null, CancellationToken Cancellation = default,
        TaskCompletionSource? StartDecision = null)
    {
        // The handoff token stops receiving signals once the start decision returns.
        // The FIFO owns a separate signal until the response path has finished.
        internal CancellationToken WorkerCancellation { get; set; }
        internal bool ActionExpiredOrCancelled => Action is not null &&
            (Cancellation.IsCancellationRequested || WorkerCancellation.IsCancellationRequested ||
                DateTimeOffset.UtcNow >= Action.ExpiresAt);

        public byte[] Declined()
        {
            System.Text.Json.Nodes.JsonNode? id;
            try { id = HttpMcpMessage.Parse(Bytes).Id; }
            catch (Exception) { id = null; }
            return HttpMcpMessage.Error(id, -32000, "The observed tool is unavailable.").ToUtf8Bytes();
        }
    }

    private bool HasWitness(ConsumerUpstream consumer, MemberToolDispatchStamp evidence) =>
        consumer.Employee && Current(consumer) && consumer.Tools.Matches(evidence, consumer.Window);

    private Task MaintainConsumerLifetimeAsync()
    {
        // Runs on an Orleans turn. Detached workers can remove the last consumer after a
        // terminal GET/payload failure; stop their keep-alive within one timer period too.
        ReleaseConsumerKeepAliveIfEmpty();
        return Task.CompletedTask;
    }

    private void ReleaseConsumerKeepAliveIfEmpty()
    {
        if (_consumers.Values.Any(consumer => !consumer.Stopping)) return;
        _consumerKeepAliveTimer?.Dispose();
        _consumerKeepAliveTimer = null;
        DelayDeactivation(TimeSpan.Zero);
    }

    private ConsumerUpstream StartConsumer(SessionId consumerSessionId, ConnectionId consumerConnectionId)
    {
        var server = _server;
        var target = server is null ? null : HttpDispatchTarget.Capture(server);
        var authority = repository as IHttpDispatchAuthority;
        Task<HttpDispatchPermission?> ReadPermission(bool reserve, CancellationToken ct) =>
            authority is not null && target is not null
                ? authority.ReadHttpDispatchAsync(consumerSessionId, consumerConnectionId, target, reserve, ct)
                : Task.FromResult<HttpDispatchPermission?>(null);
        ConsumerUpstream? consumer = null;
        consumer = new ConsumerUpstream(
            new HttpMcpClient(httpClientFactory.CreateClient("mcp-http-cloud"), server?.RemoteUrl ?? string.Empty,
                async (notification, source, ofLoop, ct) =>
                {
                    var watch = toolStreams is not null && consumer!.Employee &&
                        notification.Method == "notifications/tools/list_changed";
                    var change = watch ? consumer!.Tools.ReceiveChange(source) : default;
                    var delivered = false;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        // Both a ping and an app request can return events over POST. The wire
                        // method still determines how a missed tool change is recorded above.
                        var kind = ofLoop ? OutputKind.LoopNotification : OutputKind.RequestNotification;
                        delivered = await PushResponseWithGrainOwnedCapAsync(consumerSessionId, consumer!,
                            notification.ToUtf8Bytes(), kind: kind) == PushOutcome.Delivered;
                    }
                    finally
                    {
                        if (watch && !delivered)
                        {
                            await toolStreams!.LostChangeAsync(consumerSessionId, consumerConnectionId,
                                change.Stream, change.Origin);
                        }
                    }
                },
                ct => CheckRequestAsync(consumer!, ct)),
            consumerConnectionId, consumerSessionId, ReadPermission, _toolWorkers);
        // Detached — runs independently of this grain's Orleans turn (Crux Finding 13); NOT
        // awaited here. Exactly one such task exists per consumer session for its whole lifetime.
        consumer.Execution = new(consumerSessionId, consumerConnectionId,
            Task.Run(() => RunConsumerWorkerAsync(consumerSessionId, consumer, target)));
        return consumer;
    }

    /// <summary>
    /// Finding 16, M6: the FIFO drain loop — exactly one of these runs per consumer session,
    /// processing that consumer's frames strictly in arrival order. Never throws unhandled (any
    /// exception from BuildResponseAsync is already caught internally; this loop additionally
    /// guards against a truly unexpected failure so the worker task itself never dies silently).
    ///
    /// Fable gate FIX 2 (T4 unhappy-path hardening, [BLOCKER]): a push failure is handled
    /// differently depending on WHY it failed — see <see cref="PushOutcome"/> and
    /// <see cref="PushResponseWithGrainOwnedCapAsync"/>. Only a <see cref="PushOutcome.CapExceeded"/>
    /// stops this worker (the session really is closing); a <see cref="PushOutcome.Undeliverable"/>
    /// is routine (NATS reconnect window, or a response over NATS max_payload — normal for
    /// http_cloud under 2-silo placement) and must NOT kill the pipeline, or every later frame for
    /// this consumer would silently pile into a channel nobody drains once this loop exits.
    /// </summary>
    private async Task RunConsumerWorkerAsync(SessionId consumerSessionId, ConsumerUpstream consumer,
        HttpDispatchTarget? target)
    {
        var store = repository as IMemberHttpExecutionStore;
        HttpExecutionReservation? reservation = null;
        QueuedFrame? admitting = null;
        try
        {
            await foreach (var frame in consumer.Inbox.Reader.ReadAllAsync(consumer.Lifetime.Token))
            {
                admitting = frame;
                if (consumer.Stopping) break;
                // The inbox cannot receive a frame until this execution has
                // its identity. Register before parsing or emitting even an
                // early error. A failed reservation must not generate output.
                if (reservation is null && store is not null)
                {
                    reservation = await RegisterExecutionAsync(store, consumer, target);
                    if (reservation is null || consumer.Stopping) break;
                    if (reservation.Binding is not null && !await CheckOpeningAsync(consumer)) break;
                    if (toolStreams is not null)
                        consumer.Tools.Bind(reservation, consumer.Execution, target?.ServerId.Value);
                }
                // Consume the attempt on this execution's single FIFO. Even
                // a publication stopped before the first byte must never
                // become a refusal on a newly installed local route.
                await using var current = frame.Action is { } action
                    ? consumer.Attempts.Begin(action, consumer.Lifetime.Token) : null;
                if (current is not null)
                {
                    if (current.Result != ActionAttempts.Decision.New)
                    {
                        if (current.Result == ActionAttempts.Decision.Full)
                            frame.StartDecision?.TrySetException(new InvalidOperationException(
                                "The observed tool is unavailable."));
                        else
                            frame.StartDecision?.TrySetResult();
                        admitting = null;
                        continue;
                    }
                    frame.WorkerCancellation = current.Token;
                }
                WorkerResponse? response = null;
                try
                {
                    response = await BuildResponseAsync(frame, consumer);
                }
                catch (OperationCanceledException) when (consumer.Lifetime.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception) when (frame.Evidence is not null)
                {
                    response = frame.Declined();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "HttpMcpProxyGrain: unhandled failure serverId={ServerId} session={SessionId}",
                        this.GetPrimaryKeyString(), consumerSessionId.Value);
                    response = HttpMcpMessage.Error(null, -32000, "Internal error.").ToUtf8Bytes();
                }
                finally
                {
                    // A started action released the handoff in the offer. An early refusal
                    // releases it here only if the worker can return a correlated reply.
                    if (response is not null && !consumer.Stopping)
                        frame.StartDecision?.TrySetResult();
                    else
                        frame.StartDecision?.TrySetCanceled();
                    admitting = null;
                }

                // A one-way notification has no reply, but the server can still end its session.
                var outcome = PushOutcome.Undeliverable;
                if (response is not null)
                {
                    try
                    {
                        outcome = await PushResponseWithGrainOwnedCapAsync(consumerSessionId, consumer, response, frame);
                        if (outcome == PushOutcome.WitnessChanged)
                            outcome = await PushResponseWithGrainOwnedCapAsync(consumerSessionId, consumer,
                                new WorkerResponse(frame.Declined(), null, response.EndsSession),
                                frame.Action is null ? null : frame);
                    }
                    catch (OperationCanceledException) when (frame.WorkerCancellation.IsCancellationRequested &&
                        !consumer.Lifetime.IsCancellationRequested)
                    {
                        // A withdrawn attempt can leave either queue without retiring its neighbours.
                        // An ended upstream still needs to be retired below.
                    }
                }
                if (outcome == PushOutcome.CapExceeded)
                {
                    // Fable gate FIX 2: the session really is closing (CloseForResponsePayloadLimitAsync
                    // already tore down SessionRoutingTable's own route + notified the consumer) —
                    // un-wedge THIS grain's own bookkeeping too, so a LATER frame for the same
                    // consumerSessionId (a stray/racing frame from before the consumer processes
                    // the close) starts a FRESH upstream instead of silently piling into a channel
                    // nobody is left draining once this loop exits below.
                    ShutdownConsumer(consumer);
                    _consumers.TryRemove(new KeyValuePair<string, ConsumerUpstream>(consumerSessionId.Value, consumer));
                    break;
                }
                if (consumer.UpstreamEnded)
                {
                    // The app has its error, if it waited for one. Only a new session with a new handshake helps.
                    await CloseAfterWriteAsync(consumer, "upstream_session_ended", consumer.Lifetime.Token);
                    break;
                }
                // Fable gate FIX 2: PushOutcome.Undeliverable (a plain, transient delivery failure)
                // must NOT stop this worker — the session is still alive as far as this grain
                // knows; it gets torn down through the normal close paths (SessionTerminator /
                // bridge-disconnect / peer-initiated CloseSession), not here. Keep draining.
            }
        }
        catch (OperationCanceledException) when (consumer.Lifetime.IsCancellationRequested) { }
        finally
        {
            // Dequeue and execution registration can themselves be interrupted before
            // the frame reaches the response builder.
            admitting?.StartDecision?.TrySetCanceled();
            // Finding 16, M7 (this review pass): the worker OWNS its client's disposal and disposes
            // only AFTER its loop has fully drained (writer completed + the in-flight frame
            // finished). This is exactly what lets ShutdownConsumer be non-blocking — the close path
            // never has to await this task on the grain turn (see ShutdownConsumer). No
            // disposed-client race remains: nothing touches consumer.Client once the loop exits, and
            // the loop only exits after the last in-flight upstream call has returned.
            ShutdownConsumer(consumer);
            // The retiring worker keeps a closed inbox in place until its close
            // record has been attempted. A late frame must not open a new reader
            // for the same session in the middle of that write.
            if (!consumer.Retiring)
                _consumers.TryRemove(new KeyValuePair<string, ConsumerUpstream>(consumerSessionId.Value, consumer));
            await consumer.FinishAsync();
        }

        // Only a successful local drain reaches this point. Persisting the
        // result is independent of the cancelled session lifetime.
        if (reservation?.Binding is { } binding)
            await ConfirmExecutionAsync(store!, binding);
    }

    /// <summary>
    /// Keeps the notification stream open. A stream that fails says nothing about the requests of
    /// the same session, so it is tried again less and less often. Only when the server does not
    /// answer a request either is the session closed.
    /// </summary>
    private async Task RunNotificationsAsync(ConsumerUpstream consumer, Action<HttpRequestMessage> injectAuth)
    {
        var ct = consumer.NotificationLifetime.Token;
        try
        {
            var refreshed = false;
            for (var failures = 0; ;)
            {
                if (failures > 0)
                    await Task.Delay(NotificationPause(failures), NotificationClock, ct);
                var observedToken = _oauthToken;
                long? opened = null; // set by a real stream, not by the wait for one
                var afterGap = failures >= QuickNotificationRetries;
                try
                {
                    // No replay cursor: these are fresh streams for the same upstream
                    // session, not a claim of lossless event resumption.
                    if (!await ListenOnceAsync(consumer, injectAuth, async token =>
                    {
                        opened = NotificationClock.GetTimestamp();
                        if (consumer.Employee && consumer.Client.SupportsToolChanges && toolStreams is not null)
                        {
                            var stream = consumer.Tools.BeginStream();
                            if (await toolStreams.OpenAsync(consumer.SessionId, consumer.ConnectionId, stream, token))
                                consumer.Tools.RecordStream(stream);
                        }
                        if (afterGap) await TellListsMayHaveChangedAsync(consumer, token);
                    }, ct)) return;
                }
                catch (HttpMcpUnauthorizedException) when (_server is not null
                    && McpServerAuthModes.IsOAuth(_server.AuthMode) && !refreshed)
                {
                    refreshed = true;
                    if (!await RefreshOAuthTokenSingleFlightAsync(consumer, observedToken, ct)) break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not HttpMcpDispatchDeniedException)
                {
                    // Retry without logging possibly secret-bearing exceptions.
                }
                // Servers and proxies routinely end a long stream. The pauses are for one that
                // cannot be kept open, so a stream that lasted starts them over.
                if (opened is { } since && NotificationClock.GetElapsedTime(since) >= LastingNotificationStream)
                {
                    failures = 0;
                    refreshed = false;
                }
                if (++failures < QuickNotificationRetries) continue;
                if (!await AnswersRequestsAsync(consumer, injectAuth, ct)) break;
                if (failures == QuickNotificationRetries)
                    logger.LogWarning(
                        "HttpMcpProxyGrain: no notification stream, requests go on serverId={ServerId} session={SessionId}",
                        this.GetPrimaryKeyString(), consumer.SessionId.Value);
            }
        }
        // A denied GET or refresh must not retry, but the peer still needs to
        // know that its subscription ended, including after a temporary DB error.
        catch (HttpMcpDispatchDeniedException) when (consumer.Employee)
        {
            await RetireTransportAsync(consumer, notification: ct);
            return;
        }
        catch (HttpMcpDispatchDeniedException) { }
        catch (HttpMcpSessionEndedException)
        {
            // Stop admission before the FIFO can leave its current write. If a POST already
            // observed the end, it owns the last reply and will close the session itself.
            if (!consumer.TryEndUpstream()) return;
            var lifetime = consumer.Lifetime.Token;
            try { await CloseAfterWriteAsync(consumer, "upstream_session_ended", lifetime); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }

        await CloseNotificationTransportAsync(consumer);
    }

    private async Task CloseNotificationTransportAsync(ConsumerUpstream consumer)
    {
        var ct = consumer.NotificationLifetime.Token;
        // The end of the session must be observable. Back off even when no GET could start, so
        // aggregator reopen+resubscribe cannot become a hot reconnect loop.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
            await CloseAfterWriteAsync(consumer, "upstream_notifications_unavailable", ct, notification: ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { logger.LogWarning("HttpMcpProxyGrain: notification transport close was undeliverable"); }
    }

    // Closing just this session must not cancel an admitted write on the shared connection.
    // An ended one-way request has no reply that would otherwise wait for this gate.
    private async Task CloseAfterWriteAsync(ConsumerUpstream consumer, string reason, CancellationToken ct,
        CancellationToken notification = default)
    {
        await consumer.PushGate.WaitAsync(ct);
        try { await RetireTransportAsync(consumer, reason, notification); }
        finally { consumer.PushGate.Release(); }
    }

    private void StartNotifications(ConsumerUpstream consumer, Action<HttpRequestMessage> injectAuth)
    {
        if (consumer.NotificationsStarted || consumer.Stopping || !consumer.Client.SupportsNotifications) return;
        consumer.NotificationsStarted = true; // only the per-consumer FIFO worker writes this
        consumer.NotificationTask = RunNotificationsAsync(consumer, injectAuth);
    }

    private async Task PersistClosedAsync(ConsumerUpstream consumer)
    {
        // Mirror SessionTerminator's durable leg without calling back into this proxy.
        // Close locally first, then persist before advertising terminal closure to the peer.
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var sessionId = consumer.SessionId;
            var session = await consumer.Own(repository.GetSessionAsync(sessionId, timeout.Token)).WaitAsync(timeout.Token);
            if (session is not null && session.Status is not (SessionStatus.Closed or SessionStatus.Failed))
                await consumer.Own(grainFactory.GetGrain<ISessionGrain>(sessionId.Value)
                    .CloseAsync(SessionCloseReason.ServerUnavailable)).WaitAsync(timeout.Token);
        }
        catch (Exception)
        {
            logger.LogWarning("HttpMcpProxyGrain: persisting notification transport closure failed");
        }
    }

    /// <summary>
    /// Finding 16, B2: pass-through "initialize", handshake-ordering enforcement, and notification
    /// handling. Returns null for a notification (nothing to push back); returns the JSON-RPC
    /// response bytes for a request.
    /// </summary>
    private async Task<WorkerResponse?> BuildResponseAsync(QueuedFrame frame, ConsumerUpstream consumer)
    {
        // The new contract cannot be interpreted as an ordinary witness if any part of it
        // is missing or incompatible. Do not open a new session to recover it.
        if (frame.Action is { } action && (actionScopes is null || frame.Evidence is null ||
            frame.Evidence != action.Evidence || frame.ActionExpiredOrCancelled || !MemberActionOffer.Matches(action, frame.Bytes,
                consumer.ConnectionId, consumer.SessionId)))
            return frame.Declined();

        // Only the anonymous HTTP profile can publish a verified observation. Never
        // enter an authentication, refresh or handshake path with selection evidence.
        if (frame.Evidence is not null && _server is not
            { Status: McpServerStatus.Published, Transport: McpServerTransports.HttpCloud, AuthMode: McpServerAuthModes.None })
            return frame.Declined();
        if (_server is null)
            return HttpMcpMessage.Error(null, -32000, "MCP server not found.").ToUtf8Bytes();

        // Fable holistic review FIX 2 [SHOULD-FIX]: a still-open consumer session can reactivate
        // this grain AFTER the owner disabled the server. McpServerGrain.DisableAsync calls
        // EvictAsync() on THIS grain, but a later frame on the same still-open session simply
        // reactivates it — OnActivateAsync reloads `_server` fresh from the repository every
        // activation, so it loads the row with Status = Disabled, yet nothing below checked Status
        // at all (only `_server is null`), so it would serve the frame anyway — dialing the remote
        // with the owner's decrypted secret after the owner turned the server "off" (spec §6).
        // Deny for ANY non-Published status here, before ever touching consumer.Client — this also
        // makes the reserved NeedsReauth status (Increment 2) fail closed for free, and covers
        // Unavailable too. Mirrors the existing "-32000 / generic message" shape immediately below
        // so the consumer never learns WHICH state the server is actually in.
        if (_server.Status != McpServerStatus.Published)
            return HttpMcpMessage.Error(null, -32000, "MCP server is not available.").ToUtf8Bytes();

        // Increment 2 (HTTP MCP OAuth), Task 5: the oauth analogue of the Bearer/Header
        // authRequiredButMissing guard immediately below — no stored (or decryptable) token means
        // fail closed, never dial the remote unauthenticated.
        var authRequiredButMissing =
            (_server.AuthMode is McpServerAuthModes.Bearer or McpServerAuthModes.Header && _decryptedSecret is null)
            || (McpServerAuthModes.IsOAuth(_server.AuthMode) && _oauthToken is null);
        if (authRequiredButMissing)
            return HttpMcpMessage.Error(null, -32000, "Server configuration error.").ToUtf8Bytes();

        HttpMcpMessage incoming;
        try
        {
            incoming = HttpMcpMessage.Parse(frame.Bytes);
        }
        catch (Exception)
        {
            return HttpMcpMessage.Error(null, -32700, "Parse error.").ToUtf8Bytes();
        }

        HttpMcpToolWitness? witness = null;
        MemberActionOffer? offer = null;
        if (frame.Evidence is { } evidence)
        {
            if (!consumer.Initialized || !consumer.PastInitializedBarrier ||
                !MemberToolWorkers.IsSelectedCall(incoming, evidence) || !HasWitness(consumer, evidence))
                return frame.Declined();
            witness = consumer.Tools.ObserveDispatch(() => HasWitness(consumer, evidence));
            if (frame.Action is { } selected)
                offer = new MemberActionOffer(actionScopes!, selected, frame.StartDecision, frame.WorkerCancellation);
        }

        void InjectAuth(HttpRequestMessage request)
        {
            if (_server.AuthMode == McpServerAuthModes.Bearer && _decryptedSecret is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _decryptedSecret);
            else if (_server.AuthMode == McpServerAuthModes.Header && _decryptedSecret is not null && _server.AuthHeaderName is not null)
                request.Headers.TryAddWithoutValidation(_server.AuthHeaderName, _decryptedSecret);
            else if (McpServerAuthModes.IsOAuth(_server.AuthMode) && _oauthToken is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _oauthToken.AccessToken);
        }

        var isNotification = incoming.Id is null;
        var completingHandshake = isNotification && incoming.Method == "notifications/initialized" &&
            consumer.Initialized && !consumer.NotificationsStarted;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                frame.Action is null ? consumer.Lifetime.Token : frame.WorkerCancellation, frame.Cancellation);
            var timeout = UpstreamCallTimeout;
            if (frame.Action is { } restricted)
            {
                var remaining = restricted.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return frame.Declined();
                if (remaining < timeout) timeout = remaining;
            }
            cts.CancelAfter(timeout);

            // Increment 2 (HTTP MCP OAuth), Task 5 (Grounding Note 8): one egress-cap lease per
            // DISPATCHED FRAME, acquired before any upstream call this frame makes (initialize
            // pass-through, own-initialize fallback, notification, or send) and released when this
            // whole try block exits (success, early return, or exception) — bounds concurrent
            // in-flight upstream calls per server without gating the refresh call itself (refresh
            // runs INSIDE this already-acquired lease's retry path below, never as a second
            // dispatched frame).
            using var egressLease = await _egressLimiter.AcquireAsync(1, cts.Token);
            if (!egressLease.IsAcquired)
                return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000,
                    "Server is at its concurrent-request limit; try again shortly.").ToUtf8Bytes();

            // Proactive refresh: if the stored access token is within 30s of expiry (or already
            // expired), refresh BEFORE dialing upstream at all. Single-flight — see
            // RefreshOAuthTokenSingleFlightAsync's own doc comment for why concurrent dispatches
            // across this server's OTHER consumer sessions all await the SAME refresh rather than
            // each starting their own.
            //
            // Fable review (Task 5 hardening) Finding 1: `doc` is captured here, BEFORE the
            // near-expiry check, and passed to the single-flight gate — if another consumer's
            // refresh already moved `_oauthToken` on by the time this call runs, the gate short-
            // circuits to `true` with no second rotation. When `refreshed` comes back `true`,
            // `_oauthToken` has moved past `doc`, so the post-refresh re-check below intentionally
            // keeps using `doc`'s (now-stale) expiry rather than re-reading the field — it is only
            // consulted in the `!refreshed` branch, where the field is guaranteed to still equal
            // `doc` (no rotation happened), so `doc` is current there.
            var doc = _oauthToken;
            if (McpServerAuthModes.IsOAuth(_server.AuthMode) && doc is not null
                && doc.AccessExpiry <= DateTimeOffset.UtcNow.AddSeconds(30))
            {
                var refreshed = await RefreshOAuthTokenSingleFlightAsync(consumer, doc, cts.Token);
                if (!refreshed && doc.AccessExpiry <= DateTimeOffset.UtcNow)
                    return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000, "Server configuration error.").ToUtf8Bytes();
            }

            if (witness is not null)
            {
                // This execution may already have reached the source even when the response
                // fails. Never retry it on 401 or use either handshake fallback.
                var result = await consumer.Client.SendWitnessedAsync(incoming, InjectAuth,
                    offer is null ? PayloadLimitPolicy.DefaultPerMessageBytes : MemberActionReceipt.MaxReplyBytes,
                    witness, cts.Token, offer);
                if (offer is null) return witness.IsCurrent() ? result.ToUtf8Bytes() : frame.Declined();
                if (frame.ActionExpiredOrCancelled || !witness.IsCurrent() ||
                    !await offer.CanReturnAsync(cts.Token) || cts.IsCancellationRequested ||
                    offer.BindReply(result, witness, frame.WorkerCancellation) is not { } release) return frame.Declined();
                return new WorkerResponse(null, release);
            }

            if (incoming.Method == "initialize")
            {
                // Finding 16, B2: THIS request IS the upstream initialize — genuine pass-through,
                // not a second/synthetic one. The response already carries the consumer's own id.
                var initResponse = await SendWithOAuthRetryAsync(consumer,
                    () => consumer.Client.InitializeAsync(incoming, InjectAuth, PayloadLimitPolicy.DefaultPerMessageBytes, cts.Token), cts.Token);
                consumer.Initialized = !initResponse.HasError;
                return initResponse.ToUtf8Bytes();
            }

            if (isNotification)
            {
                // Fable gate FIX 3 (T4 unhappy-path hardening, [MUST-FIX]): lift the barrier from
                // the CONSUMER's own handshake state BEFORE attempting upstream delivery, not
                // after. The barrier tracks whether THIS consumer has completed its handshake —
                // it does not depend on whether the upstream notification POST actually
                // succeeded. The consumer sends "notifications/initialized" exactly once; if this
                // ordering were reversed (set only after SendNotificationAsync returns) a single
                // transient upstream failure on that one call would mean the barrier never lifts,
                // rejecting every subsequent request -32002 forever.
                if (incoming.Method == "notifications/initialized")
                    consumer.PastInitializedBarrier = true;

                // After an authorized initialized POST, an upstream failure still allows GET,
                // unless it says that the session is gone.
                var startNotifications = completingHandshake;
                try { await consumer.Client.SendNotificationAsync(incoming, InjectAuth, cts.Token); }
                catch (Exception ex) when (ex is HttpMcpDispatchDeniedException or HttpMcpSessionEndedException)
                {
                    startNotifications = false;
                    throw;
                }
                finally
                {
                    if (startNotifications && !cts.IsCancellationRequested)
                        StartNotifications(consumer, InjectAuth);
                }
                return null;
            }

            if (!consumer.Initialized)
            {
                // Finding 16, B2 (own-initialize fallback — NOT the normal path): this consumer
                // sent a request before ever sending its own "initialize" (unusual, but a
                // hand-rolled or misbehaving consumer could). Lazily establish the upstream
                // session ourselves so it exists at all, then continue below. No
                // "notifications/initialized" will ever arrive from a consumer that skipped
                // "initialize" in the first place, so lift the barrier immediately too.
                var initialized = await SendWithOAuthRetryAsync(consumer,
                    () => consumer.Client.InitializeWithOwnRequestAsync(InjectAuth, PayloadLimitPolicy.DefaultPerMessageBytes, cts.Token), cts.Token);
                if (initialized.HasError)
                    return HttpMcpMessage.Error(incoming.Id, -32000, "Upstream MCP initialization failed.").ToUtf8Bytes();
                await consumer.Client.SendNotificationAsync(
                    HttpMcpMessage.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), InjectAuth, cts.Token);
                consumer.Initialized = true;
                consumer.PastInitializedBarrier = true;
                StartNotifications(consumer, InjectAuth);
            }

            if (!consumer.PastInitializedBarrier)
            {
                // Finding 16, B2: a request arrived between the consumer's own "initialize" and
                // its "notifications/initialized" — reject per the MCP handshake's own ordering
                // requirement. M6's FIFO ordering is what makes this check meaningful rather than
                // a source of spurious rejections (without it, "notifications/initialized" could
                // race behind this very request under the old per-frame-Task.Run design).
                return HttpMcpMessage.Error(incoming.Id, -32002,
                    "Server not initialized: notifications/initialized not yet received.").ToUtf8Bytes();
            }

            var response = await SendWithOAuthRetryAsync(consumer,
                () => consumer.Client.SendAsync(incoming, InjectAuth, PayloadLimitPolicy.DefaultPerMessageBytes, cts.Token), cts.Token);
            return response.ToUtf8Bytes();
        }
        catch (OperationCanceledException) when (completingHandshake && !consumer.Stopping)
        {
            // The sender does not retry this notification after a timeout.
            await CloseNotificationTransportAsync(consumer);
            return null;
        }
        catch (HttpMcpToolChangedException)
        {
            return frame.Declined();
        }
        catch (HttpMcpSessionEndedException)
        {
            consumer.TryEndUpstream();
            logger.LogWarning("HttpMcpProxyGrain upstream ended the session serverId={ServerId}", this.GetPrimaryKeyString());
            return isNotification ? null : new WorkerResponse(
                HttpMcpMessage.Error(incoming.Id, -32000, "The MCP server ended this session.").ToUtf8Bytes(),
                null, EndsSession: true);
        }
        catch (HttpMcpUpstreamException) when (witness is not null)
        {
            return HttpMcpMessage.Error(incoming.Id, -32000, "Upstream MCP server error.").ToUtf8Bytes();
        }
        catch (OperationCanceledException) when (witness is not null && !consumer.Lifetime.IsCancellationRequested)
        {
            return frame.Declined();
        }
        catch (HttpMcpDispatchDeniedException)
        {
            if (consumer.Employee)
            {
                await RetireTransportAsync(consumer);
                return null;
            }
            // This one-way frame cannot carry an error response. Close visibly
            // without attempting a GET when its POST or proactive refresh was denied.
            if (completingHandshake)
                await CloseNotificationTransportAsync(consumer);
            return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000, "MCP server is not available.").ToUtf8Bytes();
        }
        catch (HttpMcpUnauthorizedException)
        {
            // Upstream 401, either: (oauth) SendWithOAuthRetryAsync's own refresh-then-retry ALSO
            // got a fresh 401 (a token bad even after refresh), or (static Bearer/Header) no refresh
            // applies at all — the `when IsOAuth` retry filter skipped it, so a static-auth 401 lands
            // here directly with no refresh ever attempted. Same safe/generic shape as any other
            // upstream error, never the raw status/body.
            logger.LogWarning("HttpMcpProxyGrain upstream 401 serverId={ServerId}", this.GetPrimaryKeyString());
            return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000, "Upstream MCP server error.").ToUtf8Bytes();
        }
        catch (HttpMcpUpstreamException ex)
        {
            // Fail-closed, no upstream body/secret ever included — HttpMcpUpstreamException.Message
            // is always a pre-sanitized, safe-to-return string (see HttpMcpClient). Also covers the
            // oversized-response case (Crux Finding 15's bounded read throws this same type).
            logger.LogWarning("HttpMcpProxyGrain upstream error serverId={ServerId} reason={Reason}",
                this.GetPrimaryKeyString(), ex.Message);
            return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000, "Upstream MCP server error.").ToUtf8Bytes();
        }
        catch (Exception ex) when (witness is not null && ex is not OperationCanceledException)
        {
            return frame.Declined();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "HttpMcpProxyGrain unexpected error serverId={ServerId}", this.GetPrimaryKeyString());
            return isNotification ? null : HttpMcpMessage.Error(incoming.Id, -32000, "Internal error.").ToUtf8Bytes();
        }
    }

    // An ordinary response cannot become a restricted result. The latter
    // always carries its own immutable bytes and the original worker permit.
    private sealed record WorkerResponse(byte[]? Ordinary, MemberActionRelease? Restricted, bool EndsSession = false)
    {
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(bytes))]
        public static implicit operator WorkerResponse?(byte[]? bytes) => bytes is null ? null : new(bytes, null);
    }

    // Increment 2 (HTTP MCP OAuth), Task 5: reactive refresh-then-retry-once on a 401.
    // Wraps EVERY upstream request/response call (initialize pass-through, own-initialize
    // fallback, the final send and the ping of the notification loop) — not just the final
    // send — since a stale token can just as easily surface on the FIRST upstream call a
    // freshly-activated consumer ever makes (the own-initialize fallback) as on a later
    // one. Safe for non-oauth servers too: the `when` guard means the catch simply
    // doesn't match for Bearer/Header/None, so the exception passes straight through
    // exactly as if this wrapper did not exist.
    private async Task<HttpMcpMessage> SendWithOAuthRetryAsync(ConsumerUpstream consumer,
        Func<Task<HttpMcpMessage>> send, CancellationToken retryCt)
    {
        // Finding 1 (fable Task-5 hardening): capture the token this attempt uses BEFORE the
        // send, so a 401 refreshes against THAT document. If another consumer's worker already
        // rotated past it (reference moved), the single-flight gate short-circuits with no
        // redundant rotation and the retry re-reads the fresh _oauthToken via InjectAuth.
        var observed = _oauthToken;
        try
        {
            return await send();
        }
        catch (HttpMcpUnauthorizedException) when (_server is not null && McpServerAuthModes.IsOAuth(_server.AuthMode))
        {
            var refreshed = await RefreshOAuthTokenSingleFlightAsync(consumer, observed, retryCt);
            if (!refreshed)
                throw;
            return await send(); // retry ONCE with the refreshed token (InjectAuth re-reads _oauthToken)
        }
    }

    /// <summary>
    /// Increment 2 (HTTP MCP OAuth), Task 5: thread-safe single-flight refresh. N concurrent
    /// per-consumer worker tasks (real OS threads via Task.Run — NOT serialized by Orleans'
    /// single-threaded turn model, since BuildResponseAsync runs on each consumer's own detached
    /// worker — see this class's own doc comment) calling this concurrently all await the SAME
    /// in-flight refresh Task rather than each starting their own (spec §"Token lifecycle":
    /// "single-flight per server ... N simultaneous 401s trigger one refresh"). This is the
    /// GENUINE single-flight mechanism here — NOT Orleans grain-call non-reentrancy, which only
    /// serializes the fast DispatchFrameAsync enqueue, not the actual upstream/refresh work that
    /// runs on detached per-consumer workers.
    ///
    /// Deliberately does NOT forward the calling frame's own `ct` into the shared refresh work
    /// itself — see DoRefreshOAuthTokenAsync's doc comment for why. `ct` is still put to use, just
    /// at a safe layer: `Task.WaitAsync(ct)` lets THIS caller stop waiting on its own frame-scoped
    /// timeout (surfacing as OperationCanceledException, which BuildResponseAsync's existing
    /// exception handling already covers) WITHOUT cancelling the underlying shared `_refreshTask`
    /// out from under any OTHER concurrent caller still awaiting it.
    ///
    /// Fable review (Task 5 hardening) Finding 1+2 — generation-check + clear-by-identity: the
    /// caller passes the `McpOAuthTokenDocument` IT observed before deciding a refresh is needed
    /// (proactive: the field read before the near-expiry check; reactive: read at the top of
    /// `SendWithOAuthRetryAsync`, before the first send). If `_oauthToken` has already moved on
    /// from `observed` by the time this runs, some OTHER caller's refresh already installed a new
    /// record (every refresh installs a NEW instance via `with` — reference equality is the
    /// correct comparison, never a value/expiry comparison) — this caller's own trigger condition
    /// is stale, so it returns `Task.FromResult(true)` immediately: NO second rotation. This closes
    /// Finding 1 (a caller arriving just after a refresh completes previously started a full,
    /// unnecessary second rotation — both a latent test-timing-flake and a token-endpoint
    /// amplification vector for an attacker-registered RemoteUrl that always 401s).
    ///
    /// Finding 2 — clearing `_refreshTask` is now done by IDENTITY via a `ContinueWith` scheduled
    /// AFTER the field assignment, never a blanket `finally` inside `DoRefreshOAuthTokenAsync`
    /// itself. The bug a blanket finally-clear risks: `_refreshTask ??= DoRefreshOAuthTokenAsync()`
    /// evaluates the RHS before the assignment; if `DoRefreshOAuthTokenAsync` ever completed
    /// synchronously, its `finally` would run BEFORE the assignment (Monitor is reentrant on the
    /// same thread inside this same lock), clearing a field that is about to be overwritten with
    /// the now-completed (and therefore never-cleared) task — refresh permanently wedged for the
    /// rest of this activation's lifetime. `ContinueWith` cannot run until AFTER `task` has been
    /// both created and assigned to `_refreshTask` below, so this ordering hazard cannot occur; the
    /// `ReferenceEquals(_refreshTask, t)` check inside it additionally guards against clearing a
    /// LATER task that has since replaced this one.
    /// </summary>
    private async Task<bool> RefreshOAuthTokenSingleFlightAsync(ConsumerUpstream consumer,
        McpOAuthTokenDocument? observed, CancellationToken ct)
    {
        // Refresh can itself contact an authorization server, before or after an MCP send.
        var permission = await consumer.Client.ReadDispatchPermissionAsync(ct);
        Task<bool> shared;
        lock (_refreshLock)
        {
            HttpMcpClient.DemandDispatchPermission(permission, ct);
            if (!ReferenceEquals(_oauthToken, observed))
                return true; // already refreshed since this caller read the token — no second rotation.
            if (_refreshTask is null)
            {
                var task = DoRefreshOAuthTokenAsync();
                _refreshTask = task;
                // Clear by IDENTITY when THIS task finishes (Finding 2): never a blanket
                // finally-clear inside DoRefreshOAuthTokenAsync, which — if DoRefresh ever completed
                // synchronously — would clear before the assignment above and wedge refresh
                // permanently. ContinueWith is scheduled here, after `_refreshTask = task`, so it can
                // only run once that assignment has already happened.
                _ = task.ContinueWith(
                    t => { lock (_refreshLock) { if (ReferenceEquals(_refreshTask, t)) _refreshTask = null; } },
                    TaskScheduler.Default);
            }
            shared = _refreshTask;
        }
        return await shared.WaitAsync(ct);
    }

    /// <summary>
    /// Increment 2 (HTTP MCP OAuth), Task 5: runs under CancellationToken.None, NEVER the winning
    /// caller's own per-dispatch `cts.Token` (BuildResponseAsync's `using var cts = new
    /// CancellationTokenSource(UpstreamCallTimeout)`). The bug this avoids: the single-flight gate
    /// memoizes whichever frame calls RefreshOAuthTokenSingleFlightAsync FIRST — if that frame's
    /// own `using var cts` disposes (or, worse, actually CANCELS via its own UpstreamCallTimeout
    /// firing) as soon as THAT ONE frame's BuildResponseAsync call returns, every OTHER concurrent
    /// frame still awaiting the SAME shared `_refreshTask` would have its refresh cancelled out
    /// from under it too — a single fast/short-lived frame's timeout would silently break refresh
    /// for every other in-flight consumer. The refresh is a grain-activation-scoped operation, not
    /// a per-frame one, so it must not be bound to any one frame's lifetime.
    /// `McpOAuthTokenExchange.RefreshAsync` still has its OWN independent bounded timeout (20s,
    /// internally linked off CancellationToken.None) — this does not make refresh calls unbounded,
    /// only decouples them from any single caller's disposable CTS.
    ///
    /// GOTCHA discovered while making this method's own tests green (not in the plan's reference
    /// code): this method calls `IMcpServerGrain.MarkNeedsReauthAsync()` and MUST use the
    /// constructor-injected `grainFactory` field, NOT the inherited `Grain.GrainFactory` property.
    /// `Grain.GrainFactory`'s getter calls `GrainRuntime.CheckRuntimeContext`, which throws
    /// `InvalidOperationException("Activation access violation. A non-activation thread attempted
    /// to access activation services.")` whenever accessed off the grain's own Orleans-scheduled
    /// turn — and this WHOLE method runs on a detached per-consumer `Task.Run` worker (see this
    /// class's own doc comment: BuildResponseAsync is NOT serialized by Orleans' turn model),
    /// never on a turn. Confirmed by direct repro: the pre-fix code (`GrainFactory.GetGrain<...>()`)
    /// threw exactly that exception, silently swallowed by this method's own catch-all, so
    /// MarkNeedsReauthAsync never actually ran and Status never flipped — a real bug, not a typo,
    /// caught only because the invalid_grant/no-refresh-token tests kept failing after the rest of
    /// this task was otherwise green. `grainFactory` (constructor-injected `IGrainFactory`, the
    /// same DI-registered instance non-grain background services like SessionReaperService already
    /// use to call grains from their own non-turn execution) has no such ambient-context
    /// requirement — it is designed to be called from anywhere.
    /// </summary>
    private async Task<bool> DoRefreshOAuthTokenAsync()
    {
        try
        {
            if (_oauthToken?.RefreshToken is null)
            {
                // No refresh token — expiry means re-consent (spec §"Token lifecycle": "If the AS
                // issues no refresh token, access-token expiry maps to NeedsReauth"). An access
                // token with no refresh token, once refresh is triggered at all, is dead going
                // forward — clear the stored ciphertext too (final fable gate Finding 1), not just
                // the Status flip, for the same "dead ciphertext must not survive as re-publishable
                // storage" reason documented on the invalid_grant branch below.
                var deadServerId = new McpServerId(this.GetPrimaryKeyString());
                await repository.ClearMcpServerOAuthTokenAsync(deadServerId, CancellationToken.None);
                _oauthToken = null;
                await grainFactory.GetGrain<IMcpServerGrain>(this.GetPrimaryKeyString()).MarkNeedsReauthAsync();
                return false;
            }

            var result = await McpOAuthTokenExchange.RefreshAsync(
                httpClientFactory, _oauthToken.TokenEndpoint, _oauthToken.RefreshToken,
                _oauthToken.ClientId, _oauthToken.ClientSecret, _server!.RemoteUrl!, CancellationToken.None);

            var updated = _oauthToken with
            {
                AccessToken = result.AccessToken,
                // Rotation: use the newly-issued refresh token if the AS rotated it; otherwise
                // keep the existing one (the AS did not rotate this time).
                RefreshToken = result.RefreshToken ?? _oauthToken.RefreshToken,
                AccessExpiry = result.AccessExpiry,
            };

            // Rotation persist-before-use (spec §"Token lifecycle"): the ciphertext is written
            // BEFORE _oauthToken is swapped in for any caller to use — a crash between rotation
            // and persist loses the grant rather than serving a rotated token that was never
            // durably stored.
            var serverId = new McpServerId(this.GetPrimaryKeyString());
            var json = McpOAuthTokenDocument.Serialize(updated);
            var ciphertext = await envelopeCrypto.EncryptAsync(_server.SpaceId, McpServerSecretCrypto.OAuthAad(serverId), json, CancellationToken.None);
            await repository.SetMcpServerOAuthTokenAsync(serverId, ciphertext, CancellationToken.None);
            _oauthToken = updated;
            return true;
        }
        catch (McpOAuthInvalidGrantException ex)
        {
            // Final fable gate Finding 1 (composition defect T1<->T5): MarkNeedsReauthAsync flips
            // Status, but McpServerGrain.EnableAsync decides Published-vs-NeedsReauth on re-enable
            // from `hasUsableOAuthToken`, which it computes as "the OAuth ciphertext row is
            // non-null" (repository.GetMcpServerOAuthTokenCiphertextAsync(...) is not null) — NOT
            // from Status. If the dead ciphertext were left in place here, a later disable->enable
            // would see it, conclude the grant is still usable, and re-Published a server whose
            // refresh token the AS just revoked (invalid_grant) — a lying catalog and a broken
            // first session. Clear the ciphertext BEFORE (order doesn't matter for correctness,
            // but doing it first means a crash between the two calls still leaves the safer of the
            // two states: no ciphertext, Status not yet flipped, rather than the reverse) flipping
            // Status, and null the in-memory cache too so THIS activation immediately fail-closes
            // via the authRequiredButMissing guard instead of repeatedly dialing a dead token until
            // eviction.
            //
            // Tradeoff (deliberate): clearing the ciphertext means a subsequent Reconnect can no
            // longer REUSE the stored DCR client (McpOAuthConnectActionBuilder.BuildAsync reads it
            // from this same ciphertext) — it re-runs DCR fresh, which is correct/transparent for a
            // DCR-capable AS (the Miro target) and for a manual-cred AS the /reconnect body already
            // accepts clientId/clientSecret. A refresh-dead grant is dead; enable/catalog must not
            // treat it as usable.
            var deadServerId = new McpServerId(this.GetPrimaryKeyString());
            await repository.ClearMcpServerOAuthTokenAsync(deadServerId, CancellationToken.None);
            _oauthToken = null;
            logger.LogWarning("HttpMcpProxyGrain: oauth refresh invalid_grant serverId={ServerId} reason={Reason}", this.GetPrimaryKeyString(), ex.Message);
            await grainFactory.GetGrain<IMcpServerGrain>(this.GetPrimaryKeyString()).MarkNeedsReauthAsync();
            return false;
        }
        catch (McpOAuthTransientTokenException ex)
        {
            // Transient (network/5xx/malformed) — Status stays UNCHANGED. A one-hour AS outage
            // must not brick every server into re-consent (spec §"Failure classification").
            logger.LogWarning("HttpMcpProxyGrain: oauth refresh transient failure serverId={ServerId} reason={Reason}", this.GetPrimaryKeyString(), ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "HttpMcpProxyGrain: oauth refresh unexpected failure serverId={ServerId}", this.GetPrimaryKeyString());
            return false;
        }
        // Fable review (Task 5 hardening) Finding 2: no `finally` here — clearing `_refreshTask` is
        // owned by RefreshOAuthTokenSingleFlightAsync's `ContinueWith`, scheduled AFTER this task is
        // assigned to the field. A blanket finally-clear inside THIS method would run before that
        // assignment if this method ever completed synchronously, wedging refresh permanently for
        // the rest of the activation's lifetime. See RefreshOAuthTokenSingleFlightAsync's doc
        // comment for the full mechanics.
    }

    private enum OutputKind { Reply, RequestNotification, LoopNotification }

    /// <summary>
    /// Fable gate FIX 2 (T4 unhappy-path hardening, [BLOCKER]): the two distinct reasons
    /// <see cref="PushResponseWithGrainOwnedCapAsync"/> can fail to deliver a response.
    /// <see cref="CapExceeded"/> means the session really is closing (this grain's own
    /// grain-owned cap check tripped BEFORE ever attempting delivery — see M3); the caller must
    /// un-wedge its own per-consumer bookkeeping so a later frame starts fresh.
    /// <see cref="Undeliverable"/> means SessionRoutingTable.PushHttpCloudResponseAsync itself
    /// returned false for ANY other reason (a NATS reconnect window, a response over NATS
    /// max_payload, a dead local stream not yet re-established) — routine and NOT evidence the
    /// session is closed; the caller must keep draining, not wedge the pipeline over one failed push.
    /// </summary>
    private enum PushOutcome { Delivered, Published, CapExceeded, Undeliverable, WitnessChanged }

    /// <summary>
    /// Finding 16, M3: the AUTHORITATIVE response-leg session-hard-limit (250 MB) check, owned by
    /// THIS grain — reliable regardless of which silo this activation lives on (unlike a
    /// SessionRoutingTable-side-only tracker lookup, see this class's doc comment). On a
    /// violation, tells the routing table to close the session + notify the consumer directly
    /// (mirrors SessionRoutingTable's own violation-handling shape) rather than attempting the
    /// push at all. On success, delegates to SessionRoutingTable.PushHttpCloudResponseAsync for
    /// delivery + its own best-effort byte-accounting parity with stdio_node sessions.
    ///
    /// Fable gate FIX 2: returns a <see cref="PushOutcome"/> rather than a bare bool so the caller
    /// (RunConsumerWorkerAsync) can tell a grain-owned cap violation (session closing — un-wedge
    /// and stop) apart from a plain undeliverable push (transient — keep draining). Previously
    /// both collapsed into a single `false`, and the caller treated ANY `false` as "session was
    /// torn down" — which is only true for the former.
    /// </summary>
    private async Task<PushOutcome> PushResponseWithGrainOwnedCapAsync(SessionId consumerSessionId,
        ConsumerUpstream consumer, WorkerResponse response, QueuedFrame? frame = null,
        OutputKind kind = OutputKind.Reply)
    {
        // Observe loop shutdown even before cancellation reaches a linked HTTP request.
        var notification = kind == OutputKind.LoopNotification ? consumer.NotificationLifetime.Token : default;
        // GET and POST may now push concurrently. Serialize both accounting and delivery so
        // neither can undercount the shared budget or race the connection's stream writer.
        var pushToken = notification.CanBeCanceled ? notification
            : frame?.Action is not null ? frame.WorkerCancellation : consumer.Lifetime.Token;
        await consumer.PushGate.WaitAsync(pushToken);
        try
        {
            pushToken.ThrowIfCancellationRequested();
            PushOutcome outcome;
            long newTotal;
            if (frame?.Action is { } action)
            {
                // Only a reply which wins the final decision can consume
                // the grain's budget. Until then even its size is provisional.
                var release = response.Restricted;
                // JSON normalization and the trailing LF can grow a body which
                // passed the HTTP read limit. Refuse locally before reserving any
                // output. The remote route never publishes a sender refusal.
                if (release is null || release.Reply.Dispatch != action || !release.Current ||
                    release.Reply.Bytes.Length > MemberActionReceipt.MaxReplyBytes ||
                    frame.ActionExpiredOrCancelled) release = null;
                var reply = release?.Reply ?? MemberActionReply.Refused(action);
                newTotal = consumer.BytesPushed + reply.Bytes.Length;
                outcome = await PushActionReplyAsync(consumer, reply, release, response.EndsSession, pushToken);
            }
            else
            {
                if (response.Ordinary is not { } responseBytes) return PushOutcome.Undeliverable;
                var evidence = frame?.Evidence;
                if (evidence is not null && !HasWitness(consumer, evidence))
                {
                    responseBytes = frame!.Declined();
                    evidence = null;
                }
                var wireBytes = responseBytes.LongLength + (responseBytes.Length == 0 || responseBytes[^1] != (byte)'\n' ? 1 : 0);
                newTotal = consumer.BytesPushed + wireBytes;
                outcome = PushOutcome.CapExceeded;
                if (newTotal <= PayloadLimitPolicy.DefaultSessionHardLimitBytes)
                {
                    consumer.BytesPushed = newTotal;
                    outcome = await PushAuthorizedAsync(consumer, responseBytes, evidence, response.EndsSession,
                        notification, isReply: kind == OutputKind.Reply);
                    if (outcome == PushOutcome.WitnessChanged) consumer.BytesPushed -= wireBytes;
                }
            }

            if (outcome == PushOutcome.CapExceeded)
            {
                logger.LogWarning(
                    "HttpMcpProxyGrain: grain-owned session_hard_limit exceeded serverId={ServerId} session={SessionId} totalBytes={TotalBytes}",
                    this.GetPrimaryKeyString(), consumerSessionId.Value, newTotal);
                // Remove only this generation; a racing close/reopen must not lose its new client.
                _consumers.TryRemove(new KeyValuePair<string, ConsumerUpstream>(consumerSessionId.Value, consumer));
                ShutdownConsumer(consumer);
                using var closeTimeout = new CancellationTokenSource(UpstreamCallTimeout);
                await consumer.Own(routingTable.CloseForResponsePayloadLimitAsync(consumerSessionId, consumer.ConnectionId, CancellationToken.None))
                    .WaitAsync(closeTimeout.Token);
                return PushOutcome.CapExceeded;
            }
            if (outcome is PushOutcome.WitnessChanged or PushOutcome.Published) return outcome;
            if (consumer.Lifetime.IsCancellationRequested) return PushOutcome.Undeliverable;
            if (outcome != PushOutcome.Delivered)
            {
                // Fable gate FIX 2: routine and transient (NATS reconnect window / oversized-for-NATS
                // response / cross-silo placement) — NOT evidence the session was torn down. Logged,
                // not escalated; the caller must keep draining rather than wedge the pipeline.
                logger.LogWarning("HttpMcpProxyGrain: response undeliverable (transient) serverId={ServerId} session={SessionId}",
                    this.GetPrimaryKeyString(), consumerSessionId.Value);
                return PushOutcome.Undeliverable;
            }
            return PushOutcome.Delivered;
        }
        finally { consumer.PushGate.Release(); }
    }

    public Task CloseConsumerSessionAsync(SessionId consumerSessionId)
    {
        // Finding 16, M7: non-blocking — signal the worker to retire and return immediately. Do NOT
        // await the worker (it may be mid-5-min upstream call; this grain is non-reentrant, so
        // awaiting would stall DispatchFrameAsync for every OTHER consumer of this same server).
        if (_consumers.TryRemove(consumerSessionId.Value, out var consumer))
            ShutdownConsumer(consumer);
        ReleaseConsumerKeepAliveIfEmpty();
        return Task.CompletedTask;
    }

    public Task EvictAsync()
    {
        // Finding 16, M7: signal every worker to retire (non-blocking); each finishes its in-flight
        // frame and disposes its own client. DeactivateOnIdle then reloads config on next activation.
        foreach (var kvp in _consumers)
            kvp.Value.Stop(finishInFlight: true);
        _consumers.Clear();
        ReleaseConsumerKeepAliveIfEmpty();
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Non-blocking close cancels HTTP reads, pending pushes and the inbox. The worker joins its
    /// GET task before disposing synchronization resources, outside the Orleans grain turn.
    /// </summary>
    private static void ShutdownConsumer(ConsumerUpstream consumer)
        => consumer.Stop();

    /// <summary>
    /// One consumer session's upstream MCP session state (Crux Finding 14). Finding 16, M6: FIFO
    /// via a Channel + exactly one worker task (replaces the SemaphoreSlim gate). Finding 16, M3:
    /// BytesPushed is the grain-owned, placement-independent cumulative response-byte counter.
    /// </summary>
    private sealed class ConsumerUpstream(HttpMcpClient client, ConnectionId connectionId, SessionId sessionId,
        Func<bool, CancellationToken, Task<HttpDispatchPermission?>> readPermission, MemberToolWorkers toolWorkers)
    {
        public HttpMcpClient Client { get; } = client;
        public ConnectionId ConnectionId { get; } = connectionId;
        public SessionId SessionId { get; } = sessionId;
        public Func<bool, CancellationToken, Task<HttpDispatchPermission?>> ReadPermission { get; } = readPermission;
        public volatile NotificationWindow? Window;
        public MemberToolWorkers.Worker Tools { get; } = new(toolWorkers);
        private int _kind;
        public bool Employee => Volatile.Read(ref _kind) == 2;
        public bool PinKind(bool employee)
        {
            var kind = employee ? 2 : 1;
            var old = Interlocked.CompareExchange(ref _kind, kind, 0);
            return old == 0 || old == kind;
        }
        public bool Initialized { get; set; }
        public bool PastInitializedBarrier { get; set; }
        private volatile bool _upstreamEnded; // also read at request admission before linked cancellation arrives
        public bool UpstreamEnded => _upstreamEnded;
        public bool NotificationsStarted { get; set; }
        public Task NotificationTask { get; set; } = Task.CompletedTask;
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationTokenSource NotificationLifetime { get; } = new();
        public SemaphoreSlim PushGate { get; } = new(1, 1);
        private readonly object _stopLock = new();
        private Task? _cancelStream;
        private Task? _cancelWorker;
        private bool _disposed;
        private volatile bool _stopping;
        public bool Stopping => _stopping;
        public bool Retiring { get; private set; }
        public long BytesPushed { get; set; }

        // Only an invocation admitted under PushGate consumes response bytes.
        private ActionAttempts? _attempts;
        internal ActionAttempts Attempts => LazyInitializer.EnsureInitialized(ref _attempts,
            static () => new ActionAttempts(ActionAttempts.Limit));
        public void ChargeOffer(MemberActionReply reply)
        {
            Attempts.Charge(reply.Dispatch.AttemptId);
            BytesPushed += reply.Bytes.Length;
        }
        public Channel<QueuedFrame> Inbox { get; } = Channel.CreateUnbounded<QueuedFrame>();
        // Assigned before StartConsumer returns the worker to the dictionary.
        public ConsumerExecution Execution { get; set; } = null!;

        // The FIFO owns the first reference until both loops have exited.
        // Count the original operations, not their cancellable WaitAsync wrappers.
        // A route can itself start an authorization read while shutting down.
        private int _pending = 1;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public T Own<T>(T operation) where T : Task
        {
            if (!operation.IsCompleted)
            {
                Interlocked.Increment(ref _pending);
                _ = ReleaseWhenSettledAsync(operation);
            }
            return operation;
        }

        private async Task ReleaseWhenSettledAsync(Task operation)
        {
            // Delivery success or failure belongs to the caller. Either outcome
            // means the original local operation can no longer write.
            try { await operation; }
            catch (Exception) { /* Settle even when the caller already stopped waiting. */ }
            Release();
        }

        private void Release()
        {
            if (Interlocked.Decrement(ref _pending) == 0) _drained.SetResult();
        }

        public async Task FinishAsync()
        {
            // Stop closed the writer. Do not keep queued payloads alive while a
            // non-cooperative route finishes, or forward any of them on close.
            while (Inbox.Reader.TryRead(out var frame)) frame.StartDecision?.TrySetCanceled();
            try
            {
                try { Client.Dispose(); }
                finally { await NotificationTask; }
            }
            finally
            {
                Release();
                await _drained.Task;
                await DisposeLifetimeAsync();
                PushGate.Dispose();
            }
        }

        // The first terminal POST (including a ping) wins. Keep the worker alive until
        // the last admitted write finishes, even if the downstream writer is slow.
        public bool TryEndUpstream()
        {
            lock (_stopLock)
            {
                if (_stopping || _upstreamEnded) return false;
                _upstreamEnded = true;
                _cancelStream ??= NotificationLifetime.CancelAsync();
                return true;
            }
        }

        public bool TryRenew(NotificationWindow start, CancellationToken ct)
        {
            // A read already in flight when the session ended cannot install a new window.
            lock (_stopLock)
            {
                if (_stopping || _upstreamEnded || ct.IsCancellationRequested ||
                    start.Remaining <= TimeSpan.Zero || (Window is { } old && old.Remaining <= TimeSpan.Zero))
                    return false;
                Window = start;
                return true;
            }
        }

        public bool TryRetire(CancellationToken notification)
        {
            lock (_stopLock)
            {
                // A cancelled GET, renewal or ping must not close over the POST's last reply.
                // Linked cancellation may still be propagating from NotificationLifetime.
                if (_stopping || notification.IsCancellationRequested ||
                    (notification.CanBeCanceled && UpstreamEnded)) return false;
                Retiring = true;
                StopLocked(finishInFlight: false);
                return true;
            }
        }

        public void Stop(bool finishInFlight = false)
        {
            lock (_stopLock) StopLocked(finishInFlight);
        }

        private void StopLocked(bool finishInFlight)
        {
            if (_disposed) return;
            _stopping = true;
            Tools.Stop();
            Inbox.Writer.TryComplete();
            _cancelStream ??= NotificationLifetime.CancelAsync();
            // Eviction may be caused by THIS request's OAuth refresh failure. Preserve
            // the owner's bounded final error response. Explicit close, deactivation
            // and retiring an employee connection cancel both lifetimes.
            if (!finishInFlight || Employee) _cancelWorker ??= Lifetime.CancelAsync();
        }

        private async Task DisposeLifetimeAsync()
        {
            // The worker always requests a full stop before joining the reader.
            // No callback can delay signalling the other lifetime on the grain turn.
            try { await Task.WhenAll(_cancelStream!, _cancelWorker!); }
            catch (Exception) { /* A callback failure cannot undo cancellation. */ }
            lock (_stopLock)
            {
                _disposed = true;
                Lifetime.Dispose();
                NotificationLifetime.Dispose();
            }
        }
    }
}
