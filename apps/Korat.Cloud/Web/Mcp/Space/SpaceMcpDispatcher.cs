using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Microsoft.Extensions.Options;
using OpenIddict.Validation;
using Korat.Mcp;

namespace Korat.Cloud.Web.Mcp.Space;

/// <summary>
/// Space-MCP (increment 1, Task 7): allow-listed Origins for the <c>/mcp/{spaceSeg}</c>
/// responder (Global Constraint "Origin header MUST be validated"). Bound from the optional
/// <c>Korat:Cloud:SpaceMcp</c> config section as a plain singleton record — mirrors
/// <see cref="Korat.Cloud.Web.Spaces.InferenceTimeouts"/>'s own binding style in
/// <c>Program.cs</c> rather than a full <c>IOptions&lt;T&gt;</c> ceremony, since this is a
/// single, rarely-changed array with no per-request reactivity requirement.
///
/// S3 (plan-review correction): an ABSENT <c>Origin</c> header is always allowed regardless of
/// this list's contents — Cursor/Codex/Claude MCP clients send no <c>Origin</c> at all, and the
/// mandatory Space-pinned bearer already defeats DNS-rebinding (a rebound browser page has no
/// token to present). Only a PRESENT-and-not-in-this-list Origin is rejected (403). Defaults to
/// an empty allow-list: inc-1 is dev-only (Global Constraint O1), so nothing needs to be
/// pre-populated until a real browser-based MCP client is expected to reach this endpoint.
/// </summary>
public sealed record SpaceMcpOptions
{
    public string[] AllowedOrigins { get; init; } = [];

    // Internal composition only. No configuration, header or public route
    // enables delivery while recovery and mixed-version operation are pending.
    internal bool MemberActionResponses { get; init; }
}

/// <summary>
/// Space-MCP (increment 1, Task 7): the Streamable-HTTP responder driving
/// <c>POST/GET/DELETE /mcp/{spaceSeg}</c> (Global Constraint "MCP transport"). Every request —
/// regardless of verb — re-authenticates via <see cref="SpaceMcpAuth"/> (never trusting a prior
/// call), validates <c>Origin</c> (S3) and <c>MCP-Protocol-Version</c>, then derives this
/// caller's durable <see cref="SpaceMcpConsumerIdentity"/> before touching any session state.
///
/// <b>POST</b>: <c>initialize</c> mints a fresh CSPRNG <c>Mcp-Session-Id</c> (N5 — a
/// client-supplied one is never honoured — see <see cref="HandlePostAsync"/>) and wraps the
/// aggregator grain's BARE <c>InitializeResult</c> (<see cref="ISpaceMcpAggregatorGrain.InitializeAsync"/>)
/// under the request's own JSON-RPC envelope; every other method requires an existing session
/// and re-validates <see cref="ISpaceMcpAggregatorGrain.GetBindingAsync"/> against THIS caller's
/// own identity/Space before dispatching (SF-5 — the session id is a routing handle, not a
/// credential; a mismatched/unknown/terminated session is always <c>404</c>, never distinguished
/// from "never existed"). inc-1 is single-JSON-response only (open decision #3, no POST-SSE); a
/// notification/response gets <c>202</c> with no body, driven purely off
/// <see cref="ISpaceMcpAggregatorGrain.DispatchAsync"/>'s own null-means-202 contract.
///
/// <b>GET</b>: opens an SSE stream and long-polls <see cref="ISpaceMcpAggregatorGrain.NextListChangedAsync"/>
/// (Task 8, SF-6) — each iteration blocks INSIDE the grain call itself (bounded by the grain's own
/// heartbeat, well under Orleans' 30s response timeout) rather than spinning a local delay; a
/// returned cursor greater than the one this loop already knows about writes a
/// <c>notifications/tools/list_changed</c> SSE event, an unchanged return is a keep-alive no-op.
/// Every iteration re-checks <see cref="ISpaceMcpAggregatorGrain.GetBindingAsync"/> (N2) so a
/// recycled/terminated session closes the stream instead of polling a dead grain forever.
///
/// <b>DELETE</b>: re-validates the binding, then <see cref="ISpaceMcpAggregatorGrain.TerminateAsync"/>
/// (S4) and returns <c>204</c>.
///
/// O2 (plan-review correction, DEFERRED): no per-token active-session cap is enforced here. Each
/// Space-MCP session is one grain + up to N relay sessions, and nothing in this dispatcher bounds
/// how many sessions a single token can hold open concurrently. Deferred per the plan's own O2
/// escape hatch — inc-1 is dev-only (Global Constraint O1 already gates prod rollout on a
/// separate identity-migration story), and the existing per-IP <c>InferencePreAuthPolicy</c> rate
/// limit on this route already bounds the OPEN rate, just not the concurrently-held total. A real
/// cap belongs with the console-facing session list (a future task) rather than a bare in-memory
/// counter a multi-instance Fly deploy couldn't share anyway.
/// </summary>
public sealed class SpaceMcpDispatcher(
    SpaceSlugService slugService,
    ICliTokenService cliTokens,
    IMetadataRepository repository,
    IClusterClient clusterClient,
    SpaceMcpOptions options,
    IOptions<CliOptions> cliOptions,
    OpenIddictValidationService oauthValidation,
    ILogger<SpaceMcpDispatcher> logger,
    SpaceMcpTelemetry telemetry,
    IHostApplicationLifetime hub)
{
    /// <summary>MCP protocol versions accepted on the <c>MCP-Protocol-Version</c> header (Global
    /// Constraint "MCP transport"). Independent of <see cref="SpaceMcpAggregatorGrain"/>'s OWN
    /// echo set (N4) — this one gates the transport-level header on every request, that one
    /// governs what the aggregator echoes back inside a client's <c>initialize</c> params.</summary>
    private static readonly HashSet<string> SupportedProtocolVersions =
        new(StringComparer.Ordinal) { "2025-06-18", "2025-03-26" };

    private const string McpSessionIdHeader = "Mcp-Session-Id";
    private const string McpProtocolVersionHeader = "MCP-Protocol-Version";

    public async Task HandlePostAsync(HttpContext ctx, string? spaceSeg, CancellationToken ct)
    {
        var gate = await AuthenticateAndGateAsync(ctx, spaceSeg, ct);
        if (gate is null)
            return; // a failure branch already wrote the status code.
        var (principal, _) = gate.Value;

        // Global Constraint "MCP transport": Accept must list BOTH application/json and
        // text/event-stream on every POST (inc-1 never actually streams the POST response itself
        // — open decision #3 — but the transport spec requires the client to have declared it
        // could accept either shape).
        if (!AcceptsJsonAndEventStream(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status406NotAcceptable;
            return;
        }

        var bodyText = await ReadBodyOrNullAsync(ctx, ct);
        if (bodyText is null)
            return; // 413 already written.

        JsonRpcMessage msg;
        try
        {
            msg = JsonRpcMessage.Parse(bodyText);
        }
        catch
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (msg.Method == "initialize")
        {
            await HandleInitializeAsync(ctx, principal, msg, bodyText, ct);
            return;
        }

        await HandleSessionPostAsync(ctx, principal, msg, bodyText, ct);
    }

    internal async Task HandleInitializeAsync(
        HttpContext ctx, SpaceMcpPrincipal principal, JsonRpcMessage msg, string bodyText, CancellationToken ct)
    {
        if (msg.Id is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (principal.Member is not null && !await principal.CanDeliverAsync(ct))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Servers may take a while to answer, and the hub waits for its open answers when it stops.
        using var untilStop = CancellationTokenSource.CreateLinkedTokenSource(ct, hub.ApplicationStopping);

        // Never route initialization using a caller-provided session handle.
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var grain = clusterClient.GetGrain<ISpaceMcpAggregatorGrain>(sessionId);
        Task<string>? opening = null;
        try
        {
            untilStop.Token.ThrowIfCancellationRequested();
            var context = new SpaceMcpSessionContext(principal.ConsumerIdentity, principal.SpaceId, principal.Owner);
            opening = principal.Member is { } member
                ? grain.InitializeMemberAsync(context, member, bodyText, untilStop.Token)
                : grain.InitializeAsync(context, bodyText);
            // Interrupt our wait even if a registration ignores cooperative cancellation.
            var response = JsonRpcMessage.Result(msg.Id, await opening.WaitAsync(untilStop.Token));
            var admission = principal.Member is null ? null : await AdmitMemberResponseAsync(grain, principal, sessionId, ct);
            if (principal.Member is not null && admission is null)
            {
                await CleanUpNewMemberSessionAsync(grain, principal);
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            untilStop.Token.ThrowIfCancellationRequested(); // from here on the answer is on its way
            ctx.Response.Headers[McpSessionIdHeader] = sessionId;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(response, ct);
            if (admission is not null)
                await ConfirmMemberResponseAsync(admission);
        }
        catch (OperationCanceledException) when (untilStop.IsCancellationRequested)
        {
            if (opening is not null && principal.Member is { } pin)
            {
                // The RPC can still be waiting for a consumer registration or subscription.
                // Terminate only this handle + pin now, then observe any late completion.
                if (!opening.IsCompleted) _ = ObserveCancelledOpeningAsync(opening, grain, pin);
                await CleanUpNewMemberSessionAsync(grain, principal);
            }
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.Headers.Remove(McpSessionIdHeader);
                ctx.Response.StatusCode = hub.ApplicationStopping.IsCancellationRequested
                    ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound;
            }
        }
        catch (Exception)
        {
            if (principal.Member is not null)
                await CleanUpNewMemberSessionAsync(grain, principal);
            logger.LogError("Space-MCP: initialize failed unexpectedly spaceId={SpaceId}", principal.SpaceId.Value);
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.Headers.Remove(McpSessionIdHeader);
                ctx.Response.StatusCode = hub.ApplicationStopping.IsCancellationRequested
                    ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
            }
        }
    }

    private async Task ObserveCancelledOpeningAsync(Task<string> opening, ISpaceMcpAggregatorGrain grain,
        MemberServicePin pin)
    {
        try { await opening; }
        catch (Exception) { return; } // the grain compensates failed registrations
        // If termination arrived before the initialization RPC, it could not have
        // matched a binding. A late success needs a second, conditional attempt.
        try { await grain.TerminateMemberAsync(pin); }
        catch (Exception) { logger.LogWarning("Space-MCP: late member initialization cleanup incomplete"); }
    }

    private async Task CleanUpNewMemberSessionAsync(ISpaceMcpAggregatorGrain grain, SpaceMcpPrincipal principal)
    {
        try
        {
            // Compare and start teardown on the grain in the same turn.
            if (principal.Member is { } expected)
                await grain.TerminateMemberAsync(expected);
        }
        catch (Exception)
        {
            logger.LogWarning("Space-MCP: member initialization cleanup incomplete");
        }
    }

    private static async Task<bool> MemberSessionIsCurrentAsync(
        ISpaceMcpAggregatorGrain grain, SpaceMcpPrincipal principal, CancellationToken ct)
    {
        if (principal.Member is null)
            return true;
        try
        {
            // Re-read the handle after the access lookup. A close or replacement can
            // interleave with that read even while the service approval itself is current.
            return await principal.CanDeliverAsync(ct)
                && BindingMatches(await grain.GetBindingAsync(), principal)
                && principal.WithinDeadline?.Invoke() == true && !ct.IsCancellationRequested;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // A grant can change while the final binding lookup is in flight. Once the result
    // is ready, have the authority order admission against withdrawal for this handle.
    // Admission does not attest to delivery or to completion of an already started write.
    private static async Task<MemberResponseAdmission?> AdmitMemberResponseAsync(
        ISpaceMcpAggregatorGrain grain, SpaceMcpPrincipal principal, string handle, CancellationToken ct)
    {
        if (principal.AdmitResponse is not { } admit ||
            !await MemberSessionIsCurrentAsync(grain, principal, ct)) return null;
        try
        {
            var admission = await admit(handle, ct);
            return admission is not null && principal.WithinDeadline?.Invoke() == true && !ct.IsCancellationRequested
                ? admission : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<bool> ConfirmMemberResponseAsync(MemberResponseAdmission admission)
    {
        try
        {
            // The HTTP write has finished. Give confirmation its own bounded wait, even
            // when the request was cancelled during the write or storage ignores cancellation.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var confirmed = await admission.ConfirmAsync(deadline.Token).WaitAsync(deadline.Token);
            return confirmed && !deadline.IsCancellationRequested;
        }
        catch (Exception)
        {
            // Leave the HTTP outcome and session as they are. The receipt may remain unconfirmed.
            return false;
        }
    }

    internal async Task HandleSessionPostAsync(
        HttpContext ctx, SpaceMcpPrincipal principal, JsonRpcMessage msg, string bodyText, CancellationToken ct)
    {
        var isToolCall = msg.Method == "tools/call" && msg.IsRequest;
        var trackCall = telemetry.Enabled && isToolCall;
        var started = trackCall ? Stopwatch.GetTimestamp() : 0;

        // As long as nothing of the answer is sent, the app hears that the hub is gone.
        bool EndedByStop()
        {
            if (!hub.ApplicationStopping.IsCancellationRequested) return false;
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            if (trackCall) telemetry.Record(principal, SpaceMcpToolCallReason.InternalError, started);
            return true;
        }

        // Every non-initialize POST requires an existing session — SF-5: the session id alone is
        // never trusted, so every one of these calls re-derives consumerIdentity from THIS
        // request's own bearer (already done in AuthenticateAndGateAsync above) and re-checks the
        // grain's own recorded binding before dispatching anything to it.
        var sessionHeader = ctx.Request.Headers[McpSessionIdHeader].ToString();
        if (string.IsNullOrEmpty(sessionHeader))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            if (trackCall)
                telemetry.Record(principal, SpaceMcpToolCallReason.SessionRequired, started);
            return;
        }

        ISpaceMcpAggregatorGrain existingGrain;
        SpaceMcpBinding? binding;
        try
        {
            existingGrain = clusterClient.GetGrain<ISpaceMcpAggregatorGrain>(sessionHeader);
            binding = await existingGrain.GetBindingAsync();
        }
        catch (Exception) when (trackCall)
        {
            telemetry.Record(principal, SpaceMcpToolCallReason.InternalError, started);
            throw;
        }

        if (!BindingMatches(binding, principal))
        {
            // Unknown, expired, terminated, or bound to a DIFFERENT (consumerIdentity, SpaceId) —
            // all indistinguishable from the caller's point of view, all 404 (SF-5).
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            if (trackCall)
                telemetry.Record(principal, SpaceMcpToolCallReason.SessionMismatch, started);
            return;
        }

        if (!await MemberSessionIsCurrentAsync(existingGrain, principal, ct))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            if (trackCall) telemetry.Record(principal, SpaceMcpToolCallReason.GrantUnavailable, started);
            return;
        }
        if (principal.Member is not null && !MemberMethodAllowed(msg))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (EndedByStop()) return; // the call does not begin any more

        string? result;
        SpaceMcpToolCallResult? observedCall = null;
        MemberActionResult? action = null;
        try
        {
            if (options.MemberActionResponses && isToolCall && principal.Member is not null)
            {
                // Measurement must never choose a different RPC or repeat a
                // selection. A withheld request is not a notification.
                using var untilStop = CancellationTokenSource.CreateLinkedTokenSource(ct, hub.ApplicationStopping);
                var dispatch = await existingGrain.DispatchMemberToolCallAsync(bodyText, untilStop.Token)
                    .WaitAsync(untilStop.Token);
                if (EndedByStop()) return;
                if (dispatch.Ordinary is { Response: { } response } ordinary)
                {
                    result = response;
                    if (trackCall) observedCall = ordinary;
                }
                else if (dispatch.ReadSelected(bodyText) is { } selected)
                {
                    action = selected;
                    // Only a verified, locally generated refusal can take
                    // the ordinary service path. Identical source errors cannot.
                    result = selected.Source.IsRefusal ? selected.Bytes.ToStringUtf8() : null;
                    if (trackCall) observedCall = new(result, selected.Reason, selected.ServerId, selected.ToolId);
                }
                else
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    if (trackCall) telemetry.Record(principal, SpaceMcpToolCallReason.GrantUnavailable, started);
                    return;
                }
            }
            else if (trackCall)
            {
                var call = await existingGrain.DispatchToolCallAsync(bodyText).WaitAsync(hub.ApplicationStopping);
                observedCall = call;
                result = call.Response;
            }
            else
            {
                result = await existingGrain.DispatchAsync(bodyText).WaitAsync(hub.ApplicationStopping);
            }
        }
        catch (OperationCanceledException) when (options.MemberActionResponses && isToolCall &&
            principal.Member is not null && ct.IsCancellationRequested)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            if (trackCall) telemetry.Record(principal, SpaceMcpToolCallReason.GrantUnavailable, started);
            return;
        }
        catch (Exception ex)
        {
            if (EndedByStop()) return;
            if (trackCall)
                telemetry.Record(principal, SpaceMcpToolCallReason.InternalError, started);

            if (isToolCall || principal.Member is not null)
                logger.LogError("Space-MCP: tool dispatch failed unexpectedly spaceId={SpaceId}", principal.SpaceId.Value);
            else
                logger.LogError(ex, "Space-MCP: DispatchAsync failed unexpectedly sessionId={SessionId}", sessionHeader);
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }

        // Keep response I/O outside the dispatch catch. An interrupted
        // write must propagate without a replacement status or body.
        if (action is { Source.IsRefusal: false })
        {
            await WriteActionResponseAsync(ctx.Response, existingGrain, principal, sessionHeader,
                action, trackCall, started, ct);
            return;
        }

        if (result is null)
        {
            if (!await MemberSessionIsCurrentAsync(existingGrain, principal, ct))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                if (trackCall) telemetry.Record(principal, SpaceMcpToolCallReason.GrantUnavailable, started);
                return;
            }

            if (EndedByStop()) return;
            // Notification or a stray response (id absent) — 202 Accepted, no body, per the
            // Streamable-HTTP transport spec.
            ctx.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        var admission = principal.Member is not null
            ? await AdmitMemberResponseAsync(existingGrain, principal, sessionHeader, ct)
            : null;
        if (EndedByStop()) return; // An in-flight write may finish even after the hub starts stopping.
        await WriteBufferedResponseAsync(ctx.Response, principal, result, admission, observedCall, started, telemetry, ct);
    }

    private async Task WriteActionResponseAsync(HttpResponse response, ISpaceMcpAggregatorGrain grain,
        SpaceMcpPrincipal principal, string handle, MemberActionResult result, bool track, long started,
        CancellationToken ct)
    {
        // Stop can cancel the reservation and final checks. Once Begin is called only
        // the client can interrupt the body, and confirmation has its own deadline.
        using var untilStop = CancellationTokenSource.CreateLinkedTokenSource(ct, hub.ApplicationStopping);
        var admission = principal.AdmitAction is { } admit && await MemberSessionIsCurrentAsync(grain, principal, untilStop.Token)
            ? await admit(handle, result, untilStop.Token) : null;
        if (admission is null)
        {
            Withhold();
            return;
        }

        // Scope disposal and a delayed commit can outlive a session.
        MemberResponseAdmission? receipt;
        try
        {
            var write = await admission.WriteAsync(grain, token => MemberSessionIsCurrentAsync(grain, principal, token),
                () => principal.WithinDeadline?.Invoke() == true, Begin, untilStop.Token);
            if (!write.Started)
            {
                Withhold();
                return;
            }
            receipt = write.Receipt;
        }
        catch
        {
            if (track) telemetry.RecordMemberResponse(MemberToolResponseOutcome.WriteInterrupted, result.Reason);
            throw;
        }

        if (track)
            telemetry.Record(principal, result.Reason, started, result.ServerId, result.ToolId);
        var confirmed = receipt is not null && await ConfirmMemberResponseAsync(receipt);
        if (track)
            telemetry.RecordMemberResponse(confirmed ? MemberToolResponseOutcome.WriteReturnedConfirmed
                : MemberToolResponseOutcome.WriteReturnedConfirmationUnknown, result.Reason);

        ValueTask Begin(ReadOnlyMemory<byte> body)
        {
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json";
            return response.Body.WriteAsync(body, ct);
        }

        void Withhold()
        {
            var stopping = hub.ApplicationStopping.IsCancellationRequested;
            response.StatusCode = stopping ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound;
            if (!track) return;
            telemetry.Record(principal, stopping ? SpaceMcpToolCallReason.InternalError : SpaceMcpToolCallReason.GrantUnavailable, started);
            telemetry.RecordMemberResponse(MemberToolResponseOutcome.Withheld, result.Reason);
        }
    }

    internal static async Task WriteBufferedResponseAsync(HttpResponse response, SpaceMcpPrincipal principal,
        string result, MemberResponseAdmission? admission, SpaceMcpToolCallResult? observedCall, long started,
        SpaceMcpTelemetry telemetry, CancellationToken ct)
    {
        var memberCall = principal.Member is not null ? observedCall : null;
        if (principal.Member is not null && admission is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            if (memberCall is not null)
            {
                telemetry.Record(principal, SpaceMcpToolCallReason.GrantUnavailable, started);
                telemetry.RecordMemberResponse(MemberToolResponseOutcome.Withheld, memberCall.Reason);
            }
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        try
        {
            await response.WriteAsync(result, ct);
        }
        catch (Exception)
        {
            if (memberCall is not null)
                telemetry.RecordMemberResponse(MemberToolResponseOutcome.WriteInterrupted, memberCall.Reason);
            throw;
        }
        if (observedCall is { } delivered)
            telemetry.Record(principal, delivered.Reason, started, delivered.ServerId, delivered.ToolId);
        if (admission is not null)
        {
            var confirmed = await ConfirmMemberResponseAsync(admission);
            if (memberCall is not null)
                telemetry.RecordMemberResponse(confirmed ? MemberToolResponseOutcome.WriteReturnedConfirmed
                    : MemberToolResponseOutcome.WriteReturnedConfirmationUnknown, memberCall.Reason);
        }
    }

    public async Task HandleGetAsync(HttpContext ctx, string? spaceSeg, CancellationToken ct)
    {
        var gate = await AuthenticateAndGateAsync(ctx, spaceSeg, ct);
        if (gate is null)
            return;
        var (principal, _) = gate.Value;

        await HandleSessionGetAsync(ctx, principal, ct);
    }

    internal async Task HandleSessionGetAsync(HttpContext ctx, SpaceMcpPrincipal principal, CancellationToken ct)
    {
        // Global Constraint "MCP transport": GET => text/event-stream, or 405.
        if (!AcceptsEventStream(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var sessionHeader = ctx.Request.Headers[McpSessionIdHeader].ToString();
        if (string.IsNullOrEmpty(sessionHeader))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var grain = clusterClient.GetGrain<ISpaceMcpAggregatorGrain>(sessionHeader);
        var binding = await grain.GetBindingAsync();
        if (!BindingMatches(binding, principal))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (principal.Member is not null)
        {
            ctx.Response.StatusCode = await MemberSessionIsCurrentAsync(grain, principal, ct)
                ? StatusCodes.Status405MethodNotAllowed : StatusCodes.Status404NotFound;
            return;
        }

        if (hub.ApplicationStopping.IsCancellationRequested)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        SseWriter.SetSseHeaders(ctx.Response);
        await ctx.Response.StartAsync(ct);

        // Neither side ever ends this stream by itself, and the hub waits for it when it stops.
        using var untilStop = CancellationTokenSource.CreateLinkedTokenSource(ct, hub.ApplicationStopping);
        ct = untilStop.Token;

        // Task 8 (SF-6): the grain's own NextListChangedAsync now BLOCKS (bounded by its internal
        // heartbeat, well under Orleans' 30s response timeout) until either a real bump lands or
        // the heartbeat elapses — that wait IS this loop's pacing now, so there is no separate
        // local Task.Delay spin (Task 7's stub returned instantly, which is why one was needed
        // then). Every iteration still re-checks the binding (N2) so a recycled/terminated session
        // closes the stream instead of polling a dead grain forever.
        var cursor = 0L;
        while (!ct.IsCancellationRequested)
        {
            // N7 (adversarial review, third pass): the binding re-check moved to the TOP of the
            // loop (was previously only at the bottom, AFTER the NextListChangedAsync poll). A
            // just-terminated session (TerminateAsync now also calls BumpListChanged — N7's other
            // half) would otherwise sit inside a fresh, empty activation's NextListChangedAsync
            // long-poll for up to a full ListChangedHeartbeat before this loop ever noticed
            // GetBindingAsync now returns null. Checking first means a DELETE closes an open GET
            // stream immediately: GetBindingAsync on a torn-down activation returns null instantly
            // (never blocks), so this check itself adds no latency.
            SpaceMcpBinding? currentBinding;
            try
            {
                currentBinding = await grain.GetBindingAsync();
            }
            catch (Exception)
            {
                break;
            }
            if (!BindingMatches(currentBinding, principal))
                break;

            SpaceMcpNotifications next;
            try
            {
                next = await grain.NextNotificationsAsync(cursor, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Space-MCP GET-SSE: notification poll failed sessionId={SessionId}", sessionHeader);
                break;
            }

            cursor = next.Cursor;
            if (next.Messages.Length > 0)
            {
                try
                {
                    if (!BindingMatches(await grain.GetBindingAsync(), principal)) break;
                    foreach (var message in next.Messages)
                        await WriteNotificationEventAsync(ctx.Response, message, ct);
                }
                catch
                {
                    // MUST-FIX 4 (adversarial review, third pass): a catch-all, not just
                    // OperationCanceledException — an abrupt client reset during WriteAsync/
                    // FlushAsync throws IOException/ConnectionResetException, which previously
                    // escaped this loop unhandled (recreating the GlitchTip-noise class fixed in
                    // b59d63d). A failed write means the client is gone; break, don't catch-and-
                    // continue.
                    break;
                }
            }
            else
            {
                // Comments keep an otherwise quiet stream alive across idle proxies without
                // pretending the catalog changed. The 15s poll is also bounded below Orleans'
                // grain-call timeout and detects a disconnected HTTP peer on the next write.
                try
                {
                    await WriteKeepAliveEventAsync(ctx.Response, ct);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    public async Task HandleDeleteAsync(HttpContext ctx, string? spaceSeg, CancellationToken ct)
    {
        var gate = await AuthenticateAndGateAsync(ctx, spaceSeg, ct);
        if (gate is null)
            return;
        var (principal, _) = gate.Value;

        await HandleSessionDeleteAsync(ctx, principal, ct);
    }

    internal async Task HandleSessionDeleteAsync(HttpContext ctx, SpaceMcpPrincipal principal, CancellationToken ct)
    {
        var sessionHeader = ctx.Request.Headers[McpSessionIdHeader].ToString();
        if (string.IsNullOrEmpty(sessionHeader))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var grain = clusterClient.GetGrain<ISpaceMcpAggregatorGrain>(sessionHeader);
        var binding = await grain.GetBindingAsync();
        if (!BindingMatches(binding, principal))
        {
            // Terminated/unknown session — DELETE is idempotent-looking to the client either way,
            // but the transport spec calls for 404 on an already-gone session (Global Constraint).
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!await MemberSessionIsCurrentAsync(grain, principal, ct))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (principal.Member is { } expected)
        {
            if (!await grain.TerminateMemberAsync(expected))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }
        else
        {
            await grain.TerminateAsync();
        }
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // ── Shared per-request gate ─────────────────────────────────────────────────

    /// <summary>
    /// Runs the checks EVERY <c>/mcp/{spaceSeg}</c> request (POST/GET/DELETE alike) must pass
    /// before touching any session state: re-authenticate (never trusting a prior call), Origin
    /// allow-list (S3), and <c>MCP-Protocol-Version</c>. Returns <c>null</c> once any branch has
    /// already written a failure status code to <paramref name="ctx"/> — callers must return
    /// immediately in that case, mirroring <see cref="SpaceMcpAuth.AuthenticateAsync"/>'s own
    /// convention.
    /// </summary>
    private async Task<(SpaceMcpPrincipal Principal, ConsumerId ConsumerIdentity)?> AuthenticateAndGateAsync(
        HttpContext ctx, string? spaceSeg, CancellationToken ct)
    {
        var principal = await SpaceMcpAuth.AuthenticateAsync(
            ctx, spaceSeg, slugService, cliTokens, repository, cliOptions.Value, oauthValidation, ct);
        if (principal is null)
            return null; // AuthenticateAsync already wrote 401/403/404.

        // S3: an ABSENT Origin is always allowed; only a PRESENT-and-not-allowlisted Origin is
        // rejected. Cursor/Codex/Claude send no Origin at all — treating "absent" as a failure
        // would break every real MCP client this endpoint targets.
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) &&
            !options.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }

        var protocolVersion = ctx.Request.Headers[McpProtocolVersionHeader].ToString();
        if (!string.IsNullOrEmpty(protocolVersion) && !SupportedProtocolVersions.Contains(protocolVersion))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return null;
        }
        // Absent => treated as the default (2025-03-26) and accepted; nothing further to do here
        // — the resolved default isn't threaded any further, it only gates acceptance.

        // SF-4: the durable identity is now derived INSIDE SpaceMcpAuth (per credential kind),
        // so this layer never branches on how the caller authenticated — it just reads it off
        // the returned principal.
        return (principal, principal.ConsumerIdentity);
    }

    private static bool BindingMatches(SpaceMcpBinding? binding, SpaceMcpPrincipal principal) =>
        binding is not null &&
        binding.ConsumerId == principal.ConsumerIdentity.Value &&
        binding.SpaceId == principal.SpaceId.Value &&
        binding.Member == principal.Member;

    private static bool MemberMethodAllowed(JsonRpcMessage message) =>
        (message.IsRequest && message.Method is "tools/list" or "tools/call" or "ping")
        || (message.Id is null && message.Method == "notifications/initialized");

    private static bool AcceptsJsonAndEventStream(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();

        // N5 (adversarial review, third pass): tolerate wildcards. `curl` (and most quick
        // manual/dev-tool probes) sends the bare default `Accept: */*` with no explicit media
        // types at all — the pre-fix strict "must literally contain both substrings" check
        // rejected that (and an absent header) even though `*/*` unambiguously accepts anything,
        // including both media types this endpoint requires. An absent/empty Accept, or one
        // containing `*/*`, satisfies BOTH halves; `application/*`/`text/*` each satisfy their
        // own half on their own. An Accept that explicitly lists only ONE concrete type (with no
        // matching wildcard covering the other) still fails — this loosens "both types must be
        // spelled out literally", it does not drop the requirement that both are covered somehow.
        if (string.IsNullOrEmpty(accept) || accept.Contains("*/*", StringComparison.OrdinalIgnoreCase))
            return true;

        var acceptsJson = accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            || accept.Contains("application/*", StringComparison.OrdinalIgnoreCase);
        var acceptsEventStream = accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            || accept.Contains("text/*", StringComparison.OrdinalIgnoreCase);
        return acceptsJson && acceptsEventStream;
    }

    private static bool AcceptsEventStream(HttpRequest request) =>
        request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteNotificationEventAsync(HttpResponse response, string payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes($"event: message\ndata: {payload}\n\n");
        await response.Body.WriteAsync(bytes, ct);
        await response.Body.FlushAsync(ct);
    }

    /// <summary>MUST-FIX 2 (adversarial review, third pass): an SSE comment line — RFC-legal per
    /// the Server-Sent-Events spec (any line starting with `:` is a comment, silently ignored by
    /// every real SSE parser, never dispatched as a `message` event) — written on every heartbeat
    /// (cursor-unchanged) iteration of the GET-SSE loop so bytes keep flowing on an otherwise
    /// quiet watch stream.</summary>
    private static async Task WriteKeepAliveEventAsync(HttpResponse response, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(": keepalive\n\n");
        await response.Body.WriteAsync(bytes, ct);
        await response.Body.FlushAsync(ct);
    }

    /// <summary>Reads the request body capped at <see cref="PayloadLimitPolicy.DefaultPerMessageBytes"/>
    /// (mirrors <c>InferenceDispatcher</c>'s own <c>LengthLimitedStream</c> use — same 413-on-overflow
    /// shape). Writes 413 itself and returns <c>null</c> when the body is too large.</summary>
    private static async Task<string?> ReadBodyOrNullAsync(HttpContext ctx, CancellationToken ct)
    {
        var maxBytes = PayloadLimitPolicy.DefaultPerMessageBytes;

        // Fast-path rejection on a declared Content-Length before even opening the limited
        // stream — mirrors InferenceDispatcher's own defense-in-depth pre-check.
        if (ctx.Request.ContentLength is long declaredLength && declaredLength > maxBytes)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }

        try
        {
            using var limited = new LengthLimitedStream(ctx.Request.Body, maxBytes);
            using var reader = new StreamReader(limited, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }
        catch (InvalidDataException)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }
    }

    /// <summary>Length-limited wrapper to prevent unbounded memory consumption on body read —
    /// verbatim copy of <c>InferenceDispatcher.LengthLimitedStream</c> (private to that class, so
    /// duplicated here rather than shared; same precedent as this codebase's two independent
    /// JsonRpcMessage types, see <c>Korat.Cloud.Mcp.Space.JsonRpcMessage</c>'s own doc comment).</summary>
    private sealed class LengthLimitedStream(Stream inner, long max) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= max) throw new InvalidDataException("Request body exceeds maximum allowed size.");
            var n = inner.Read(buffer, offset, (int)Math.Min(count, max - _read));
            _read += n;
            return n;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_read >= max) throw new InvalidDataException("Request body exceeds maximum allowed size.");
            var n = await inner.ReadAsync(buffer.AsMemory(offset, (int)Math.Min(count, max - _read)), ct);
            _read += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
