using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Spaces;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    // The public entry points keep refusing restricted calls until HTTP can
    // consume the typed result. Only this internal path creates a waiter.
    internal async Task<MemberActionResult?> DispatchSelectedActionAsync(string jsonRpc, CancellationToken ct,
        DateTimeOffset? requestDeadline = null)
    {
        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var limit = now.Add(SpaceBackendSession.ToolCallTimeout);
        var expiry = requestDeadline is { } earlier && earlier < limit ? earlier : limit;
        if (expiry <= now) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(expiry - now);
        var outcome = await DispatchSelectedCoreAsync(jsonRpc, expiry, budget.Token);
        ct.ThrowIfCancellationRequested();
        return !budget.IsCancellationRequested && DateTimeOffset.UtcNow < expiry ? outcome : null;
    }

    private async Task<MemberActionResult?> DispatchSelectedCoreAsync(string jsonRpc, DateTimeOffset expiry, CancellationToken ct)
    {
        try
        {
            if (Member is not { } pin || CaptureActionRequest() is not
                { Backend: { } backend, Access: MemberServicePolicy policy } request ||
                !request.SamePublication() ||
                JsonNode.Parse(jsonRpc, documentOptions: MemberToolDefinitions.StrictJson) is not JsonObject root ||
                root["jsonrpc"]?.GetValue<string>() != "2.0" || root.ContainsKey("result") || root.ContainsKey("error") ||
                root["id"] is not JsonValue id || !(id.TryGetValue<string>(out _) || id.TryGetValue<long>(out _)) ||
                root["method"]?.GetValue<string>() != "tools/call" || root["params"] is not JsonObject parameters ||
                parameters["name"]?.GetValue<string>() is not { Length: > 0 } name ||
                parameters.ContainsKey("arguments") && parameters["arguments"] is not JsonObject ||
                !_catalog.TryResolve(name, out var route) ||
                route is not { Kind: RouteKind.Tool, OriginalName: { } original } || route.ServerId != pin.ServerId ||
                SelectMemberTool(route) is not { Evidence: { } evidence } definition) return null;

            var message = JsonRpcMessage.Parse(jsonRpc);
            var args = new JsonObject { ["name"] = original,
                ["arguments"] = parameters["arguments"]?.DeepClone() ?? new JsonObject() };
            bool Live() => !ct.IsCancellationRequested && DateTimeOffset.UtcNow < expiry && request.SamePublication() &&
                _catalog.TryResolve(name, out var current) && current == route && MemberToolIsCurrent(route, definition);

            if (await ResolveMemberTargetAsync(pin.ServerId, ct, requestOnly: true) is null || !Live() ||
                await SelectActionAsync(request, route, definition, ct) is not
                    { Ticket: { Selection: not null } ticket } selected ||
                !ReferenceEquals(selected.Request, request) || !Live() ||
                ticket.Admission.SessionId != backend.SessionId || ticket.Name != original) return null;

            async Task<bool> Recheck(CancellationToken token)
            {
                if (!Live() || token.IsCancellationRequested) return false;
                var verdict = await policy.RecheckAsync(request.Context, original, ticket, token);
                return verdict is { Client: MemberActionClient.Selected } && verdict.Ticket == ticket &&
                    !token.IsCancellationRequested && Live();
            }

            async Task<bool> Authorize(CancellationToken token) =>
                Live() && await ResolveMemberTargetAsync(pin.ServerId, token, requestOnly: true) is not null &&
                await Recheck(token);

            async Task<SpaceBackendSession.ActionReception> Accept(MemberActionReply reply, Func<bool> belongs,
                CancellationToken token)
            {
                if (reply.Dispatch.Evidence != evidence.Dispatch) return default;
                var proof = await policy.ReadReceiptAsync(request.Context, ticket, reply, belongs, token);
                if (proof == MemberReceiptProof.Missing) return default;
                if (proof != MemberReceiptProof.Confirmed || !belongs() || !Live()) return new(true, null);
                var result = MemberActionResult.Map(reply, message);
                if (result is null || !Live() || !reply.IsRefusal && !await Recheck(token)) return new(true, null);
                return new(true, belongs() && Live() ? result : null);
            }

            var received = await backend.SendActionAsync(ticket, args, expiry, Live, Authorize, Accept, ct);
            // Forwarding can still be waiting on a different continuation
            // even after a callback won. Require a new decision here.
            if (received is null || !Live() || !received.Source.IsRefusal && !await Recheck(ct)) return null;
            return Live() ? received : null;
        }
        catch (Exception)
        {
            // No fallback through the ordinary dispatcher after an ambiguous outcome.
            return null;
        }
    }

    public async Task<bool> ReceiveActionAsync(MemberActionReceipt receipt)
    {
        if (receipt?.Dispatch?.Evidence is not { SessionId: { } session } || Member is null ||
            !_backendsBySessionId.TryGetValue(session, out var backend) || !IsCurrentBackend(backend)) return false;
        return await backend.ReceiveActionAsync(receipt);
    }
}
