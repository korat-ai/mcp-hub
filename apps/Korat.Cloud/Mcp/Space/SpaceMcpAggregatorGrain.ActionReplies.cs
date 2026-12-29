using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Spaces;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    // A selected-only fixture uses exactly the same selection and send as the server RPC.
    internal async Task<MemberActionResult?> DispatchSelectedActionAsync(string jsonRpc, CancellationToken ct,
        DateTimeOffset? requestDeadline = null) =>
        (await DispatchMemberCallAsync(jsonRpc, ct, requestDeadline, selectedOnly: true)).ReadSelected(jsonRpc);

    public Task<MemberToolDispatch> DispatchMemberToolCallAsync(string jsonRpc, CancellationToken ct) =>
        DispatchMemberCallAsync(jsonRpc, ct, requestDeadline: null, selectedOnly: false);

    private async Task<MemberToolDispatch> DispatchMemberCallAsync(string jsonRpc, CancellationToken ct,
        DateTimeOffset? requestDeadline, bool selectedOnly)
    {
        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var limit = now.Add(SpaceBackendSession.ToolCallTimeout);
        var expiry = requestDeadline is { } earlier && earlier < limit ? earlier : limit;
        if (Member is null || expiry <= now) return MemberToolDispatch.Withheld();
        // The HTTP caller may live on another node. Stop this silo's selected
        // requests as well, including those already waiting for a worker reply.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, HubStopping);
        budget.CancelAfter(expiry - now);
        try
        {
            if (JsonNode.Parse(jsonRpc, documentOptions: MemberToolDefinitions.StrictJson) is not JsonObject root)
                return MemberToolDispatch.Withheld();
            var message = JsonRpcMessage.Parse(jsonRpc);
            if (message.Method != "tools/call" || message.IsResponse || _tornDown || !_initialized)
                return MemberToolDispatch.Withheld();
            if (message.Id is null)
            {
                // An explicitly null/invalid ID is not a notification.
                return !root.ContainsKey("id") && !root.ContainsKey("error") && !root.ContainsKey("result")
                    ? MemberToolDispatch.FromOrdinary(new(null, SpaceMcpToolCallReason.InvalidRequest))
                    : MemberToolDispatch.Withheld();
            }
            var outcome = await DispatchToolRouteAsync(message, attributeTool: true, root, expiry,
                budget.Token, selectedOnly);
            ct.ThrowIfCancellationRequested();
            // The selected deadline starts before selection. A compatible call already
            // admitted to the service route retains its existing reopen and send budgets.
            if (outcome.Ordinary is not null) return outcome;
            return !budget.IsCancellationRequested && DateTimeOffset.UtcNow < expiry ? outcome : MemberToolDispatch.Withheld();
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return MemberToolDispatch.Withheld();
        }
    }

    private async Task<MemberToolDispatch> SendSelectedActionAsync(JsonRpcMessage message, JsonObject originalRequest,
        ToolRoute route, PendingAction selected, DateTimeOffset expiry, CancellationToken ct)
    {
        try
        {
            var request = selected.Request;
            var definition = selected.Definition;
            if (request is not { Backend: { } backend, Access: MemberServicePolicy policy } ||
                definition.Evidence is not { } evidence || selected.Ticket is not { Selection: not null } ticket ||
                route.OriginalName is not { } original || ticket.Admission.SessionId != backend.SessionId ||
                ticket.Name != original || !MemberToolDispatch.IsSelectedRequest(originalRequest)) return MemberToolDispatch.Withheld();

            var pin = request.Context.Pin;
            var name = message.Params!["name"]!.GetValue<string>();
            var args = new JsonObject { ["name"] = original,
                ["arguments"] = message.Params["arguments"]?.DeepClone() ?? new JsonObject() };
            bool Live() => !ct.IsCancellationRequested && DateTimeOffset.UtcNow < expiry && request.SamePublication() &&
                _catalog.TryResolve(name, out var current) && current == route && MemberToolIsCurrent(route, definition);

            async Task<bool> Recheck(CancellationToken token)
            {
                if (!Live() || token.IsCancellationRequested) return false;
                var verdict = await policy.RecheckAsync(request.Context, original, ticket, token).WaitAsync(token);
                return verdict is { Client: MemberActionClient.Selected } && verdict.Ticket == ticket &&
                    !token.IsCancellationRequested && Live();
            }

            async Task<bool> Authorize(CancellationToken token) =>
                Live() && await ResolveMemberTargetAsync(pin.ServerId, token, requestOnly: true).WaitAsync(token) is not null &&
                await Recheck(token);

            async Task<SpaceBackendSession.ActionReception> Accept(MemberActionReply reply, Func<bool> belongs,
                CancellationToken token)
            {
                if (reply.Dispatch.Evidence != evidence.Dispatch) return default;
                var proof = await policy.ReadReceiptAsync(request.Context, ticket, reply, belongs, token).WaitAsync(token);
                if (proof == MemberReceiptProof.Missing) return default;
                if (proof != MemberReceiptProof.Confirmed || !belongs() || !Live()) return new(true, null);
                var result = MemberActionResult.Map(reply, message);
                if (result is null || !Live() || !reply.IsRefusal && !await Recheck(token)) return new(true, null);
                return new(true, belongs() && Live() ? result : null);
            }

            var received = await backend.SendActionAsync(ticket, args, expiry, Live, Authorize, Accept, ct);
            // Forwarding can still be waiting on a different continuation
            // even after a callback won. Require a new decision here.
            if (received is null || !Live() || !received.Source.IsRefusal && !await Recheck(ct) || !Live())
                return MemberToolDispatch.Withheld();
            return MemberToolDispatch.FromSelected(received);
        }
        catch (Exception)
        {
            // No fallback through the ordinary dispatcher after an ambiguous outcome.
            return MemberToolDispatch.Withheld();
        }
    }

    public async Task<bool> ReceiveActionAsync(MemberActionReceipt receipt)
    {
        if (receipt?.Dispatch?.Evidence is not { SessionId: { } session } || Member is null ||
            !_backendsBySessionId.TryGetValue(session, out var backend) || !IsCurrentBackend(backend)) return false;
        return await backend.ReceiveActionAsync(receipt);
    }
}
