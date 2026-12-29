using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Orleans.Concurrency;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// Space-MCP (increment 1, Task 4): the per-session aggregator grain — one activation per
/// Streamable-HTTP MCP session, keyed by the server-generated <c>Mcp-Session-Id</c>
/// (<see cref="ISpaceMcpAggregatorGrain"/>'s <c>IGrainWithStringKey</c>).
///
/// <c>[Reentrant]</c>: a slow backend `tools/call` (Task 6) must not block this SAME session's
/// other concurrent calls — e.g. the HTTP responder's GET-SSE loop (Task 8) polling
/// <see cref="NextListChangedAsync"/>, or <see cref="OnDeliveryAsync"/> demuxing another
/// backend's response — from making progress on this grain's single-threaded turn.
///
/// Initialization publishes the member handle and its registration atomically
/// before installing the delivery leg. With the routing-table slot live, it discovers the Space's
/// Published MCP servers, opens a backend relay session for each GRANTED one via
/// <c>ISessionAdmission.AdmitAsync</c> with <c>ConsumerBindPolicy.ServerMinted</c> — Task 5:
/// concurrently, bounded by <see cref="MaxConcurrentBackendOpens"/> and independently timed out
/// per backend via <see cref="PerBackendTimeout"/>, so one slow/hung backend never stalls the
/// others (S9) — and registers a synthetic "request-access" stub tool for each UNGRANTED one
/// (<see cref="AggregateCatalog.SetUngranted"/>).
///
/// <see cref="DispatchAsync"/> handles <c>initialize</c> (cached result), notifications/responses
/// (→ <c>null</c>, 202), <c>tools/list</c> (→ the catalog, which already includes both granted
/// tools and Task 5's request-access stubs), and (Task 6) <c>tools/call</c> routing: a real tool
/// routes to its backend and the response is reframed under the external client's own id
/// (<see cref="HandleToolRouteAsync"/>); a <c>request-access__&lt;slug&gt;</c> call creates an
/// access request (<see cref="HandleRequestAccessRouteAsync"/>, N1: catches the
/// already-granted race). Resource/prompt catalogs, content requests, completions, and
/// subscriptions live in the Content partial. Unsupported methods return <c>-32601</c>.
///
/// <see cref="OnDeliveryAsync"/> (B1 plan-review correction, wired from Task 3's
/// <see cref="CallbackServerStreamWriter"/>): demuxes a delivered frame to the owning
/// <see cref="SpaceBackendSession"/> by relay <c>SessionId</c>; a close event faults that backend
/// and removes the live session. Its last known catalog survives transient availability loss so
/// the next tool call can reopen it; authorization-invalidating closes still remove it. ALL
/// grain-state mutation happens here, on the scheduler.
/// </summary>
[Reentrant]
public sealed partial class SpaceMcpAggregatorGrain(
    ISessionAdmission admission,
    SessionRoutingTable routingTable,
    IClusterClient clusterClient,
    IMetadataRepository repository,
    IGrainFactory grainFactory,
    SessionTerminator terminator,
    ILogger<SpaceMcpAggregatorGrain> logger,
    IMemberServicePolicy? memberPolicy = null,
    IHostApplicationLifetime? hub = null)
    : Grain, ISpaceMcpAggregatorGrain, IMemberActionReceiverGrain
{
    // Orleans waits for the calls that a grain is working on when the hub stops. A server may take
    // minutes to answer one, so every wait for a server ends with this.
    private CancellationToken HubStopping => hub?.ApplicationStopping ?? CancellationToken.None;

    /// <summary>MCP protocol versions this aggregator can echo back on <c>initialize</c> (N4) —
    /// mirrors the Global Constraint's accepted set exactly (Task 7 rejects anything else with
    /// a per-request <c>400</c>, independent of this echo choice).</summary>
    private static readonly HashSet<string> SupportedProtocolVersions =
        new(StringComparer.Ordinal) { "2025-06-18", "2025-03-26" };

    private const string DefaultProtocolVersion = "2025-06-18";

    /// <summary>S9 (Task 5): bounds how many backend opens run concurrently during
    /// <see cref="InitializeAsync"/>'s fan-out — a Space with many granted servers must not
    /// open unboundedly many relay sessions (and downstream subprocess/gRPC connections) all at
    /// once.</summary>
    internal const int MaxConcurrentBackendOpens = 8;

    /// <summary>S9 (Task 5): per-backend budget for the WHOLE open (admission + handshake +
    /// tools/list) — not just <see cref="SpaceBackendSession"/>'s own internal
    /// <c>SendRequestAsync</c> wait — so a backend that hangs during <c>ISessionAdmission.AdmitAsync</c>
    /// itself (which has no timeout of its own) is bounded too, not only a hung MCP reply.
    /// Forty seconds leaves room for the server-minted mobile wake window (30s) plus the MCP
    /// handshake. Individual handshake requests remain bounded by
    /// <see cref="SpaceBackendSession.HandshakeTimeout"/>.
    /// Mutable (not const) so integration tests can shrink it for a hung-backend scenario without
    /// burning 40 real seconds per run — mirrors <c>SessionAdmissionCharacterizationTests</c>'
    /// own <c>wakeWaitSeconds</c> override precedent; a bare static field is the pragmatic
    /// equivalent here since an Orleans-activated grain has no per-call constructor-injection
    /// seam. Safe as shared mutable state because this test assembly runs sequentially (no
    /// assembly-level parallelization) — tests must restore the default in a finally block.</summary>
    internal static TimeSpan PerBackendTimeout = TimeSpan.FromSeconds(40);

    /// <summary>Task 8: how long <see cref="NextListChangedAsync"/>'s slow path waits for a bump
    /// before returning the cursor unchanged (a keep-alive "nothing changed yet" heartbeat) — MUST
    /// stay well under Orleans' default 30s grain-call response timeout (plan-review correction
    /// N2), since this wait runs INSIDE a single <c>NextListChangedAsync</c> grain call the
    /// dispatcher's GET-SSE loop is awaiting; a wait too close to (or past) 30s risks the runtime
    /// timing out the call itself instead of returning cleanly. 15s gives a wide margin. Mutable
    /// (not const) so integration tests can shrink it — same test-shrink precedent as
    /// <see cref="PerBackendTimeout"/> and <see cref="ReconcileInterval"/>; restore the default in
    /// a <c>finally</c> block.</summary>
    internal static TimeSpan ListChangedHeartbeat = TimeSpan.FromSeconds(15);

    /// <summary>Task 8: how often the backstop reconcile timer (<see cref="_reconcileTimer"/>)
    /// re-runs <see cref="SpaceServerDiscovery.DiscoverAsync"/> to pick up a newly-approved grant
    /// (approval sends no frame of its own — this timer is the ONLY path that observes it; a
    /// revoke reaches <see cref="OnDeliveryAsync"/> synchronously between ticks and needs no timer;
    /// transient close is handled lazily by the next tool call). Mutable (not const) so integration tests can shrink it — same test-shrink precedent
    /// as <see cref="PerBackendTimeout"/>; restore the default in a <c>finally</c> block.</summary>
    internal static TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);

    private readonly AggregateCatalog _catalog = new();
    private readonly Dictionary<string, SpaceBackendSession> _backendsBySessionId = new();
    private readonly Dictionary<string, SpaceBackendSession> _backendsBySlug = new();
    // This grain is [Reentrant]: concurrent calls for one offline tool must share one admission /
    // APNs wake / handshake operation instead of opening duplicate relay sessions and pushes.
    // An admission still waiting on approval A cannot open a backend for approval B.
    private readonly Dictionary<(string ServerId, PersonalApproval? Approval), Task<SpaceMcpToolCallReason>> _backendOpenTasks = new();
    private readonly HashSet<string> _takenSlugs = new();
    // A cached catalog keeps its namespace while the publisher is temporarily offline. Without
    // this reservation, two same-name servers reconnecting in the opposite order can silently
    // swap namespaced tool names even though no tools/list change was announced.
    private readonly Dictionary<string, string> _reservedSlugsByServerId = new(StringComparer.Ordinal);

    private bool _initialized;
    private ConnectionId _syntheticConn;
    // Keep the exact registration even after Close. Its Cleanup can wait for OnDeliveryAsync
    // itself, so only observers outside the grain callback should ever await it.
    private SessionRoutingTable.AgentStreamRegistration? _delivery;

    private Func<Task>? _ownerDropConsumer;
    private SpaceMcpBinding? _binding;
    private string? _cachedInitializeResultJson;

    /// <summary>Concurrent initialize calls share one registration and backend fan-out.
    /// <see cref="AwaitWithResetOnFailureAsync"/> allows owner retries on failure.
    /// A failed member initialization permanently invalidates this activation.</summary>
    private Task<string>? _initializeTask;

    /// <summary>MUST-FIX 1 (adversarial review, second pass, BLOCKER): flips true at the very
    /// start of <see cref="TerminateAsync"/> and <see cref="OnDeactivateAsync"/> — BEFORE either
    /// does anything else, including any await. Closes the race where <see cref="TerminateAsync"/>
    /// snapshots <see cref="_backendsBySessionId"/> while a granted backend is still inside
    /// <c>admission.AdmitAsync</c> (node-wake can take seconds): that backend is absent from the
    /// snapshot, so <see cref="TerminateAsync"/>'s teardown loop never touches its relay session,
    /// yet the backend can still complete admission/handshake and get indexed/cataloged AFTER
    /// teardown already ran — leaking its publisher-side relay session forever. <see cref="OpenBackendAsync"/>
    /// re-checks this flag at two points (see its own comments) and terminates rather than
    /// indexing/cataloging once it is true.</summary>
    private bool _tornDown;

    // Task 6: kept alongside _binding (which only stores the string projection for
    // GetBindingAsync) so DispatchAsync's "tools/call request-access__<slug>" branch can call
    // ISpaceGrain.CreateAccessRequestAsync with the real typed identity/Space this session was
    // initialized with, without re-deriving or re-parsing them from _binding's strings.
    private ConsumerId _consumerIdentity;
    private SpaceId _spaceId;

    // Task 8: kept alongside _consumerIdentity/_spaceId for the same reason — ReconcileAsync's
    // periodic re-discovery needs a full SpaceMcpSessionContext to call OpenBackendBoundedAsync
    // exactly the way InitializeCoreAsync's own fan-out does, and ctx.Owner is not otherwise
    // retained anywhere on this grain.
    private UserId _owner;

    /// <summary>Task 8 (GET-SSE <c>list_changed</c> watch): monotonically increasing —
    /// incremented once per <see cref="BumpListChanged"/> call. <see cref="NextListChangedAsync"/>'s
    /// fast path compares a caller's <c>knownCursor</c> against this value; the dispatcher's
    /// GET-SSE loop only emits a <c>notifications/tools/list_changed</c> event when it observes a
    /// STRICTLY GREATER value than the one it already knows about.</summary>
    private long _listChangedCursor;
    // Last catalog state represented by the cursor/initial tools list. A lazy reconnect can
    // refresh schemas while opening a cached backend; compare against this snapshot so a real
    // change emits list_changed exactly once, while an identical reconnect stays silent.
    private string _announcedToolsListJson = "";

    /// <summary>Task 8: the "next bump" signal <see cref="NextListChangedAsync"/>'s slow path
    /// awaits (bounded by <see cref="ListChangedHeartbeat"/>). <see cref="BumpListChanged"/> swaps
    /// this to a FRESH instance before completing the old one — see that method's own doc comment
    /// for why this order never loses a waiter. <c>RunContinuationsAsynchronously</c> so
    /// completing it never runs a waiter's continuation inline on this (the bumping call's) turn.</summary>
    private TaskCompletionSource _cursorBump = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Task 8 backstop timer: re-runs <see cref="SpaceServerDiscovery.DiscoverAsync"/> on
    /// <see cref="ReconcileInterval"/> and reconciles this session's open backends/catalog against
    /// it — the ONLY path that picks up a newly-APPROVED grant (approval sends no frame of its own;
    /// the sync <see cref="OnDeliveryAsync"/> close-path handles revocation immediately
    /// between ticks). Registered at the end of <see cref="InitializeCoreAsync"/> (after the first
    /// fan-out already opened everything granted at that point); disposed in
    /// <see cref="TerminateAsync"/>/<see cref="OnDeactivateAsync"/> so no timer survives this
    /// activation's own teardown.</summary>
    private IGrainTimer? _reconcileTimer;

    /// <summary>Task 8: true while a <see cref="ReconcileAsync"/> tick is already in flight —
    /// checked (and set) SYNCHRONOUSLY at the very start of <see cref="ReconcileTimerCallbackAsync"/>,
    /// before any await, so a second timer tick firing while a slow reconcile (many concurrent
    /// admits) is still running on this <c>[Reentrant]</c> grain simply no-ops and retries next
    /// tick, rather than running two overlapping reconciles that could race each other's
    /// open/close decisions against the same backend.</summary>
    private bool _reconciling;

    /// <summary>Task 8: the ungranted server ids <see cref="AggregateCatalog.SetUngranted"/> was
    /// last called with (by <see cref="InitializeCoreAsync"/> or a prior <see cref="ReconcileAsync"/>
    /// tick) — kept so a tick can tell whether the ungranted SET actually changed (mirrors the CLI
    /// <c>SpaceWatcher.ComputeDiff</c>'s own <c>UngrantedAdded</c>/<c>UngrantedRemoved</c> check)
    /// instead of unconditionally rebuilding the catalog and bumping <see cref="_listChangedCursor"/>
    /// on every tick even when nothing changed.</summary>
    private HashSet<string> _ungrantedServerIds = new();

    public Task<string> InitializeAsync(SpaceMcpSessionContext ctx, string clientInitializeJson)
    {
        if (ctx.Member is not null)
            throw new InvalidOperationException("Member initialization requires the member RPC.");
        return BeginInitializeAsync(ctx, clientInitializeJson);
    }

    public Task<string> InitializeMemberAsync(SpaceMcpSessionContext ctx, MemberServicePin member, string clientInitializeJson,
        CancellationToken cancellationToken = default)
    {
        if (ctx.Member is not null || member is null)
            throw new InvalidOperationException("Invalid member initialization.");
        cancellationToken.ThrowIfCancellationRequested();
        return BeginInitializeAsync(ctx with { Member = member }, clientInitializeJson, cancellationToken);
    }

    private SpaceMcpSessionContext? _initializeContext;

    private Task<string> BeginInitializeAsync(SpaceMcpSessionContext ctx, string clientInitializeJson, CancellationToken ct = default)
    {
        if (_tornDown || _memberInvalidated || _initializeContext is { } original && original != ctx)
            throw new InvalidOperationException("Session authority cannot change.");
        _initializeContext = ctx;
        if (_initializeTask is { } inFlight)
            return ValidateInitializeResultAsync(inFlight, ctx, ct);
        var task = InitializeCoreAsync(ctx, clientInitializeJson, ct);
        _initializeTask = task;
        return ValidateInitializeResultAsync(AwaitWithResetOnFailureAsync(task), ctx, ct);
    }

    private async Task<string> ValidateInitializeResultAsync(Task<string> task, SpaceMcpSessionContext ctx, CancellationToken ct)
    {
        var result = await task;
        ct.ThrowIfCancellationRequested();
        if (_initializeContext != ctx || ctx.Member is { } pin &&
            (_tornDown || await ResolveMemberTargetAsync(pin.ServerId, ct) is null))
            throw new InvalidOperationException("Session authority is unavailable.");
        return result;
    }

    private async Task<string> AwaitWithResetOnFailureAsync(Task<string> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            // Reset so a later retry can re-init instead of wedging every future call on this
            // activation behind a permanently faulted memoized task.
            if (_initializeContext?.Member is not null) InvalidateMemberLocal();
            else if (!_initialized) await CleanupOwnerRegistrationAsync();
            _initializeTask = null;
            throw;
        }
    }

    private async Task<string> InitializeCoreAsync(SpaceMcpSessionContext ctx, string clientInitializeJson, CancellationToken ct)
    {
        // Defensive fallback to avoid replacing the delivery leg or reopening backends
        // if the initialization task is no longer memoized.
        if (_initialized)
            return _cachedInitializeResultJson ?? (ctx.Member is null
                ? BuildInitializeResultJson(DefaultProtocolVersion)
                : throw new InvalidOperationException("Incomplete member initialization."));

        _binding = new SpaceMcpBinding(ctx.ConsumerIdentity.Value, ctx.SpaceId.Value) { Member = ctx.Member };
        _consumerIdentity = ctx.ConsumerIdentity;
        _spaceId = ctx.SpaceId;
        _owner = ctx.Owner;
        if (ctx.Member is not null && await ResolveMemberTargetAsync(ctx.Member.ServerId, ct) is null)
            throw new InvalidOperationException("Session authority is unavailable.");
        if (_tornDown) throw new InvalidOperationException("Session has ended.");
        var handle = this.GetPrimaryKeyString();
        _syntheticConn = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
        var receiver = ctx.Member is { } member ? await ReserveMemberHandleAsync(member, handle, ct) : null;

        // A member reservation already published the index entry. Sending
        // another registration to the in-memory owner index would allow a late
        // message to recreate it after a withdrawal or process exit.
        if (ctx.Member is { } pin)
        {
            if (receiver is null) throw new InvalidOperationException("Missing member registration.");
            await StartMemberReceiverAsync(receiver, ct);
            // Only the original routing entry can confirm a successful drain.
            // A start interrupted before registration remains unresolved.
            ct.ThrowIfCancellationRequested();
            var target = await ResolveMemberTargetAsync(pin.ServerId, ct);
            ct.ThrowIfCancellationRequested();
            if (_tornDown || _memberInvalidated || Member != pin || target is null)
                throw new InvalidOperationException("Session has ended.");
        }
        else
        {
            var registry = GrainFactory.GetGrain<ISpaceMcpConsumerSessionsGrain>(ctx.ConsumerIdentity.Value);
            await registry.RegisterAsync(handle);
            // A teardown during registration cannot see a not-yet-installed index entry.
            // Arm compensation before checking teardown so failed setup also removes it.
            _ownerDropConsumer = () => registry.UnregisterAsync(handle);
            if (_tornDown) throw new InvalidOperationException("Session has ended.");
        }

        // Both kinds of Space session use the same synthetic address namespace. Capture the
        // exact, initially empty receiver before subscribe can yield to teardown or replacement.
        CallbackServerStreamWriter writer = receiver is { AcceptsActionReplies: true }
            ? new MemberActionCallbackServerStreamWriter(grainFactory, handle, logger)
            : new CallbackServerStreamWriter(grainFactory, handle, logger);
        var delivery = _delivery = receiver is null
            ? routingTable.BeginSpaceStreamRegistration(_syntheticConn, writer, ct)
            : routingTable.BeginMemberStreamRegistration(_syntheticConn, writer, ct, receiver);
        await delivery.Registered;
        ct.ThrowIfCancellationRequested();
        // Registered also succeeds for a superseded, disposed subscription. Policy can yield again.
        if (_tornDown || !delivery.IsActive || ctx.Member is { } currentPin &&
            (!HasActiveMemberDelivery(currentPin) || await ResolveMemberTargetAsync(currentPin.ServerId, ct) is null
                || !HasActiveMemberDelivery(currentPin)))
            throw new InvalidOperationException("Session has ended.");
        ct.ThrowIfCancellationRequested();
        _initialized = true;

        var servers = await DiscoverForSessionAsync(ct);
        ct.ThrowIfCancellationRequested();

        // Task 5 (S9): bounded-concurrency fan-out — MaxConcurrentBackendOpens caps how many
        // backend opens run at once; each is independently bounded by PerBackendTimeout so one
        // slow/hung backend can never stall (or indefinitely delay) InitializeAsync over the
        // others'. Per-session catalog (SF-9) — this._catalog is never shared across activations.
        using var semaphore = new SemaphoreSlim(MaxConcurrentBackendOpens);
        var grantedServers = servers.Where(s => s.Granted).ToList();
        var openTasks = grantedServers.Select(server => OpenBackendBoundedAsync(server, ctx, semaphore, ct)).ToList();
        await Task.WhenAll(openTasks);
        ct.ThrowIfCancellationRequested();

        // Preserve successful completion of an owner's already-started fan-out
        // racing teardown. Do not recreate a catalog or timer on the closed grain.
        if (_tornDown && ctx.Member is null)
            return BuildInitializeResultJson(ExtractEchoProtocolVersion(clientInitializeJson));
        if (_tornDown || _memberInvalidated) throw new InvalidOperationException("Session has ended.");

        var ungrantedServers = servers
            .Where(s => !s.Granted)
            .Select(s => new ServerDescriptor(s.Id.Value, s.DisplayName))
            .ToList();
        _catalog.SetUngranted(ungrantedServers);
        // Task 8: seed the diff baseline so the FIRST reconcile tick only reports a change if the
        // ungranted set actually moved since this initial snapshot, not unconditionally.
        _ungrantedServerIds = ungrantedServers.Select(s => s.Id).ToHashSet();
        _announcedToolsListJson = _catalog.ToolsListJson();
        RememberContentSnapshot();

        var protocolVersion = ExtractEchoProtocolVersion(clientInitializeJson);
        _cachedInitializeResultJson = Member is null
            ? BuildInitializeResultJson(protocolVersion) : BuildMemberInitializeResultJson(protocolVersion);

        // Task 8: register the backstop reconcile timer AFTER the first fan-out above has already
        // opened everything granted at initialize time — the timer only ever needs to react to
        // CHANGES from this snapshot onward, never to the initial state itself. Deliberately the
        // LAST thing this method does, so a failure anywhere above (caught by
        // AwaitWithResetOnFailureAsync, which resets _initializeTask for a retry) never leaves a
        // timer registered against a half-initialized activation.
        _reconcileTimer = this.RegisterGrainTimer(
            ReconcileTimerCallbackAsync, ReconcileInterval, ReconcileInterval);

        return _cachedInitializeResultJson;
    }

    private async Task OpenBackendBoundedAsync(BackendServer server, SpaceMcpSessionContext ctx, SemaphoreSlim semaphore,
        CancellationToken ct = default)
    {
        await semaphore.WaitAsync(ct);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, HubStopping);
            cts.CancelAfter(PerBackendTimeout);
            await EnsureBackendOpenAsync(server, ctx, cts.Token);
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>
    /// Opens at most one relay session per server and approval. The activation is reentrant, so multiple tool
    /// calls can arrive while admission is awaiting a mobile wake; every caller joins the same
    /// task and observes its outcome and any resulting live backend.
    /// </summary>
    private async Task<(SpaceBackendSession? Backend, SpaceMcpToolCallReason Reason)> EnsureBackendOpenAsync(
        BackendServer server,
        SpaceMcpSessionContext ctx,
        CancellationToken ct)
    {
        if (_tornDown || ctx.Member != Member || Member is null && server.Approval is null
            || Member is not null && await ResolveMemberTargetAsync(server.Id.Value, ct) is null)
            return (null, SpaceMcpToolCallReason.GrantUnavailable);
        var live = FindLiveBackend(server.Id.Value);
        if (live is not null)
            return live.Approval == server.Approval
                ? (live, SpaceMcpToolCallReason.Completed) : (null, SpaceMcpToolCallReason.GrantUnavailable);

        // Release any dead entry's slug/session before a new open computes its namespace.
        var dead = _backendsBySlug.Values
            .FirstOrDefault(b => b.ServerId == server.Id.Value && !b.IsAlive);
        if (dead is not null)
            EvictDeadBackendLocal(dead);

        var key = (server.Id.Value, server.Approval);
        if (!_backendOpenTasks.TryGetValue(key, out var openTask))
        {
            openTask = OpenBackendAsync(server, ctx, ct);
            _backendOpenTasks[key] = openTask;
        }

        SpaceMcpToolCallReason reason;
        try
        {
            reason = await openTask;
        }
        finally
        {
            if (_backendOpenTasks.TryGetValue(key, out var current)
                && ReferenceEquals(current, openTask))
            {
                _backendOpenTasks.Remove(key);
            }
        }

        var backend = FindLiveBackend(server.Id.Value);
        if (backend is not null && backend.Approval != server.Approval)
            return (null, SpaceMcpToolCallReason.GrantUnavailable);
        if (backend is null && reason == SpaceMcpToolCallReason.Completed)
            reason = SpaceMcpToolCallReason.BackendUnavailable;
        return (backend, reason);
    }

    private SpaceBackendSession? FindLiveBackend(string serverId) =>
        _backendsBySlug.Values.FirstOrDefault(b => b.ServerId == serverId && b.IsAlive);

    private string ReserveSlug(BackendServer server)
    {
        if (_reservedSlugsByServerId.TryGetValue(server.Id.Value, out var existing))
            return existing;

        var slug = ToolNamespacer.UniqueSlug(server.DisplayName, server.Id.Value, _takenSlugs);
        _reservedSlugsByServerId[server.Id.Value] = slug;
        return slug;
    }

    private void ReleaseReservedSlug(string serverId)
    {
        if (_reservedSlugsByServerId.Remove(serverId, out var slug))
            _takenSlugs.Remove(slug);
    }

    private void ReleaseReservedSlugIfUncataloged(string serverId)
    {
        if (!_catalog.HasGrantedServer(serverId) && !_backendsBySessionId.Values.Any(b => b.ServerId == serverId))
            ReleaseReservedSlug(serverId);
    }

    // Always carry the registration selected before admission across the await. A new
    // activation at the same connection address must never inherit an earlier admission.
    private bool TryBindBackend(SessionRoutingTable.AgentStreamRegistration delivery, SpaceBackendSession backend)
    {
        if (_tornDown || _memberInvalidated || !ReferenceEquals(_delivery, delivery)
            || string.IsNullOrWhiteSpace(backend.SessionId) || _backendsBySessionId.ContainsKey(backend.SessionId)
            || !delivery.TryBindBackend(backend.SessionId)) return false;
        // Index in the same grain turn, before the handshake needs to receive its own replies.
        _backendsBySessionId.Add(backend.SessionId, backend);
        return true;
    }

    private void RemoveBackendLocal(SpaceBackendSession backend)
    {
        if (!_backendsBySessionId.TryGetValue(backend.SessionId, out var current) || !ReferenceEquals(current, backend))
            return;
        if (_memberToolWitness?.Scope.SessionId == backend.SessionId) _memberToolWitness = null;
        backend.RetireActions();
        _delivery?.UnbindBackend(backend.SessionId);
        _backendsBySessionId.Remove(backend.SessionId);
        if (_backendsBySlug.TryGetValue(backend.Slug, out current) && ReferenceEquals(current, backend))
            _backendsBySlug.Remove(backend.Slug);
    }

    private async Task<SpaceMcpToolCallReason> OpenBackendAsync(
        BackendServer server, SpaceMcpSessionContext ctx, CancellationToken ct)
    {
        var reopening = server.Approval is not null && _catalog.ApprovalFor(server.Id.Value) == server.Approval;
        if (ctx.Member is { } pin && !HasActiveMemberDelivery(pin))
        {
            InvalidateMemberLocal();
            return SpaceMcpToolCallReason.GrantUnavailable;
        }
        if (_delivery is not { IsActive: true } delivery)
            return SpaceMcpToolCallReason.BackendUnavailable;
        var principal = new ConsumerPrincipal(
            ctx.ConsumerIdentity,
            ctx.SpaceId,
            _syntheticConn,
            SessionAdmission.AggregatorSentinelNodeId,
            null,
            ConsumerBindPolicy.ServerMinted,
            "Connected MCP client")
        {
            Member = ctx.Member,
            MemberHandle = ctx.Member is null ? null : this.GetPrimaryKeyString(),
            ExpectedGrantId = server.Approval?.Id,
        };

        AdmissionResult result;
        try
        {
            result = await admission.AdmitAsync(server.Id, principal, ct);
        }
        catch (Exception ex)
        {
            // Catches OperationCanceledException (PerBackendTimeout elapsed) too — a hung/slow
            // admission must never propagate out of Task.WhenAll and fail every OTHER backend's
            // open along with it. This backend's tools are simply absent from the catalog.
            logger.LogWarning(ex, "Space-MCP: admission failed/timed-out for backend serverId={ServerId}", server.Id.Value);
            return SpaceMcpToolCallReason.BackendUnavailable;
        }

        if (result is not AdmissionResult.Opened opened)
        {
            // Admission rechecks permissions independently of discovery. A missing grant
            // and an unavailable publisher share the same wire response at the Space boundary.
            logger.LogInformation(
                "Space-MCP: backend not opened serverId={ServerId} result={ResultType}",
                server.Id.Value, result.GetType().Name);
            if (result is AdmissionResult.Pending
                || (result is AdmissionResult.Denied denied
                    && string.Equals(denied.Reason, KoratError.Message(KoratErrorCode.AccessDenied), StringComparison.Ordinal)))
            {
                return SpaceMcpToolCallReason.GrantUnavailable;
            }

            return SpaceMcpToolCallReason.BackendUnavailable;
        }

        // An admission may finish after teardown's snapshot of live backends. From here on,
        // every unsuccessful open must also terminate the relay, even on cancellation.
        var sessionId = opened.SessionId.Value;
        if (string.IsNullOrWhiteSpace(sessionId)) return SpaceMcpToolCallReason.BackendUnavailable;
        SpaceBackendSession? backend = null;
        var cataloged = false;
        try
        {
            if (ctx.Member is null && (server.Approval is null || opened.AdmittedGrantId != server.Approval.Id
                || reopening && _catalog.ApprovalFor(server.Id.Value) != server.Approval))
                return SpaceMcpToolCallReason.GrantUnavailable;
            if (_tornDown || ctx.Member != Member
                || Member is not null && await ResolveMemberTargetAsync(server.Id.Value, ct) is null
                || ct.IsCancellationRequested)
                return SpaceMcpToolCallReason.BackendUnavailable;

            var slug = ReserveSlug(server);
            Func<CancellationToken, Task<MemberToolWorkerStamp?>>? readWorkerStamp = ctx.Member is { } member
                ? token => grainFactory.GetGrain<IHttpMcpProxyGrain>(member.ServerId)
                    .ReadMemberToolStampAsync(sessionId, principal.AgentConnectionId.Value, member.ActivationId, member.GrantId, token)
                : null;
            backend = new SpaceBackendSession(
                routingTable, SessionAdmission.AggregatorSentinelNodeId, server.Id.Value, slug, sessionId,
                Member is null ? null : (method, parameters, token) => AuthorizeMemberSendAsync(server.Id.Value, method, parameters, token))
            {
                Approval = server.Approval,
                ReadWorkerStamp = readWorkerStamp,
                ToolWatch = ctx.Member is { } observed && memberPolicy is MemberServicePolicy { ToolObserver: { } observer }
                    ? new MemberToolWatch(observer, new(observed, _consumerIdentity, sessionId, Guid.NewGuid()), readWorkerStamp)
                    : null,
                AuthorizePersonal = Member is null ? token => AuthorizePersonalFrameAsync(backend!, token) : null,
            };
            backend.Notification += (method, parameters) => OnBackendNotification(backend, method, parameters);
            if (!TryBindBackend(delivery, backend)) return SpaceMcpToolCallReason.BackendUnavailable;

            await backend.InitializeAsync(ct);
            if (!IsCurrentBackend(backend)) return SpaceMcpToolCallReason.BackendUnavailable;
            var read = BeginMemberToolRead();
            var listing = await backend.ReadToolListingAsync(read is not null, ct);
            if (Member is null) await backend.ListContentAsync(ct);

            // A close, replacement or teardown can interleave with the handshake or final grant check.
            if (!IsCurrentBackend(backend)) return SpaceMcpToolCallReason.BackendUnavailable;
            var granted = await IsServerGrantedAsync(backend.ServerId, backend.Approval, ct);
            if (!IsCurrentBackend(backend) || !delivery.IsActive || ct.IsCancellationRequested)
                return SpaceMcpToolCallReason.BackendUnavailable;
            if (!granted || reopening && _catalog.ApprovalFor(backend.ServerId) != backend.Approval)
                return SpaceMcpToolCallReason.GrantUnavailable;

            if (Member is null) _content.SetServer(server.Id.Value, slug, backend.Resources, backend.ResourceTemplates, backend.Prompts);
            if (!PublishTools(read, backend, server.DisplayName, listing))
                return SpaceMcpToolCallReason.BackendUnavailable;
            _backendsBySlug[slug] = backend;
            StartRestoreSubscriptions(backend);
            cataloged = true;
            return SpaceMcpToolCallReason.Completed;
        }
        catch (BackendApprovalUnavailableException)
        {
            return SpaceMcpToolCallReason.GrantUnavailable;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Space-MCP: backend open failed/timed-out serverId={ServerId}", server.Id.Value);
            return SpaceMcpToolCallReason.BackendUnavailable;
        }
        finally
        {
            if (!cataloged)
            {
                if (backend is not null)
                {
                    RemoveBackendLocal(backend);
                    backend.OnClosed("backend open failed or timed out");
                    ReleaseReservedSlugIfUncataloged(server.Id.Value);
                }

                // Admission mints unique IDs. If it repeats a live one, terminating by ID
                // would close the incumbent. A distinct failed open always needs real teardown.
                if (!_backendsBySessionId.ContainsKey(sessionId))
                {
                    try
                    {
                        await terminator.TerminateSessionAsync(
                            opened.SessionId, SessionCloseReason.ServerUnavailable, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Space-MCP: failed to terminate backend after unsuccessful open serverId={ServerId}",
                            server.Id.Value);
                    }
                }
            }
        }
    }

    /// <summary>Task 8: the <see cref="_reconcileTimer"/> callback. Guards re-entrancy
    /// SYNCHRONOUSLY (before any await) against a slow reconcile still running when the next tick
    /// fires — see <see cref="_reconciling"/>'s own doc comment — and against a tick firing on an
    /// already-torn-down activation (the timer is disposed in <see cref="TerminateAsync"/>/
    /// <see cref="OnDeactivateAsync"/>, but a tick already queued before that Dispose() call could
    /// still be sitting in the scheduler). Never lets an exception from <see cref="ReconcileAsync"/>
    /// escape — a bad tick must not crash the timer or this activation; it simply retries next
    /// tick.</summary>
    private async Task ReconcileTimerCallbackAsync(CancellationToken ct)
    {
        if (_tornDown || _reconciling)
            return;

        _reconciling = true;
        try
        {
            await ReconcileAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Space-MCP: reconcile tick failed sessionId={SessionId}", this.GetPrimaryKeyString());
        }
        finally
        {
            _reconciling = false;
        }
    }

    /// <summary>Task 8 backstop: re-runs <see cref="SpaceServerDiscovery.DiscoverAsync"/> and
    /// diffs it against this session's CURRENT open backends / ungranted-stub set — server-side
    /// port of the CLI's own <c>SpaceWatcher.ReconcileAsync</c> polling shape, adapted to this
    /// grain's per-slug/per-session dictionaries instead of a <c>SpaceSnapshot</c> value type.
    ///
    /// This is the ONLY path that reacts to a newly-APPROVED grant — approval sends no frame of
    /// its own, unlike revoke, which reaches <see cref="OnDeliveryAsync"/> synchronously
    /// between ticks (SF-6) and need no timer. Symmetrically, this also backstops the REMOVE side
    /// (a server un-published or a grant that went inactive by some path other than the
    /// synchronous revoke-close, e.g. direct DB state drift) — same "granted but no open backend"
    /// / "backend open but no longer granted" diff either way.
    ///
    /// Reentrancy: <see cref="ReconcileTimerCallbackAsync"/> already guarantees only one tick runs
    /// at a time and that none runs post-teardown. Within a tick, every dictionary is snapshotted
    /// (<c>.ToList()</c>/<c>.ToHashSet()</c>) before any await, and <see cref="_tornDown"/> is
    /// re-checked after the one await that can race a concurrent <see cref="TerminateAsync"/>
    /// (discovery itself) — opens beyond that point are safe by construction because
    /// <see cref="OpenBackendAsync"/>'s pre- and post-handshake checks already handle a
    /// <see cref="_tornDown"/> flip landing mid-open.</summary>
    private async Task ReconcileAsync(CancellationToken ct)
    {
        if (_tornDown)
            return;

        IReadOnlyList<BackendServer> servers;
        try
        {
            servers = await DiscoverForSessionAsync(ct);
        }
        catch (Exception ex)
        {
            // Transient discovery failure (DB hiccup, grain call failure) — never let a bad tick
            // crash the timer; the next tick retries from scratch (mirrors SpaceWatcher.RunAsync's
            // own "a transient discovery/reconcile failure must not kill the watcher").
            logger.LogWarning(ex, "Space-MCP: reconcile discovery failed sessionId={SessionId}", this.GetPrimaryKeyString());
            return;
        }

        // Re-check AFTER the only await above that could race a concurrent TerminateAsync/
        // OnDeactivateAsync — this activation may have torn down entirely while discovery was
        // in flight. Nothing below is safe to run against a torn-down activation's dictionaries.
        if (_tornDown)
            return;

        var changed = false;

        // MUST-FIX 3 part 2 (adversarial review, third pass): backstop dead-backend sweep. A
        // backend can mark itself dead OUTSIDE the synchronous OnDeliveryAsync close-path (this
        // session's own enc≠0 fail-closed guard, or an undeliverable SendLineAsync mid a
        // concurrent tools/call — MUST-FIX 3 part 1's own doc comment) — without this sweep such
        // a backend stays indexed in _backendsBySlug/_backendsBySessionId FOREVER: a permanent
        // zombie whose calls can never enter the lazy reopen path. Sweeping HERE makes the live
        // backend snapshot accurate. Its cached tool definitions deliberately remain: temporary
        // availability loss is not a tools/list change, and the next call reopens on demand.
        var deadBackends = _backendsBySlug.Values.Where(b => !b.IsAlive).ToList();
        foreach (var dead in deadBackends)
            EvictDeadBackendLocal(dead);

        var grantedServers = servers.Where(s => s.Granted).ToList();
        var grantedServerIds = grantedServers.Select(s => s.Id.Value).ToHashSet();

        // A replacement can keep the same server ID, display name and definition.
        // Discard the old connection and its cached tools before deciding what to open.
        if (Member is null)
        {
            foreach (var server in grantedServers)
            {
                var id = server.Id.Value;
                if (_catalog.ApprovalFor(id) is { } previous && previous != server.Approval)
                    changed |= WithdrawPersonalCatalog(id, previous, keepSlug: true);
            }
        }

        // Snapshot BEFORE any await below — this grain is [Reentrant]; OnDeliveryAsync (a
        // concurrent sync revoke-close) or another interleaved call could mutate
        // _backendsBySlug while this tick is suspended at an await otherwise.
        var openServerIds = _backendsBySlug.Values.Select(b => b.ServerId).ToHashSet();

        // (a) Newly granted servers that have never produced a catalog — open them via the SAME
        // bounded-concurrency path InitializeCoreAsync's own fan-out uses. A temporarily offline
        // server WITH a cached catalog is excluded unless it has active resource subscriptions:
        // those explicitly request a continuing watch. Otherwise the first call owns the
        // wake/reopen instead of spending silent-push budget while nobody is using the server.
        var toOpen = grantedServers
            .Where(s => !openServerIds.Contains(s.Id.Value)
                && (_memberToolsDirty || !_catalog.HasGrantedServer(s.Id.Value) || _subscriptions.Keys.Any(k => k.ServerId == s.Id.Value)))
            .ToList();
        if (toOpen.Count > 0)
        {
            var openCtx = new SpaceMcpSessionContext(_consumerIdentity, _spaceId, _owner) { Member = Member };
            using var semaphore = new SemaphoreSlim(MaxConcurrentBackendOpens);
            var openTasks = toOpen.Select(server => OpenBackendBoundedAsync(server, openCtx, semaphore)).ToList();
            await Task.WhenAll(openTasks);

            // OpenBackendAsync only ever indexes/catalogs a backend on genuine success (its own
            // _tornDown/IsAlive checkpoints drop anything else) — a server actually present in
            // _backendsBySlug now that wasn't in the pre-open snapshot proves a real open landed,
            // exactly like SpaceWatcher's own "committed only actually-open granted servers"
            // comment. A failed/denied/timed-out open leaves that server absent — retried next
            // tick automatically, same retry-by-omission behavior as the CLI reference.
            if (toOpen.Any(s => _backendsBySlug.Values.Any(b => b.ServerId == s.Id.Value)))
                changed = true;
        }

        // (b) Open backends whose server is no longer granted (revoked/unpublished/deleted by a
        // path other than the synchronous OnDeliveryAsync close) — terminate + evict. A backend
        // already evicted by a racing OnDeliveryAsync close-path simply won't appear in this
        // snapshot's re-lookup below, so it's never double-counted or double-bumped.
        //
        // Bonus fix (adversarial review, third pass — discovered empirically while building
        // MUST-FIX 3's own test, not itself one of the review's findings): this loop used to
        // AWAIT terminator.TerminateSessionAsync inline, same as EvictDeadBackendLocal originally
        // did — and carries the EXACT SAME self-notify hazard EvictDeadBackendLocal's own doc
        // comment documents (every backend's "agent" side is bound to THIS activation, so
        // terminating one loops back through a fresh nested OnDeliveryAsync call on this same
        // activation). Left un-fixed, a reconcile tick landing on this branch (a server
        // unpublished/de-granted by a path OTHER than the synchronous revoke-close — e.g. direct
        // DB state drift, the scenario this backstop exists for) would stall THIS reconcile tick
        // for the same ~30s before the identity-recheck/eviction below could even run — during
        // which _reconciling stays true, blocking every other tick. Fired-and-forgotten below,
        // like EvictDeadBackendLocal, for the same reason.
        var toClose = _backendsBySlug.Values.Where(b => !grantedServerIds.Contains(b.ServerId)).ToList();
        foreach (var backend in toClose)
        {
            // Re-check identity (not just presence) before mutating: this grain is [Reentrant], so
            // a concurrent OnDeliveryAsync close-path for this SAME backend could have already
            // evicted it (and even let a brand-new backend claim the same slug, in principle)
            // between this snapshot and now. Only tear down OUR OWN snapshot's entry.
            if (_backendsBySlug.TryGetValue(backend.Slug, out var current) && ReferenceEquals(current, backend))
            {
                RemoveBackendLocal(backend);
                ReleaseReservedSlug(backend.ServerId);
                _catalog.RemoveGranted(backend.ServerId);
                RemoveContent(backend.ServerId);
                backend.OnClosed("no longer granted (reconcile backstop)");
                changed = true;
            }

            _ = TerminateBackendBestEffortAsync(backend, SessionCloseReason.Revoked);
        }

        // A revoked/unpublished server may already be offline and therefore absent from
        // _backendsBySlug, so the live-backend close loop above cannot see it. Prune every stale
        // cached catalog against the authoritative discovery snapshot as a fail-closed backstop.
        foreach (var serverId in _reservedSlugsByServerId.Keys
                     .Where(id => !grantedServerIds.Contains(id))
                     .ToList())
        {
            ReleaseReservedSlug(serverId);
        }
        if (_catalog.RemoveGrantedExcept(grantedServerIds))
            changed = true;
        _content.RemoveExcept(grantedServerIds);
        foreach (var serverId in _subscriptions.Keys.Select(k => k.ServerId).Distinct().ToArray())
            if (!grantedServerIds.Contains(serverId)) RemoveContent(serverId);

        StartDirtyCatalogRefreshes(ct);
        foreach (var backend in _backendsBySlug.Values.ToArray()) StartRestoreSubscriptions(backend);

        // (c) Ungranted-stub set changed — refresh the request-access catalog entries. Diffed
        // against _ungrantedServerIds (not unconditionally rebuilt) so a tick where nothing about
        // the ungranted set moved doesn't spuriously bump the cursor.
        var ungrantedServers = servers
            .Where(s => !s.Granted)
            .Select(s => new ServerDescriptor(s.Id.Value, s.DisplayName))
            .ToList();
        var newUngrantedServerIds = ungrantedServers.Select(s => s.Id).ToHashSet();
        if (!newUngrantedServerIds.SetEquals(_ungrantedServerIds))
        {
            _catalog.SetUngranted(ungrantedServers);
            _ungrantedServerIds = newUngrantedServerIds;
            changed = true;
        }

        // N11 (adversarial review, cosmetic): one more _tornDown check right before the final
        // mutation this method performs — a concurrent TerminateAsync/OnDeactivateAsync could
        // have completed during any of the awaits above (the dead-backend sweep's terminate
        // calls, the toOpen fan-out, the toClose terminate calls). Bumping the cursor of an
        // already-torn-down activation's catalog is harmless (nothing is listening any more) but
        // pointless — tidy, not load-bearing.
        if (_tornDown)
            return;

        if (changed)
            BumpListChanged();
        else
            AnnounceContentChanges();
    }

    public async Task<string?> DispatchAsync(string jsonRpc)
    {
        JsonRpcMessage msg;
        try
        {
            msg = JsonRpcMessage.Parse(jsonRpc);
        }
        catch
        {
            return JsonRpcMessage.Error(null, -32700, "Parse error.");
        }

        try
        {
            if (Member is not null)
                return await DispatchMemberAsync(msg);
            if (msg.Method == "initialize")
                // SF-5(a): the pre-fix code returned the bare cached result with no jsonrpc/id
                // envelope — not a valid JSON-RPC response on its own. Wrap it under THIS
                // request's id (InitializeAsync's OWN direct return stays a bare result — Task
                // 7's HTTP responder wraps that one; this is DispatchAsync's separate re-ask
                // path, e.g. a client that calls initialize twice on the same session).
                return _cachedInitializeResultJson is null
                    ? JsonRpcMessage.Error(msg.Id, -32002, "not initialized")
                    : JsonRpcMessage.Result(msg.Id, _cachedInitializeResultJson);

            if (msg.Id is null)
                // Notification (e.g. notifications/initialized) or a stray response — 202, no body.
                return null;

            // SF-5(b): a JSON-RPC *response* (id present, no method) must not fall through to
            // "Method not found" below — treat it like a notification (202, no body).
            if (msg.IsResponse)
                return null;

            if (_tornDown || !_initialized)
                return JsonRpcMessage.Error(msg.Id, -32002, "not initialized");

            if (msg.Method is "resources/list" or "resources/templates/list" or "prompts/list" or "tools/list")
            {
                if (msg.Params?["cursor"] is not null)
                    return JsonRpcMessage.Error(msg.Id, -32602, "This catalog has no continuation cursor.");
                await PruneUnauthorizedContentAsync();
                // Serve the last authorized snapshot while each source refreshes separately.
                // Source latency must not become latency for every aggregate list request.
                StartDirtyCatalogRefreshes(CancellationToken.None);
            }

            return msg.Method switch
            {
                "tools/list" => JsonRpcMessage.Result(msg.Id, _catalog.ToolsListJson()),
                // Task 6: awaiting a slow backend here never blocks another concurrent call on this
                // SAME session (e.g. another tools/call, or OnDeliveryAsync demuxing a DIFFERENT
                // backend's frame) — the grain is [Reentrant].
                "tools/call" => (await HandleToolCallAsync(msg, attributeTool: false)).Response,
                "ping" => JsonRpcMessage.Result(msg.Id, "{}"),
                "resources/list" => JsonRpcMessage.Result(msg.Id, _content.ResourcesListJson()),
                "resources/templates/list" => JsonRpcMessage.Result(msg.Id, _content.ResourceTemplatesListJson()),
                "prompts/list" => JsonRpcMessage.Result(msg.Id, _content.PromptsListJson()),
                "resources/read" or "prompts/get" or "completion/complete" => await HandleContentAsync(msg),
                "resources/subscribe" or "resources/unsubscribe" => await HandleSubscriptionAsync(msg),
                _ => JsonRpcMessage.Error(msg.Id, -32601, "Method not found."),
            };
        }
        catch (Exception ex)
        {
            // SF-3: defense-in-depth backstop. The known-risky JsonNode extractions below each
            // have their own guard (HandleToolCallAsync's tool-name extraction,
            // HandleToolRouteAsync's backend error-code extraction, JsonRpcMessage.Method
            // itself) — this catches anything unanticipated a malformed/malicious client- or
            // backend-controlled payload could still trigger, so a single bad request returns a
            // normal JSON-RPC error instead of faulting the whole grain call.
            logger.LogWarning(ex, "Space-MCP: DispatchAsync failed unexpectedly method={Method}", msg.Method);
            return JsonRpcMessage.Error(msg.Id, -32603, "internal error");
        }
    }

    public async Task<SpaceMcpToolCallResult> DispatchToolCallAsync(string jsonRpc)
    {
        JsonRpcMessage msg;
        try
        {
            msg = JsonRpcMessage.Parse(jsonRpc);
        }
        catch
        {
            return new(JsonRpcMessage.Error(null, -32700, "Parse error."), SpaceMcpToolCallReason.InvalidRequest);
        }

        if (msg.Id is null || msg.IsResponse)
            return new(null, SpaceMcpToolCallReason.InvalidRequest);
        if (_tornDown || !_initialized)
            return new(JsonRpcMessage.Error(msg.Id, -32002, "not initialized"), SpaceMcpToolCallReason.NotInitialized);
        if (msg.Method != "tools/call")
            return new(JsonRpcMessage.Error(msg.Id, -32601, "Method not found."), SpaceMcpToolCallReason.InvalidRequest);

        return await HandleToolCallAsync(msg, attributeTool: true);
    }

    private async Task<SpaceMcpToolCallResult> HandleToolCallAsync(JsonRpcMessage msg, bool attributeTool) =>
        (await DispatchToolRouteAsync(msg, attributeTool)).Ordinary!;

    private async Task<MemberToolDispatch> DispatchToolRouteAsync(JsonRpcMessage msg, bool attributeTool,
        JsonObject? memberRequest = null, DateTimeOffset expiry = default, CancellationToken ct = default,
        bool selectedOnly = false)
    {
        static MemberToolDispatch Ordinary(string? response, SpaceMcpToolCallReason reason,
            string? server = null, string? tool = null) =>
            MemberToolDispatch.FromOrdinary(new(response, reason, server, tool));

        ToolRoute? route = null;
        string? toolId = null;
        try
        {
            // TryGetValue handles a non-string name. The shared error boundary also covers
            // duplicate properties, which JsonObject can reject when first indexed.
            var name = msg.Params?["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n)
                ? n
                : null;
            // A member call must keep the version it entered with, including across the
            // first authorization await. This lookup alone never authorizes a route.
            var pin = Member;
            var actionRequest = CaptureActionRequest();
            ToolRoute? original = null;
            MemberToolSelection? selection = null;
            if (pin is not null)
            {
                if (!string.IsNullOrEmpty(name) && _catalog.TryResolve(name, out original))
                    selection = SelectMemberTool(original);
                if (!await PrepareMemberCatalogAsync(ct).WaitAsync(ct))
                    return Ordinary(JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.GrantUnavailable);
            }
            if (string.IsNullOrEmpty(name))
                return Ordinary(JsonRpcMessage.Error(msg.Id, -32602, "missing tool name"), SpaceMcpToolCallReason.InvalidRequest);

            PendingAction? action = null;
            if (pin is not null)
            {
                // Recheck the captured route after the authority wait. A hidden name and an
                // unknown name have the same response and no tool attribution.
                if (original is not { Kind: RouteKind.Tool } || original.ServerId != pin.ServerId ||
                    !_catalog.TryResolve(name, out var current) || current != original ||
                    await SelectActionAsync(actionRequest, original, selection, ct).WaitAsync(ct) is not { } chosen)
                {
                    ct.ThrowIfCancellationRequested();
                    return Ordinary(JsonRpcMessage.Error(msg.Id, -32601, "unknown tool"), SpaceMcpToolCallReason.UnresolvedTool);
                }
                action = chosen;
                route = original;
            }
            else if (!_catalog.TryResolve(name, out route) || route is null)
                return Ordinary(JsonRpcMessage.Error(msg.Id, -32601, $"unknown tool: {name}"), SpaceMcpToolCallReason.UnresolvedTool);

            // A registered name is metadata supplied by the publisher. Keep its raw value out of telemetry.
            toolId = attributeTool && route.OriginalName is { } originalName
                ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(originalName)))
                : null;

            if (action?.Ticket?.Selection is not null)
            {
                if (memberRequest is not null)
                    return await SendSelectedActionAsync(msg, memberRequest, route, action, expiry, ct);
                // The two legacy dispatch methods cannot release a selected reply.
                return Ordinary(JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."),
                    SpaceMcpToolCallReason.BackendUnavailable, route.ServerId, toolId);
            }
            if (selectedOnly || ct.IsCancellationRequested) return MemberToolDispatch.Withheld();

            var (response, reason) = route.Kind == RouteKind.Tool
                ? await HandleToolRouteAsync(msg, route, action)
                : await HandleRequestAccessRouteAsync(msg, route);
            return Ordinary(response, reason, route.ServerId, toolId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return MemberToolDispatch.Withheld();
        }
        catch (Exception)
        {
            logger.LogWarning("Space-MCP: tools/call failed unexpectedly serverId={ServerId}", route?.ServerId);
            return Ordinary(JsonRpcMessage.Error(msg.Id, -32603, "internal error"),
                SpaceMcpToolCallReason.InternalError, route?.ServerId, toolId);
        }
    }

    /// <summary>Routes a tools/call to the backend owning <paramref name="route"/>'s server and
    /// reframes its raw JSON-RPC response under the EXTERNAL client's own <c>id</c> — the
    /// backend's id space (SpaceBackendSession's own monotonic counter) is private and never
    /// leaks to the client. Port of BackendSessionManager.CallAsync's shape
    /// (apps/Korat.Cli/Mcp/Aggregation/BackendSessionManager.cs:412) + AggregatorMcpServer's
    /// HandleRealToolAsync reframing (apps/Korat.Cli/Mcp/Aggregation/AggregatorMcpServer.cs:173).</summary>
    private async Task<(string Response, SpaceMcpToolCallReason Reason)> HandleToolRouteAsync(
        JsonRpcMessage msg, ToolRoute route, PendingAction? action)
    {
        if (route.ServerId is null || route.OriginalName is null || route.Slug is null)
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);

        // Validate this route's current grant even while its backend is live. If the relay is
        // down, enter shared admission (including APNs wake) without scanning unrelated servers.
        var approval = _catalog.ApprovalFor(route.ServerId);
        var (backend, openFailure) = await OpenBackendForToolCallAsync(route.ServerId, approval);
        if (backend is null)
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), openFailure);

        // DeepClone: msg.Params["arguments"] already has a parent (msg's own JSON tree) —
        // System.Text.Json.Nodes throws "The node already has a parent" if a node already
        // attached elsewhere is assigned directly into a new JsonObject.
        var arguments = (msg.Params?["arguments"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        var @params = new JsonObject { ["name"] = route.OriginalName, ["arguments"] = arguments };

        // The backend may wait for a previous handoff and re-read member authority.
        // Check the same version at the last synchronous point before each attempt.
        PendingAction? sentAction = null;
        async Task<JsonRpcMessage> SendAsync(SpaceBackendSession session, JsonObject parameters, bool retry)
        {
            var bound = action is null ? null : await BindOrdinaryActionAsync(action, route, session, retry);
            if (action is not null && bound is null) throw new BackendApprovalUnavailableException();
            sentAction = bound;
            var selected = bound?.Definition;
            return await session.SendRequestAsync("tools/call", parameters, HubStopping, SpaceBackendSession.ToolCallTimeout,
                () => IsCurrentBackend(session) && (bound?.Request.SameBackend() ?? true) && (selected is not null
                    ? CurrentActionForDelivery(route, selected) && (selected.Evidence is null || session.SessionId == selected.Evidence.Dispatch.SessionId)
                    : approval is not null && session.Approval == approval && _catalog.ApprovalFor(session.ServerId) == approval
                        && _catalog.TryResolve(ToolNamespacer.Namespaced(route.Slug, route.OriginalName), out var current)
                        && current == route), selected?.Evidence?.Dispatch,
                bound is null ? null : (name, ct) => RecheckOrdinaryActionAsync(bound, name, ct));
        }

        JsonRpcMessage backendResp;
        try
        {
            backendResp = await SendAsync(backend, @params, retry: false);
        }
        catch (BackendRequestNotDeliveredException)
        {
            // ForwardFrameAsync proved the frame never reached the publisher, so retrying after a
            // fresh admission cannot duplicate a side effect. Timeouts and close-after-delivery
            // failures are deliberately not retried: the backend may already have executed them.
            EvictDeadBackendLocal(backend);
            // A witnessed selection belongs to the old session even if the
            // replacement advertises exactly the same name and definition.
            if (sentAction?.Definition.Evidence is not null)
                return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);
            logger.LogInformation("Space-MCP: tools/call frame not delivered; reopening serverId={ServerId}",
                route.ServerId);

            (backend, openFailure) = await OpenBackendForToolCallAsync(route.ServerId, approval);
            if (backend is null)
                return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), openFailure);

            try
            {
                // The first JsonRpcMessage.Request attached @params to its own JSON tree. Clone
                // before constructing the retry envelope; JsonNode instances cannot have two
                // parents even after the first envelope has been serialized.
                var retryParams = (JsonObject)@params.DeepClone();
                backendResp = await SendAsync(backend, retryParams, retry: true);
            }
            catch (BackendApprovalUnavailableException)
            {
                return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.GrantUnavailable);
            }
            catch (Exception)
            {
                logger.LogWarning("Space-MCP: tools/call failed after reopening serverId={ServerId}", route.ServerId);
                return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);
            }
        }
        catch (BackendApprovalUnavailableException)
        {
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.GrantUnavailable);
        }
        catch (Exception)
        {
            logger.LogWarning("Space-MCP: tools/call backend request failed serverId={ServerId}", route.ServerId);
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);
        }

        if (_tornDown || !backend.IsAlive)
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);
        // A sibling connection may have invalidated the worker stamp without a
        // notification reaching this observer. The source already ran the call.
        var selection = sentAction?.Definition;
        if (selection?.Evidence is { } sent)
        {
            var live = await MemberToolWitness.ReadStampAsync(backend.ReadWorkerStamp, CancellationToken.None);
            if (live != sent.Dispatch.Worker)
            {
                // A definite mismatch can precede, or replace, local notification delivery.
                // Refresh on the next catalog pass. Never invalidate a newer publication
                // that finished while we waited, or replay this call after the refresh.
                if (live is not null && CurrentMemberToolWitness(sent.Key) == sent.Dispatch.Worker)
                {
                    _memberToolWitness!.Scope.Forget();
                    MarkMemberToolsDirty();
                    _memberTools = null;
                    _dirtyCatalogs.Add(backend.SessionId);
                }
                return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);
            }
        }
        if (!await IsServerGrantedAsync(route.ServerId, approval, CancellationToken.None) || !IsCurrentBackend(backend)
            || approval != _catalog.ApprovalFor(route.ServerId))
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.GrantUnavailable);
        if (sentAction is not null &&
            !await RecheckOrdinaryActionAsync(sentAction, route.OriginalName, CancellationToken.None))
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.GrantUnavailable);
        if (selection is not null && !CurrentActionForDelivery(route, selection))
            return (JsonRpcMessage.Error(msg.Id, -32000, "Server unavailable."), SpaceMcpToolCallReason.BackendUnavailable);

        return ReframeToolResponse(msg, route.ServerId, backendResp);
    }

    internal static (string Response, SpaceMcpToolCallReason Reason) ReframeToolResponse(
        JsonRpcMessage msg, string serverId, JsonRpcMessage backendResp)
    {
        JsonObject backendJson;
        try
        {
            backendJson = JsonNode.Parse(backendResp.Raw())!.AsObject();
        }
        catch
        {
            return (JsonRpcMessage.Error(msg.Id, -32603, "malformed backend response"),
                SpaceMcpToolCallReason.MalformedBackendResponse);
        }

        if (backendJson["error"] is JsonObject err)
        {
            // SF-3: defensive extraction — a backend's "error.code" is untrusted wire data
            // (could be a string/bool/missing from a buggy or malicious backend); GetValue<int>()
            // throws in that case. Guard with `as JsonValue` + TryGetValue defaulting to -32603.
            var code = err["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var c) ? c : -32603;
            var message = err["message"]?.GetValue<string>() ?? "backend error";
            return (JsonRpcMessage.Error(msg.Id, code, message, err["data"]), SpaceMcpToolCallReason.BackendError);
        }

        if (backendJson["result"] is JsonObject result)
        {
            var response = JsonRpcMessage.Result(msg.Id, McpContentCatalog.RewriteResult(serverId, result).ToJsonString());

            // The response is preserved for MCP clients. Classify its envelope for telemetry
            // without validating tool-specific output schemas or inspecting content values.
            var hasToolError = false;
            if (result["content"] is not JsonArray content
                || content.Any(block => block is not JsonObject item || string.IsNullOrEmpty(StringValue(item["type"])))
                || (result.TryGetPropertyValue("isError", out var flag)
                    && (flag is not JsonValue value || !value.TryGetValue(out hasToolError))))
            {
                return (response, SpaceMcpToolCallReason.MalformedBackendResponse);
            }

            return (response, hasToolError ? SpaceMcpToolCallReason.BackendError : SpaceMcpToolCallReason.Completed);
        }

        return (JsonRpcMessage.Error(msg.Id, -32603, "malformed backend response"),
            SpaceMcpToolCallReason.MalformedBackendResponse);
    }

    /// <summary>
    /// Revalidates only the addressed server's publication, Space, grant and definition digest,
    /// then lazily opens its backend. Shared admission repeats grant,
    /// server-assertion, and node-status checks after any wake wait.
    /// </summary>
    private async Task<(SpaceBackendSession? Backend, SpaceMcpToolCallReason Failure)> OpenBackendForToolCallAsync(
        string serverId, PersonalApproval? approval)
    {
        if (_tornDown)
            return (null, SpaceMcpToolCallReason.NotInitialized);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(HubStopping);
            cts.CancelAfter(PerBackendTimeout);
            var server = await GetGrantedServerAsync(serverId, approval, cts.Token);

            if (_tornDown)
                return (null, SpaceMcpToolCallReason.NotInitialized);

            if (Member is null && (server is null || _catalog.ApprovalFor(serverId) != approval))
            {
                if (WithdrawPersonalCatalog(serverId, approval)) BumpListChanged();
                return (null, SpaceMcpToolCallReason.GrantUnavailable);
            }
            if (server is null)
            {
                // The cached route is no longer authorized/published. Remove it immediately
                // rather than waiting for reconcile; no admission or backend call is attempted.
                ReleaseReservedSlug(serverId);
                RemoveContent(serverId);
                if (_catalog.RemoveGranted(serverId))
                    BumpListChanged();
                if (FindLiveBackend(serverId) is { } unauthorized)
                {
                    unauthorized.OnClosed("no longer granted");
                    EvictDeadBackendLocal(unauthorized);
                }
                return (null, SpaceMcpToolCallReason.GrantUnavailable);
            }

            var existing = FindLiveBackend(serverId);
            if (existing is not null)
                return existing.Approval == approval ? (existing, default) : (null, SpaceMcpToolCallReason.GrantUnavailable);

            var ctx = new SpaceMcpSessionContext(_consumerIdentity, _spaceId, _owner) { Member = Member };
            var descriptor = new BackendServer(server.Id, server.DisplayName, server.IsAsserted, Granted: true)
                { Approval = approval };
            var (backend, reason) = await EnsureBackendOpenAsync(descriptor, ctx, cts.Token);
            if (backend is not null
                && !string.Equals(_catalog.ToolsListJson(), _announcedToolsListJson, StringComparison.Ordinal))
            {
                BumpListChanged();
            }
            AnnounceContentChanges();
            return (backend, reason);
        }
        catch (Exception)
        {
            logger.LogWarning("Space-MCP: lazy backend discovery failed serverId={ServerId}", serverId);
            return (null, SpaceMcpToolCallReason.BackendUnavailable);
        }
    }

    /// <summary>N1 (plan-review correction): <c>ISpaceGrain.CreateAccessRequestAsync</c> throws
    /// <c>KoratDomainException(AccessDenied)</c> when an active grant already exists
    /// (SpaceGrain.cs:466-467) — a legitimate race between this session's own tools/list snapshot
    /// (taken at InitializeAsync/the periodic re-discovery, Task 8) and an owner approving the
    /// SAME server in between. Caught here and turned into a normal tool-result telling the
    /// caller access is already granted, never a raw 500-shaped JSON-RPC error.</summary>
    private async Task<(string Response, SpaceMcpToolCallReason Reason)> HandleRequestAccessRouteAsync(
        JsonRpcMessage msg, ToolRoute route)
    {
        var serverId = new McpServerId(route.ServerId!);
        try
        {
            var accessRequest = await clusterClient.GetGrain<ISpaceGrain>(_spaceId.Value)
                .CreateAccessRequestAsync(_consumerIdentity, serverId, SessionAdmission.AggregatorSentinelNodeId);
            return (ToolTextResult(msg.Id,
                $"Access request created ({accessRequest.Id.Value}); the Space owner must approve it."),
                SpaceMcpToolCallReason.AccessRequested);
        }
        catch (KoratDomainException ex) when (ex.Code == KoratErrorCode.AccessDenied)
        {
            return (ToolTextResult(msg.Id,
                $"Access to '{route.Slug}' is already granted; its tools should appear on the next tools/list."),
                SpaceMcpToolCallReason.AlreadyGranted);
        }
    }

    private static string ToolTextResult(JsonNode? id, string text)
    {
        var content = new JsonArray();
        // Cast to JsonNode so the non-generic JsonArray.Add(JsonNode?) overload is bound rather
        // than the RequiresUnreferencedCode generic Add<T> (mirrors AggregateCatalog.Rebuild).
        content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
        var payload = new JsonObject { ["content"] = content };
        return JsonRpcMessage.Result(id, payload.ToJsonString());
    }

    /// <summary>Task 8: long-poll primitive backing the dispatcher's GET-SSE loop. Fast path —
    /// <see cref="_listChangedCursor"/> already moved past <paramref name="knownCursor"/> (a bump
    /// landed since the caller's last look, e.g. while it was writing the previous SSE event or
    /// re-checking the binding) — returns immediately, no waiting. Slow path — captures the
    /// CURRENT <see cref="_cursorBump"/> and awaits it bounded by <see cref="ListChangedHeartbeat"/>
    /// (well under Orleans' 30s response timeout, N2): a bump completes it early; otherwise the
    /// bounded wait times out and this returns the cursor UNCHANGED, letting the dispatcher's loop
    /// keep the SSE connection alive without emitting a notification. NEVER throws — a heartbeat
    /// timeout is the expected, common case, not a failure.</summary>
    public async Task<long> NextListChangedAsync(long knownCursor)
    {
        if (Member is not null) return knownCursor;
        if (_listChangedCursor > knownCursor)
            return _listChangedCursor;

        var bump = _cursorBump;
        try
        {
            await bump.Task.WaitAsync(ListChangedHeartbeat);
        }
        catch (TimeoutException)
        {
            // Heartbeat elapsed with no bump — fall through and return the cursor unchanged.
        }
        // Re-read _listChangedCursor fresh rather than assuming "bump completed => it moved
        // exactly once" — by the time this continuation actually runs (RunContinuationsAsynchronously
        // queues it rather than running it inline off BumpListChanged's own turn), any number of
        // further bumps may already have landed; the caller only cares that this is the LATEST
        // value, not how many bumps produced it.
        return _listChangedCursor;
    }

    /// <summary>Task 8: increments <see cref="_listChangedCursor"/> and wakes every caller
    /// currently blocked in <see cref="NextListChangedAsync"/>'s slow path. Swaps
    /// <see cref="_cursorBump"/> to a FRESH <c>TaskCompletionSource</c> BEFORE completing the old
    /// one: this grain's Orleans activation runs strictly one turn at a time (reentrancy lets a
    /// NEW call start while an earlier one is suspended at an await — it never runs this
    /// method's own synchronous body concurrently with itself), so by the time
    /// <c>old.TrySetResult()</c> below can possibly hand control to anything else, <see cref="_cursorBump"/>
    /// already points at the fresh instance. That ordering matters for one reason: a caller that
    /// enters <see cref="NextListChangedAsync"/> AFTER this swap must capture the FRESH tcs (and
    /// correctly wait for the NEXT bump), never the one that just fired — swapping first
    /// guarantees that. A waiter that captured the OLD tcs before this call runs is never lost
    /// either way: its continuation (queued, not inlined) always re-reads
    /// <see cref="_listChangedCursor"/> fresh rather than trusting a value closed over at capture
    /// time, so it observes this bump (and any further ones that land before it actually resumes).</summary>
    private void BumpListChanged()
    {
        _announcedToolsListJson = _catalog.ToolsListJson();
        PublishNotification("notifications/tools/list_changed");
        AnnounceContentChanges();
        _listChangedCursor++;
        var old = _cursorBump;
        _cursorBump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    private async Task CleanupOwnerRegistrationAsync()
    {
        // Consume the index action before yielding. DELETE and deactivation can both run.
        var unregister = _ownerDropConsumer;
        _ownerDropConsumer = null;
        if (_delivery is { } delivery)
        {
            try { await delivery.CloseAsync(); }
            catch (Exception ex)
            {
                // Cleanup retains the failure. Continue with the index and abandoned relays.
                logger.LogWarning(ex, "Space-MCP: failed to dispose owner delivery subscription");
            }
        }
        if (unregister is null) return;
        try { await unregister(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Space-MCP: failed to unregister session from consumer index");
        }
    }

    public async Task TerminateAsync()
    {
        // MUST-FIX F1 (adversarial review, second pass, BLOCKER): flip this BEFORE anything else,
        // including any await — see _tornDown's own doc comment for the teardown-vs-fanout race
        // this closes (OpenBackendAsync's two checkpoints gate on it).
        _tornDown = true;
        foreach (var active in _backendsBySessionId.Values) active.RetireActions();
        ClearMemberTools();
        if (Member is not null) _delivery?.Close();

        // N7 (adversarial review, third pass): wake any GET-SSE stream already blocked in
        // NextListChangedAsync's long-poll RIGHT NOW, rather than making it wait out up to a full
        // ListChangedHeartbeat before its next binding re-check notices GetBindingAsync now
        // returns null (see GetBindingAsync's own _tornDown gate below). A DELETE should close an
        // open watch stream at once, not up to ~15s later.
        BumpListChanged();

        // Task 8: dispose the backstop reconcile timer synchronously, up front — Dispose() is
        // non-blocking (it just deregisters the timer with the runtime), so there is no reason to
        // delay it past any of the awaits below. Prevents a leaked timer from firing again after
        // this activation has already started tearing down (it would no-op on _tornDown anyway —
        // see ReconcileTimerCallbackAsync's own guard — but disposing it outright is cleaner than
        // relying on that guard alone).
        _reconcileTimer?.Dispose();
        _reconcileTimer = null;

        // MUST-FIX 1 (S4 BLOCKER rework): the pre-fix code called ONLY backend.OnClosed(...),
        // which is purely cosmetic — it flips this grain's own local _isAlive/faults its
        // in-flight TCS but never terminates the PUBLISHER-side relay session, leaking a live
        // publisher-side MCP subprocess on every DELETE. Terminate each opened backend's relay
        // session FIRST (each call is itself best-effort/never-throwing internally, but the loop
        // is defensively wrapped too so one backend's DB/routing failure never skips the rest),
        // THEN seal the owner delivery leg before clearing local backend state. The member
        // delivery leg was sealed above, before any backend wait.
        // Snapshot (.ToList) before awaiting inside the loop: this grain is [Reentrant], so the
        // TerminateSessionAsync await below yields the turn — a queued OnDeliveryAsync close-path
        // (which Removes from _backendsBySessionId) can run and mutate the dictionary mid-loop,
        // which would throw "Collection was modified" on the next MoveNext over a live .Values.
        //
        // S1 (whole-feature adversarial review): DELIBERATELY inline/sequential, unlike
        // EvictDeadBackendLocal/TerminateBackendBestEffortAsync's fire-and-forget treatment of the
        // SAME terminator.TerminateSessionAsync self-notify loop-back (see that method's own doc
        // comment for the ~30s-per-call stall it measured). The difference is WHERE this loop runs
        // from: EvictDeadBackendLocal is called from OnDeliveryAsync (and ReconcileAsync's own
        // eviction), i.e. from INSIDE an already-in-flight frame delivery — the stall it measured
        // is a genuine self-notify deadlock through that in-flight call's own state. TerminateAsync
        // is a fresh top-level grain call (dispatched by the HTTP responder's DELETE handler, not
        // from within a frame delivery), so the nested OnDeliveryAsync this loop triggers per
        // backend has no in-flight call of its own to contend with. Empirically verified in
        // SpaceMcpTeardownLatencyTests (5 granted backends): TerminateAsync completes in ~tens of
        // milliseconds, not ~30s×N — do NOT "fix" this into fire-and-forget without re-measuring;
        // it would trade a real F1 teardown guarantee (publisher relay session actually terminated
        // before TerminateAsync returns) for no measured benefit.
        foreach (var backend in _backendsBySessionId.Values.ToList())
        {
            try
            {
                await terminator.TerminateSessionAsync(
                    new SessionId(backend.SessionId), SessionCloseReason.Completed, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Space-MCP: TerminateAsync failed to terminate backend relay session sessionId={SessionId}",
                    backend.SessionId);
            }
        }

        // Close synchronously before removing the local index. Finish inbox disposal
        // outside that turn so pending callbacks see a sealed, torn-down activation.
        var ownerCleanup = Member is null ? CleanupOwnerRegistrationAsync() : null;
        foreach (var backend in _backendsBySessionId.Values)
            backend.OnClosed("terminated");
        _backendsBySessionId.Clear();
        _backendsBySlug.Clear();
        _takenSlugs.Clear(); // N-d: this activation is fully torn down — no live backends remain.
        _reservedSlugsByServerId.Clear();
        _content.Clear();
        _subscriptions.Clear();
        _pendingSubscriptions.Clear();
        _notifications.Clear();

        if (ownerCleanup is not null) await ownerCleanup;
        else await CleanupMemberConsumerAsync();
        _initialized = false;

        DeactivateOnIdle();
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        // MUST-FIX F1 (adversarial review, second pass, BLOCKER): flip this BEFORE anything else
        // — see _tornDown's own doc comment. OnDeactivateAsync is a perfectly legitimate path for
        // a backend fan-out to still be resuming through when the client abandons a session
        // (never sends DELETE) instead of calling TerminateAsync. OpenBackendAsync checks this
        // flag after admission and before cataloging.
        _tornDown = true;
        foreach (var active in _backendsBySessionId.Values) active.RetireActions();
        ClearMemberTools();
        if (Member is not null) _delivery?.Close();

        // Task 8: same reasoning as TerminateAsync — dispose the backstop reconcile timer up
        // front so an abandoned-session deactivation (no DELETE ever sent) cannot leave a timer
        // running against a deactivating/deactivated activation.
        _reconcileTimer?.Dispose();
        _reconcileTimer = null;

        // Plan-review correction S4 + MUST-FIX 1 rework: an abandoned session (client never
        // sends DELETE) must not leak backend relay sessions/routing-table entries past this
        // activation's own deactivation. Order deliberately mirrors NodeGatewayService's own
        // agent-teardown (:430-459): unregister the delivery leg FIRST, then terminate each
        // backend's relay session. For owners this reverses TerminateAsync's order.
        // Deactivation is an involuntary/best-effort path that must never throw;
        // unregistering the leg up front means a slow/failing terminate call below can never
        // race a fresh OnDeliveryAsync re-entering this same (deactivating) activation.
        if (Member is not null) await CleanupMemberConsumerAsync();
        else await CleanupOwnerRegistrationAsync();
        _initialized = false;

        // Terminate any remaining backends even if DELETE already ran. Registration
        // cleanup is idempotent and independent from this last check for abandoned sessions.
        // Snapshot (.ToList) before awaiting inside the loop — same [Reentrant] hazard as
        // TerminateAsync: a queued OnDeliveryAsync close-path Removing from _backendsBySessionId
        // during the await below would otherwise throw "Collection was modified" mid-enumeration.
        // (Unregistering the leg above narrows but does not eliminate already-queued deliveries.)
        //
        // S1 (whole-feature adversarial review): same reasoning as TerminateAsync's own loop for
        // why this stays inline/sequential rather than fire-and-forget like
        // EvictDeadBackendLocal/TerminateBackendBestEffortAsync — see TerminateAsync's doc comment
        // above. OnDeactivateAsync, like TerminateAsync, is a top-level grain-lifecycle call, never
        // invoked from inside an in-flight frame delivery holding a connection lock, so the nested
        // OnDeliveryAsync each TerminateSessionAsync call triggers has nothing to contend with.
        // SpaceMcpTeardownLatencyTests measures TerminateAsync's identical code shape at ~tens of
        // milliseconds for 5 backends, not ~30s×N.
        foreach (var backend in _backendsBySessionId.Values.ToList())
        {
            try
            {
                await terminator.TerminateSessionAsync(
                    new SessionId(backend.SessionId), SessionCloseReason.Abandoned, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Space-MCP: OnDeactivateAsync failed to terminate backend relay session sessionId={SessionId}",
                    backend.SessionId);
            }
            backend.OnClosed("deactivated");
        }

        await base.OnDeactivateAsync(reason, cancellationToken);
    }

    // Task 7 (SF-5/S4): a torn-down activation must present as "no such session" to the HTTP
    // responder's re-validation, not as a still-live binding — the responder's DELETE handler
    // and OnDeactivateAsync both flip _tornDown synchronously (see its own doc comment), but
    // DeactivateOnIdle() only SCHEDULES the actual Orleans deactivation; a request racing in
    // immediately after TerminateAsync returns could otherwise still hit this SAME activation
    // instance with _binding untouched and be wrongly treated as a live session. Gating on
    // _tornDown here makes "DELETE then POST -> 404" hold regardless of Orleans' deactivation
    // timing, without needing TerminateAsync/OnDeactivateAsync themselves to mutate _binding.
    public Task<SpaceMcpBinding?> GetBindingAsync() => Task.FromResult(_tornDown || _memberInvalidated ? null : _binding);

    public async Task OnDeliveryAsync(string backendSessionId, byte[] payload, uint enc, string? closeReason)
    {
        if (!_backendsBySessionId.TryGetValue(backendSessionId, out var backend))
            // Unknown/already-evicted backend session — nothing to demux to. Not an error: a
            // close event can race this grain's own eviction of the same session.
            return;

        if (Member is not null && closeReason is not null && ShouldInvalidateCatalog(closeReason))
        {
            InvalidateMemberLocal();
            return;
        }
        if (Member is not null && closeReason is null)
        {
            if (await ResolveMemberTargetAsync(backend.ServerId, CancellationToken.None) is null
                || _tornDown || !_backendsBySessionId.TryGetValue(backendSessionId, out var current)
                || !ReferenceEquals(current, backend)) return;
        }

        if (closeReason is not null)
        {
            // MUST-FIX 1: do NOT call terminator.TerminateSessionAsync here. This event means
            // the PUBLISHER end already sent CloseSession (or the routing table itself detected
            // the session is gone, e.g. PayloadLimitExceeded) — that side is already tearing
            // itself down. Re-terminating from here would be redundant (a second, unnecessary
            // repository read + grain CloseAsync call for an already-closing/closed session).
            // Only this grain's LOCAL bookkeeping is evicted.
            backend.OnClosed(closeReason);
            RemoveBackendLocal(backend);
            // A relay session closing does not normally change the server's tool definitions.
            // Keep them cached so a later tools/call can wake/reopen the publisher. Revocation
            // and explicit disable are authorization/catalog changes, so those still evict and
            // synchronously wake list_changed listeners.
            if (ShouldInvalidateCatalog(closeReason)
                && (Member is not null || _catalog.ApprovalFor(backend.ServerId) == backend.Approval))
            {
                ReleaseReservedSlug(backend.ServerId);
                RemoveContent(backend.ServerId);
                if (_catalog.RemoveGranted(backend.ServerId))
                    BumpListChanged();
            }
            return;
        }

        await backend.OnInboundBytesAsync(payload, enc, CancellationToken.None);

        // MUST-FIX 3 part 1 (adversarial review, third pass): OnInboundBytesAsync's own enc≠0
        // fail-closed guard (SpaceBackendSession.cs, N3) — and any other future path that marks
        // the backend dead WITHOUT ever sending a CloseSession event — never reaches the
        // close-path eviction above. Left indexed, this backend would zombie forever and prevent
        // the lazy reopen path from running. Evict the dead live-session state immediately while
        // retaining its last known catalog.
        if (!backend.IsAlive)
            EvictDeadBackendLocal(backend);
    }

    private static bool ShouldInvalidateCatalog(string closeReason) =>
        Enum.TryParse<SessionCloseReason>(closeReason, ignoreCase: true, out var reason)
        && reason is SessionCloseReason.Revoked or SessionCloseReason.ServerDisabled;

    /// <summary>MUST-FIX 3 (adversarial review, third pass): shared LOCAL eviction for a backend
    /// THIS grain already knows is dead but that never reached <see cref="OnDeliveryAsync"/>'s
    /// synchronous CloseSession-eviction — either <see cref="SpaceBackendSession.OnInboundBytesAsync"/>'s
    /// own <c>enc≠0</c> fail-closed guard, or an undeliverable <c>SendLineAsync</c> mid
    /// <c>tools/call</c> (both flip <see cref="SpaceBackendSession.IsAlive"/> to <c>false</c>
    /// without ever routing an event back through this grain's own close-path).
    ///
    /// Deliberately SYNCHRONOUS (no <c>await</c> at all) — an empirical finding while writing this
    /// fix's own test (<c>SpaceMcpDeadBackendReconcileTests</c>): every backend session this grain
    /// opens has its "agent" side bound to THIS SAME activation's own synthetic
    /// <c>ConnectionId</c>, so <c>terminator.TerminateSessionAsync</c> for one of them always loops
    /// back through <c>SendToConnectionAsync</c> → <c>CallbackServerStreamWriter</c> → a FRESH
    /// nested <see cref="OnDeliveryAsync"/> call on THIS SAME activation. Awaiting that call INLINE
    /// from a method (<see cref="OnDeliveryAsync"/> itself, or a reconcile tick) that is ALREADY
    /// executing on this activation measured out at a consistent ~30s stall before proceeding —
    /// exactly Orleans' un-overridden default response timeout — rather than the near-instant
    /// local bookkeeping this was supposed to be. Splitting local eviction (this method, always
    /// safe and fast) from the relay-session termination (<see cref="TerminateBackendBestEffortAsync"/>,
    /// fired-and-forgotten below) means every live-session dictionary update happens immediately
    /// regardless of how long that round trip actually takes.
    ///
    /// Re-checks identity (not just presence) before mutating — same discipline as
    /// <see cref="ReconcileAsync"/>'s own "no longer granted" eviction loop. Provably redundant
    /// now that this method has no <c>await</c> of its own (Orleans cannot switch this activation's
    /// turn mid-method without one), but kept as defense-in-depth against a future edit
    /// reintroducing an await here without noticing the invariant this comment documents.</summary>
    private void EvictDeadBackendLocal(SpaceBackendSession backend)
    {
        RemoveBackendLocal(backend);

        // Best-effort terminate the relay session — fired-and-forgotten (NOT awaited): unlike the
        // OnDeliveryAsync close-path above (which deliberately skips terminating — the publisher
        // side already sent CloseSession itself, so it is already tearing down), whatever flipped
        // this backend's IsAlive here was NOT an inbound CloseSession, so the publisher/DB side may
        // still consider the session Active and this call is the only thing that will ever tell it
        // otherwise. See this method's own doc comment for why it must not be awaited inline.
        _ = TerminateBackendBestEffortAsync(backend, SessionCloseReason.ServerUnavailable);
    }

    /// <summary>The fire-and-forget half of <see cref="EvictDeadBackendLocal"/> (and, since the
    /// same self-notify hazard applies equally there, <see cref="ReconcileAsync"/>'s own "no
    /// longer granted" eviction loop) — see <see cref="EvictDeadBackendLocal"/>'s doc comment for
    /// why this must never be awaited from inside a call already executing on this activation.
    /// Never throws (catches and logs internally), so there is nothing for a caller to observe
    /// even if it wanted to.</summary>
    private async Task TerminateBackendBestEffortAsync(SpaceBackendSession backend, SessionCloseReason reason)
    {
        try
        {
            await terminator.TerminateSessionAsync(new SessionId(backend.SessionId), reason, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Space-MCP: failed to terminate backend relay session serverId={ServerId} reason={Reason}",
                backend.ServerId, reason);
        }
    }

    private static string ExtractEchoProtocolVersion(string clientInitializeJson)
    {
        try
        {
            var msg = JsonRpcMessage.Parse(clientInitializeJson);
            var requested = msg.Params?["protocolVersion"]?.GetValue<string>();
            // N4: echo the client's requested protocolVersion when it is one we support, rather
            // than hard-pinning our own preferred version regardless of what was asked.
            return requested is not null && SupportedProtocolVersions.Contains(requested)
                ? requested
                : DefaultProtocolVersion;
        }
        catch
        {
            return DefaultProtocolVersion;
        }
    }

    private static string BuildInitializeResultJson(string protocolVersion) => new JsonObject
    {
        ["protocolVersion"] = protocolVersion,
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject { ["listChanged"] = true },
            ["resources"] = new JsonObject { ["listChanged"] = true, ["subscribe"] = true },
            ["prompts"] = new JsonObject { ["listChanged"] = true },
            ["completions"] = new JsonObject(),
        },
        ["serverInfo"] = new JsonObject { ["name"] = "korat-space", ["version"] = "1" },
        ["instructions"] = "Read korat://help/usage or use the korat-guide prompt for discovery, server namespaces, and access requests.",
    }.ToJsonString();
}
