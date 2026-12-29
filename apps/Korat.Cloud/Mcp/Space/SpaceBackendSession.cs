using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Mcp;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.GrainInterfaces;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// One relay session to a single granted backend MCP server,
/// opened by <c>SpaceMcpAggregatorGrain</c> via <c>ISessionAdmission.AdmitAsync</c> with
/// <c>ConsumerBindPolicy.ServerMinted</c>. Server-side port of
/// <c>apps/Korat.Cli/Mcp/Aggregation/BackendSession.cs</c> with these deliberate deltas from the
/// CLI reference:
///
///   • E2E DELETED entirely (no <c>_e2eCipher</c>/<c>InstallCipher</c>/cipher branches) — every
///     Space-MCP backend session is forced plaintext at admission (Global Constraint "Forced
///     peer_supports_e2e=false", SF-8: the cloud is always the plaintext terminus for this path).
///   • N3 (plan-review correction): the CLI's cipher-aware <c>OnInboundBytes</c> had FOUR
///     enc-branches (enc==1+cipher / enc!=0+cipher / cipher+enc==0 / enc!=0+no-cipher). With no
///     cipher ever installed, three of those collapse away — but the CLI's <c>enc!=0</c>
///     fail-closed branch (never parse ciphertext/garbage as plaintext JSON-RPC) is explicitly
///     KEPT: <see cref="OnInboundBytesAsync"/> closes the session on ANY nonzero <c>enc</c>
///     rather than silently treating it as plaintext.
///   • SF-9 (plan-review correction): the CLI's "other lines (backend-originated requests...)
///     are ignored" comment (<c>BackendSession.cs:263</c>) is replaced with an explicit JSON-RPC
///     error reply (<c>-32601</c>) — a backend `sampling`/`elicitation`/`roots` request is
///     answered, never silently dropped. Acceptable for the CLI's single-consumer stdio client;
///     not for a shared cloud aggregator serving many consumer sessions.
///   • Ctor takes <see cref="SessionRoutingTable"/> + the sender's sentinel <see cref="NodeId"/>
///     (<c>SessionAdmission.AggregatorSentinelNodeId</c>) instead of an <c>IGatewayConnection</c>
///     — <see cref="SendLineAsync"/> builds a <see cref="RelayFrame"/> directly and forwards it
///     via <see cref="SessionRoutingTable.ForwardFrameAsync"/> (mirrors the plan's exact framing:
///     <c>Direction="client_to_server"</c>, <c>Enc=0</c>).
///   • <see cref="OnInboundBytesAsync"/> is async (not the CLI's synchronous <c>OnInboundBytes</c>)
///     so a backend-initiated-request error reply can be awaited inline — the CLI's manager ran a
///     dedicated single drain loop off any one caller's thread and used <c>Task.Run</c> to avoid
///     stalling it; here the caller is always <c>SpaceMcpAggregatorGrain.OnDeliveryAsync</c>
///     already running on the grain's own Orleans scheduler turn (a <c>[Reentrant]</c> grain call),
///     so awaiting directly is both simpler and correct.
///
/// Inbound bytes are fed in ONLY by <c>SpaceMcpAggregatorGrain.OnDeliveryAsync</c> (never read
/// directly here) — see the B1 plan-review correction on <see cref="ISpaceMcpAggregatorGrain"/>
/// for why that delivery path is mandatory to marshal onto the grain's scheduler.
/// </summary>
internal sealed partial class SpaceBackendSession
{
    // MCP protocol version advertised in the aggregator's OWN handshake toward each backend.
    // Independent of the external client's negotiated protocol version (N4, handled at the
    // grain's InitializeAsync level) — the aggregator is itself an MCP client to each backend.
    private const string McpProtocolVersion = "2025-06-18";

    /// <summary>
    /// Timeout for handshake/discovery operations: initialize and catalog pages. Also the per-backend
    /// request timeout. <c>SpaceMcpAggregatorGrain</c>'s whole-open budget is longer because it
    /// also includes admission and an optional mobile wake wait.
    /// </summary>
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Timeout for tools/call. Generous so legitimately long operations are not killed,
    /// but infinite hangs are bounded.</summary>
    internal static readonly TimeSpan ToolCallTimeout = TimeSpan.FromSeconds(300);

    private readonly Func<NodeId, RelayFrame, CancellationToken, Task<FrameForwardOutcome>> _forwardFrame;
    private readonly Func<NodeId, RelayFrame, MemberToolDispatchStamp, CancellationToken, Task<FrameForwardOutcome>> _forwardMemberToolFrame;
    private readonly NodeId _senderSentinel;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcMessage>> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _memberToolPages = new(concurrencyLevel: 1, capacity: 1);

    // Decoded-but-unconsumed inbound text. Frames may carry partial lines or several
    // complete lines; we split on '\n' and keep the remainder here.
    private readonly StringBuilder _buffer = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly object _bufferLock = new();

    private readonly Func<string?, JsonObject?, CancellationToken, Task<bool>>? _authorizeSend;
    private readonly SemaphoreSlim? _memberHandoff;

    private long _reqId;
    private long _seq;

    public SpaceBackendSession(SessionRoutingTable routingTable, NodeId senderSentinel, string serverId, string slug, string sessionId,
        Func<string?, JsonObject?, CancellationToken, Task<bool>>? authorizeSend = null)
    {
        _authorizeSend = authorizeSend;
        if (authorizeSend is not null) _memberHandoff = new(1, 1);
        _forwardFrame = (sender, frame, ct) => routingTable.ForwardFrameWithOutcomeAsync(sender, frame, ct,
            memberAuthorized: authorizeSend is not null, authorizePersonal: AuthorizePersonal);
        _forwardMemberToolFrame = (sender, frame, stamp, ct) => routingTable.ForwardFrameWithOutcomeAsync(sender, frame, ct,
            memberAuthorized: true, memberTool: stamp);
        _actionRouter = routingTable;
        _senderSentinel = senderSentinel;
        ServerId = serverId;
        Slug = slug;
        SessionId = sessionId;
    }

    public string ServerId { get; }
    public string Slug { get; }
    public string SessionId { get; }
    internal PersonalApproval? Approval { get; init; }
    internal Func<CancellationToken, Task<MemberToolWorkerStamp?>>? ReadWorkerStamp { get; init; }
    internal MemberToolWatch? ToolWatch { get; init; }
    internal Func<CancellationToken, Task<bool>>? AuthorizePersonal { get; init; }
    private volatile bool _isAlive = true;
    public bool IsAlive => _isAlive;
    private volatile IReadOnlyList<ToolInfo> _tools = Array.Empty<ToolInfo>();
    public IReadOnlyList<ToolInfo> Tools => _tools;
    public JsonObject Capabilities { get; private set; } = new();
    public JsonArray Resources { get; private set; } = new();
    public JsonArray ResourceTemplates { get; private set; } = new();
    public JsonArray Prompts { get; private set; } = new();
    public bool Supports(string capability) => Capabilities[capability] is JsonObject;
    public bool SupportsSubscriptions => Capabilities["resources"] is JsonObject resources
        && resources["subscribe"] is JsonValue v
        && v.TryGetValue<bool>(out var enabled) && enabled;

    /// <summary>Raised for backend notifications. Invoked
    /// synchronously — the caller (OnDeliveryAsync) already runs on the grain's own scheduler
    /// turn, unlike the CLI's dedicated drain-thread which needed Task.Run to avoid stalling.</summary>
    public event Action<string, JsonObject?>? Notification;

    /// <summary>
    /// Sends a JSON-RPC request and awaits the response, subject to <paramref name="timeout"/>.
    /// Throws <see cref="TimeoutException"/> if the backend does not reply within the window.
    /// </summary>
    public Task<JsonRpcMessage> SendRequestAsync(
        string method, JsonObject? @params, CancellationToken ct, TimeSpan timeout, Func<bool>? isCurrent = null,
        MemberToolDispatchStamp? memberTool = null, Func<string, CancellationToken, Task<bool>>? checkAction = null) =>
        SendRequestCoreAsync(method, @params, ct, timeout, isCurrent, memberTool: memberTool, checkAction: checkAction);

    private async Task<JsonRpcMessage> SendRequestCoreAsync(
        string method, JsonObject? @params, CancellationToken ct, TimeSpan timeout,
        Func<bool>? isCurrent = null, bool memberToolPage = false, MemberToolDispatchStamp? memberTool = null,
        Func<string, CancellationToken, Task<bool>>? checkAction = null)
    {
        var id = Interlocked.Increment(ref _reqId);
        var key = id.ToString();
        var tcs = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        if (memberToolPage) _memberToolPages[key] = 0;
        try
        {
            var line = JsonRpcMessage.Request(JsonValue.Create(id), method, @params);
            await SendLineAsync(line, ct, isCurrent: isCurrent, memberTool: memberTool, checkAction: checkAction);
            return await tcs.Task.WaitAsync(timeout, ct);
        }
        catch
        {
            _pending.TryRemove(key, out _);
            throw;
        }
        finally
        {
            if (memberToolPage) _memberToolPages.TryRemove(key, out _);
        }
    }

    public Task SendNotificationAsync(string method, JsonObject? @params, CancellationToken ct)
    {
        var line = JsonRpcMessage.Notification(method, @params);
        return SendLineAsync(line, ct);
    }

    private async Task SendLineAsync(string line, CancellationToken ct, bool rejectingRequest = false,
        Func<bool>? isCurrent = null, MemberToolDispatchStamp? memberTool = null,
        Func<string, CancellationToken, Task<bool>>? checkAction = null)
    {
        // A publisher may have only one outstanding offer per session. Wait
        // before reading authority or assigning the sequence, and release as
        // soon as the frame is handed off, before waiting for any RPC reply.
        if (_memberHandoff is not null) await _memberHandoff.WaitAsync(ct);
        try { await ForwardLineAsync(line, ct, rejectingRequest, isCurrent, memberTool, checkAction); }
        finally { _memberHandoff?.Release(); }
    }

    private async Task ForwardLineAsync(string line, CancellationToken ct, bool rejectingRequest, Func<bool>? isCurrent,
        MemberToolDispatchStamp? memberTool, Func<string, CancellationToken, Task<bool>>? checkAction)
    {
        if ((memberTool is not null || checkAction is not null) && _authorizeSend is null)
            throw new InvalidOperationException("Session authority is unavailable.");
        if (_authorizeSend is not null)
        {
            var message = JsonRpcMessage.Parse(line);
            // A methodless frame is allowed only for the rejection generated below.
            if ((message.Method is null && !(rejectingRequest && message.IsResponse)) ||
                !await _authorizeSend(message.Method, message.Params, ct) || !_isAlive)
                throw new InvalidOperationException("Session authority is unavailable.");
            // The service check may have waited behind another frame. Only a
            // decision for this exact pending operation may authorize its name.
            if (message.Method == "tools/call" &&
                (checkAction is null || message.Params?["name"] is not JsonValue value ||
                 !value.TryGetValue<string>(out var name) || string.IsNullOrEmpty(name) ||
                 !await checkAction(name, ct) || !_isAlive))
                throw new InvalidOperationException("Session action is unavailable.");
        }
        ct.ThrowIfCancellationRequested();
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        if (isCurrent is not null && !isCurrent())
            throw new InvalidOperationException("Session tool definition is unavailable.");
        var seq = (ulong)Interlocked.Increment(ref _seq);
        var frame = new RelayFrame
        {
            SessionId = SessionId,
            SequenceNumber = seq,
            Direction = "client_to_server",
            Ciphertext = ByteString.CopyFrom(bytes),
            Enc = 0,
        };
        // SF-1 (adversarial review): the forwarding result was previously discarded, so a missing
        // route silently left the caller waiting out the full handshake/tool timeout. Use the
        // detailed outcome here: fail fast for every non-delivery, but authorize an automatic
        // retry only when the routing layer proves that no transport attempted the frame.
        var outcome = memberTool is null
            ? await _forwardFrame(_senderSentinel, frame, ct)
            : await _forwardMemberToolFrame(_senderSentinel, frame, memberTool, ct);
        if (outcome == FrameForwardOutcome.GrantUnavailable)
            throw new BackendApprovalUnavailableException();
        if (outcome != FrameForwardOutcome.Delivered)
        {
            OnClosed("backend unreachable");
            if (outcome == FrameForwardOutcome.PeerUnavailable)
            {
                // No transport attempted delivery. Callers may safely open a fresh session and
                // retry without risking duplicate tool execution.
                throw new BackendRequestNotDeliveredException();
            }

            // Policy rejection and ambiguous gRPC/NATS failures must never enter the automatic
            // retry path. The backend may have accepted a frame whose acknowledgement was lost.
            throw new InvalidOperationException($"backend frame delivery failed: {outcome}");
        }
    }

    /// <summary>
    /// Feed raw inbound frame bytes (newline-delimited JSON-RPC), called ONLY from
    /// <c>SpaceMcpAggregatorGrain.OnDeliveryAsync</c>.
    /// </summary>
    public async Task OnInboundBytesAsync(byte[] bytes, uint enc, CancellationToken ct)
    {
        if (enc != 0)
        {
            // N3: fail closed. Space-MCP backend sessions are always plaintext (enc=0, forced
            // peer_supports_e2e=false at admission — there is no cipher to ever install here).
            // A nonzero enc is either a protocol error or an injection attempt; never parse it
            // as plaintext JSON-RPC.
            OnClosed("e2e protocol error (unsupported enc, Space-MCP backend sessions are always plaintext)");
            return;
        }

        var lines = new List<string>();
        lock (_bufferLock)
        {
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            var count = _decoder.GetChars(bytes, 0, bytes.Length, chars, 0, flush: false);
            // Look for line ends only in what just arrived: a large message comes in many frames,
            // and scanning the whole buffer for each of them costs the square of its size.
            var rest = chars.AsSpan(0, count);
            int nl;
            while ((nl = rest.IndexOf('\n')) >= 0)
            {
                lines.Add(_buffer.Append(rest[..nl]).ToString());
                _buffer.Clear();
                rest = rest[(nl + 1)..];
            }
            _buffer.Append(rest);
        }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (TryReceiveMemberToolPage(line)) continue;
            JsonRpcMessage m;
            try { m = JsonRpcMessage.Parse(line); }
            catch { continue; } // skip malformed line

            if (m.IsResponse && m.IdAsString is { } id)
            {
                if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(m);
            }
            else if (m.IsNotification && m.Method is { } method)
            {
                if (method == "notifications/tools/list_changed") ToolWatch?.Changed();
                Notification?.Invoke(method, m.Params);
            }
            else if (m.Method is not null && m.Id is not null)
            {
                // SF-9 (plan-review correction): a backend-initiated request (sampling/
                // elicitation/roots/etc) is answered with a JSON-RPC error, never silently
                // ignored — the CLI aggregator's "ignored" behaviour is acceptable for its
                // single-consumer stdio client, not for a shared cloud service.
                var error = JsonRpcMessage.Error(m.Id, -32601,
                    "server-initiated requests are not supported by the Korat aggregator");
                await SendLineAsync(error, ct, rejectingRequest: true);
            }
            // Other notifications are ignored.
        }
    }

    // Identify replies for member listing requests directly from the received JSON.
    // Inspecting a lazy JsonObject first can throw on duplicate envelope keys, and
    // reserializing it before validation could lose information about the original page.
    private bool TryReceiveMemberToolPage(string line)
    {
        if (_memberToolPages.IsEmpty) return false;

        JsonDocument envelope;
        var unambiguous = true;
        try { envelope = JsonDocument.Parse(line, MemberToolDefinitions.StrictJson); }
        catch (JsonException)
        {
            // Only invalid JSON needs a second pass, to identify the waiting
            // member page when an otherwise parseable envelope has duplicate keys.
            unambiguous = false;
            try { envelope = JsonDocument.Parse(line); }
            catch (JsonException) { return false; }
        }
        using (envelope)
        {
            var root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            // Backend-originated requests have their own identifier space.
            if (root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String
                && !root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _))
                return false;

            var matchingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("id")) continue;
                var value = property.Value;
                // Our identifiers are decimal numbers. Preserve the existing
                // acceptance of string identifiers containing the same number.
                string? id;
                try
                {
                    id = value.ValueKind switch
                    {
                        JsonValueKind.Number => value.GetRawText(),
                        JsonValueKind.String => value.GetString(),
                        _ => null,
                    };
                }
                catch (InvalidOperationException) { continue; }
                if (id is not null && _memberToolPages.ContainsKey(id)) matchingIds.Add(id);
            }
            if (matchingIds.Count == 0) return false;

            // Requests and responses cannot share one envelope.
            var response = unambiguous && !root.TryGetProperty("method", out _)
                ? JsonRpcMessage.Parse(line)
                : null;

            foreach (var id in matchingIds)
            {
                if (!_pending.TryRemove(id, out var completion)) continue;
                if (response is not null) completion.TrySetResult(response);
                else completion.TrySetException(MemberToolDefinitions.InvalidListing());
            }
            return true;
        }
    }

    /// <summary>Mark the session dead and fault any in-flight requests.</summary>
    public void OnClosed(string? reason)
    {
        _isAlive = false;
        RetireActions();
        ToolWatch?.Closed();
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(new InvalidOperationException(
                    $"session closed{(string.IsNullOrEmpty(reason) ? "" : $": {reason}")}"));
        }
    }

    public async Task InitializeAsync(CancellationToken ct, TimeSpan? handshakeTimeout = null)
    {
        var timeout = handshakeTimeout ?? HandshakeTimeout;
        var @params = new JsonObject
        {
            ["protocolVersion"] = McpProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "korat-space",
                ["version"] = "1",
            },
        };
        var response = await SendRequestAsync("initialize", @params, ct, timeout);
        var result = JsonNode.Parse(response.Raw())?["result"] as JsonObject
            ?? throw new InvalidOperationException("Backend initialization failed.");
        Capabilities = result["capabilities"] as JsonObject
            ?? throw new InvalidOperationException("Backend omitted its capabilities.");
        await SendNotificationAsync("notifications/initialized", null, ct);
    }

    public async Task<IReadOnlyList<ToolInfo>> ListToolsAsync(CancellationToken ct, TimeSpan? handshakeTimeout = null)
    {
        var (tools, _) = await ReadToolListingAsync(false, ct, handshakeTimeout);
        return tools;
    }

    internal async Task<MemberToolListing> ReadToolListingAsync(
        bool forMember, CancellationToken ct, TimeSpan? handshakeTimeout = null)
    {
        if (!forMember || ToolWatch is null)
            return await ReadListingCoreAsync(forMember, ct, handshakeTimeout);

        var attempt = await ToolWatch.BeginAsync(ct);
        try
        {
            var before = Supports("tools") ? await ToolWatch.ReadStampAsync(attempt, ct) : null;
            var listing = await ReadListingCoreAsync(true, ct, handshakeTimeout);
            if (Supports("tools"))
            {
                var after = before is not null ? await ToolWatch.ReadStampAsync(attempt, ct) : null;
                var next = await ToolWatch.CompleteAsync(attempt, listing.Definitions!, ct, allowStreamRetry: true);
                if (next.Status == MemberToolStatus.Pending && ToolWatch.IsPending(next))
                {
                    // The first GET opened while the initial pages were in flight.
                    // Re-read only discovery, once, under its own pinned attempt.
                    // The first valid service-wide response survives a failed retry.
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        var retryBefore = await ToolWatch.ReadStampAsync(next, limit.Token);
                        var fresh = await ReadListingCoreAsync(true, limit.Token, handshakeTimeout);
                        var retryAfter = retryBefore is not null ? await ToolWatch.ReadStampAsync(next, limit.Token) : null;
                        var result = await ToolWatch.CompleteAsync(next, fresh.Definitions!, limit.Token);
                        if (result.Status == MemberToolStatus.Current)
                            return fresh with { Witness = ToolWatch.CreateWitness(result, retryBefore, retryAfter) };
                    }
                    catch
                    {
                        await ToolWatch.FailAsync(next);
                        ct.ThrowIfCancellationRequested();
                    }
                }
                else
                    return listing with { Witness = ToolWatch.CreateWitness(next, before, after) };
            }
            else
                await ToolWatch.FailAsync(attempt);
            return listing;
        }
        catch
        {
            await ToolWatch.FailAsync(attempt);
            throw;
        }
        finally
        {
            // A change or close can retire evidence while these pages are still
            // running. Only the end of the listing finishes this physical attempt.
            await ToolWatch.FinishObservationAsync(attempt);
        }
    }

    private async Task<MemberToolListing> ReadListingCoreAsync(
        bool forMember, CancellationToken ct, TimeSpan? handshakeTimeout)
    {
        var timeout = handshakeTimeout ?? HandshakeTimeout;
        var arr = Supports("tools")
            ? await ListAllAsync("tools/list", "tools", ct, timeout, memberTools: forMember)
            : new JsonArray();
        var definitions = forMember ? MemberToolDefinitions.Capture(arr) : null;
        var list = new List<ToolInfo>();
        try
        {
            foreach (var node in arr)
            {
                if (node is JsonObject t && ToolInfo.FromBackend(Slug, t) is { } tool)
                    list.Add(tool);
            }
        }
        catch (Exception e) when (forMember && e is InvalidOperationException or ArgumentException or JsonException)
        {
            throw MemberToolDefinitions.InvalidListing();
        }
        // The grain owns installation of member catalogs and versions, after
        // validating the authority, current backend and refresh ordering.
        if (!forMember) _tools = list;
        return new(list, definitions);
    }

    public async Task ListContentAsync(CancellationToken ct)
    {
        // Publish one complete snapshot: a failed page must not replace a good catalog with
        // a truncated one. Not every server implements templates, even if it has resources.
        var resources = Supports("resources")
            ? await ListAllAsync("resources/list", "resources", ct, HandshakeTimeout) : new JsonArray();
        var templates = Supports("resources")
            ? await ListAllAsync("resources/templates/list", "resourceTemplates", ct, HandshakeTimeout, optional: true)
            : new JsonArray();
        var prompts = Supports("prompts")
            ? await ListAllAsync("prompts/list", "prompts", ct, HandshakeTimeout) : new JsonArray();
        Resources = resources;
        ResourceTemplates = templates;
        Prompts = prompts;
    }

    private async Task<JsonArray> ListAllAsync(string method, string field, CancellationToken ct,
        TimeSpan timeout, bool optional = false, bool memberTools = false)
    {
        var all = new JsonArray();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var totalBytes = 0;
        for (var page = 0; page < 100; page++)
        {
            var response = await SendRequestCoreAsync(method,
                cursor is null ? null : new JsonObject { ["cursor"] = cursor }, ct, timeout,
                memberToolPage: memberTools);
            try
            {
                var raw = response.Raw();
                totalBytes += Encoding.UTF8.GetByteCount(raw);
                if (totalBytes > 8 * 1024 * 1024)
                    throw new InvalidOperationException("Backend catalog exceeded the size limit.");
                var envelope = JsonNode.Parse(raw,
                    documentOptions: memberTools ? MemberToolDefinitions.StrictJson : default)!;
                if (memberTools && envelope.AsObject().ContainsKey("error"))
                    throw MemberToolDefinitions.InvalidListing();
                if (optional && envelope["error"]?["code"] is JsonValue code
                    && code.TryGetValue<int>(out var c) && c == -32601 && cursor is null)
                    return all;
                if (envelope["result"] is not JsonObject result || result[field] is not JsonArray items)
                    throw new InvalidOperationException($"Backend returned an invalid {method} page.");
                foreach (var item in items)
                {
                    if (all.Count >= 10_000)
                        throw new InvalidOperationException("Backend catalog exceeded the item limit.");
                    all.Add(item?.DeepClone());
                }
                if (result["nextCursor"] is null)
                {
                    if (memberTools && result.ContainsKey("nextCursor"))
                        throw MemberToolDefinitions.InvalidListing();
                    return all;
                }
                if (result["nextCursor"] is not JsonValue value || !value.TryGetValue<string>(out cursor)
                    || string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                    throw new InvalidOperationException("Backend returned an invalid or repeated cursor.");
            }
            catch (Exception e) when (memberTools && e is InvalidOperationException or ArgumentException or JsonException)
            {
                throw MemberToolDefinitions.InvalidListing();
            }
        }
        throw new InvalidOperationException("Backend catalog exceeded the page limit.");
    }
}

/// <summary>
/// The relay route was absent, so the request frame was not delivered to the backend. This is the
/// only tools/call failure that is safe to retry automatically on a newly opened backend session.
/// </summary>
internal sealed class BackendRequestNotDeliveredException()
    : InvalidOperationException("backend request was not delivered");

internal sealed class BackendApprovalUnavailableException()
    : InvalidOperationException("backend approval unavailable");
