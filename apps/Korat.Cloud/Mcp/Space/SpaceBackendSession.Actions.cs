using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Cloud.Mcp.Space;

internal sealed partial class SpaceBackendSession
{
    private readonly SessionRoutingTable _actionRouter;
    // No entry in _pending or the line decoder. A numeric id can be reused on
    // another connection. Only this backend owns these server-issued attempts.
    private readonly ConcurrentDictionary<Guid, ActionWaiter> _actions = new();

    // An unrelated message cannot consume the waiter. A proven reply that
    // lost authority can terminate it without releasing any content.
    internal readonly record struct ActionReception(bool Verified, MemberActionResult? Result);

    private sealed class ActionWaiter(MemberActionDispatch dispatch, Func<bool> current,
        Func<MemberActionReply, Func<bool>, CancellationToken, Task<ActionReception>> accept,
        CancellationTokenSource lifetime)
    {
        internal MemberActionDispatch Dispatch => dispatch;
        internal CancellationToken Token { get; } = lifetime.Token;
        internal readonly TaskCompletionSource<MemberActionResult?> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Current => !Token.IsCancellationRequested && DateTimeOffset.UtcNow < dispatch.ExpiresAt && current();
        internal Task<ActionReception> AcceptAsync(MemberActionReply reply, Func<bool> belongs) =>
            accept(reply, belongs, Token);
        internal void Retire()
        {
            Result.TrySetResult(null);
            try { _ = lifetime.CancelAsync(); }
            catch (ObjectDisposedException) { /* The request's finally already retired it. */ }
        }
    }

    internal void RetireActions()
    {
        foreach (var item in _actions)
            if (_actions.TryRemove(item)) item.Value.Retire();
    }

    internal async Task<bool> ReceiveActionAsync(MemberActionReceipt receipt)
    {
        if (receipt?.Dispatch is not { } dispatch || !_actions.TryGetValue(dispatch.AttemptId, out var pending) ||
            pending.Dispatch != dispatch || !Belongs() || receipt.TryRead() is not { } reply) return false;
        bool Belongs() => _isAlive && !pending.Token.IsCancellationRequested &&
            DateTimeOffset.UtcNow < dispatch.ExpiresAt &&
            _actions.TryGetValue(dispatch.AttemptId, out var active) && ReferenceEquals(active, pending);

        // Check a fully decoded immutable copy. A malformed or unconfirmed
        // callback must not displace a legitimate callback on another turn.
        ActionReception decision;
        try { decision = await pending.AcceptAsync(reply, Belongs); }
        catch (OperationCanceledException) when (pending.Token.IsCancellationRequested) { return false; }
        if (!decision.Verified || !Belongs() ||
            !_actions.TryRemove(new KeyValuePair<Guid, ActionWaiter>(dispatch.AttemptId, pending))) return false;
        var result = pending.Current ? decision.Result : null;
        return pending.Result.TrySetResult(result) && result is not null;
    }

    internal async Task<MemberActionResult?> SendActionAsync(MemberActionTicket ticket, JsonObject parameters,
        DateTimeOffset expiry, Func<bool> current, Func<CancellationToken, Task<bool>> authorize,
        Func<MemberActionReply, Func<bool>, CancellationToken, Task<ActionReception>> accept, CancellationToken ct)
    {
        if (_memberHandoff is null || _authorizeSend is null || !_isAlive || !current()) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = deadline.Token;
        var id = Interlocked.Increment(ref _reqId);
        var bytes = Encoding.UTF8.GetBytes(JsonRpcMessage.Request(JsonValue.Create(id), "tools/call", parameters) + "\n");
        var dispatch = MemberActionOffer.Freeze(ticket, bytes, expiry);
        if (dispatch.Evidence.SessionId != SessionId || dispatch.Evidence.ServerId != ServerId) return null;

        var pending = new ActionWaiter(dispatch, current, accept, deadline);
        if (!_actions.TryAdd(dispatch.AttemptId, pending)) return null;
        var offered = false;
        var received = false;
        try
        {
            // Share ordering with ordinary frames through the start decision
            // only. Neither waiting for a reply nor accepting one takes this gate.
            await _memberHandoff.WaitAsync(token);
            try
            {
                if (!_isAlive || !pending.Current || !await authorize(token) || !_isAlive || !pending.Current)
                    return null;
                var frame = new RelayFrame
                {
                    SessionId = SessionId,
                    SequenceNumber = (ulong)Interlocked.Increment(ref _seq),
                    Direction = "client_to_server",
                    Ciphertext = ByteString.CopyFrom(bytes)
                };
                offered = true;
                var outcome = await _actionRouter.ForwardRestrictedMemberToolAsync(_senderSentinel, frame, dispatch, token);
                if (outcome != FrameForwardOutcome.Delivered || !_isAlive || !pending.Current) return null;
            }
            finally { _memberHandoff.Release(); }

            var result = await pending.Result.Task.WaitAsync(token);
            if (!_isAlive || !pending.Current || result is null || result.Source.Dispatch != dispatch) return null;
            received = true;
            return result;
        }
        finally
        {
            _actions.TryRemove(new KeyValuePair<Guid, ActionWaiter>(dispatch.AttemptId, pending));
            if (offered && !received)
            {
                // The original Orleans call can have returned before the caller
                // cancelled. Send a distinct, bounded command to that worker.
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _actionRouter.CancelRestrictedMemberToolAsync(dispatch, budget.Token).WaitAsync(budget.Token); }
                catch (Exception) { /* Stopping a wait never confirms worker completion. */ }
            }
        }
    }
}
