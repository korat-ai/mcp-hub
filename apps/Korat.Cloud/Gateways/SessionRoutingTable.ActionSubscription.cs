using Korat.Cloud.Mcp.Space;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

public sealed partial class SessionRoutingTable
{
    // Only isolated callers of the internal constructor opt into action transfer.
    private readonly IServiceScopeFactory? _actionScopes;

    private async Task<IAsyncDisposable> SubscribeAgentTransfersAsync(NatsRelayBackplane nats, AgentStreamEntry entry,
        Func<GatewayToNodeMessage, Guid?, CancellationToken, Task> transfer, CancellationToken ct)
    {
        var ordinary = await nats.SubscribeTransferAsync(entry.Connection, transfer, ct,
            (attempt, session, budget) => WithholdClosedTransferAsync(entry, attempt, session, budget));
        if (_actionScopes is null || _transfers is null || entry.Writer is not IMemberActionReplyWriter ||
            entry.TransferTarget is not { } target || target.ReceiverId == Guid.Empty ||
            !MemberReplyPacket.ValidConnection(entry.Connection.Value) ||
            entry.Connection != SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle))
            return ordinary;

        bool Bound(string session)
        {
            lock (_agentRegistrationGate)
                return CanWriteToAgentRegistration(entry) && entry.BackendSessions?.Contains(session) == true;
        }

        try
        {
            var replies = await nats.SubscribeRepliesAsync(target.ReceiverId, entry.Connection, Bound,
                (packet, closing, token) => OnActionMessageAsync(entry, packet, closing, token), ct);
            return new AgentTransferSubscriptions(entry, ordinary, replies);
        }
        catch
        {
            await DisposeSubscriptionAsync(entry, ordinary);
            throw;
        }
    }

    private async Task OnActionMessageAsync(AgentStreamEntry entry, MemberReplyPacket packet, bool closing,
        CancellationToken ct)
    {
        var draining = closing;
        var d = packet.Reply.Dispatch;
        if (entry.TransferTarget?.ReceiverId != d.ReceiverId || d.Evidence.ConnectionId != entry.Connection.Value)
            return;
        lock (_agentRegistrationGate)
        {
            // Never offer a packet to a registration still being installed.
            if (entry.Subscription is null && !entry.Closed) return;
            closing |= !CanWriteToAgentRegistration(entry) ||
                entry.BackendSessions?.Contains(d.Evidence.SessionId) != true;
        }

        // A packet already dequeued as the registration closed still belongs
        // to this receiver. Give only the withholding path a fresh deadline.
        if (closing && !draining)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await ReceiveActionTransferAsync(entry, packet, true, budget.Token);
        }
        else
            await ReceiveActionTransferAsync(entry, packet, closing, ct);
    }

    // Both observers belong to this exact registration, even when setup
    // returns after replacement. Start both cancellations before waiting.
    private sealed class AgentTransferSubscriptions(AgentStreamEntry entry, IAsyncDisposable ordinary,
        IAsyncDisposable replies) : IAsyncDisposable, IObservedSubscription
    {
        public bool Listening => ordinary is IObservedSubscription { Listening: true } &&
            replies is IObservedSubscription { Listening: true };

        public ValueTask DisposeObservedAsync() => DisposeAsync();

        public ValueTask DisposeAsync() =>
            new(Task.WhenAll(DisposeSubscriptionAsync(entry, ordinary), replies.DisposeAsync().AsTask()));
    }
}
