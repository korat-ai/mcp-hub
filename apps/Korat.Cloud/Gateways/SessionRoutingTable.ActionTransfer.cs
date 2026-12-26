using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;

namespace Korat.Cloud.Gateways;

public sealed partial class SessionRoutingTable
{
    private async Task<MemberReplyOutcome> PublishActionTransferAsync(NatsRelayBackplane broker,
        MemberActionRelease release, Func<CancellationToken, Task<bool>> authorize,
        long remaining, Action chargeOffer, CancellationToken ct)
    {
        if (_transfers is null || !release.Current) return MemberReplyOutcome.Rejected;
        var packet = release.PrepareTransfer();
        var d = packet.Reply.Dispatch;
        var connection = new ConnectionId(d.Evidence.ConnectionId);
        var transfer = MemberActionTransfer.Bind(packet, new(release.Handle, d.ReceiverId));
        if (transfer is null) return MemberReplyOutcome.Rejected;

        try
        {
            // Complete encoding and readiness checks before the final decision.
            // Only a probe without content is sent to an unconfirmed receiver.
            var publish = broker.PrepareReplyPublication(packet, ct);
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                budget.CancelAfter(TimeSpan.FromSeconds(8));
                if (!await broker.CheckReplyReceiverAsync(packet, budget.Token) ||
                    !await AuthorizeOutputAsync(authorize, budget.Token)) return MemberReplyOutcome.Rejected;
            }

            var exceeded = false;
            Task<bool>? Begin(Func<bool> current)
            {
                lock (_agentRegistrationGate)
                {
                    if (_agentStreamsByConnection.ContainsKey(connection) || !current()) return null;
                    if (packet.Reply.Bytes.Length > remaining)
                    {
                        exceeded = true;
                        return null;
                    }
                    chargeOffer();
                    return publish();
                }
            }

            var outcome = await release.ReleaseAsync(transfer, Begin, ct);
            if (outcome == MemberReplyOutcome.Withheld)
            {
                // No callback or substitute refusal after a route decision.
                // A missing reservation is harmless. An unknown write is not a skip.
                await _transfers.FinishActionAsync(transfer, null, withheld: true);
                return exceeded ? MemberReplyOutcome.CapExceeded : MemberReplyOutcome.Rejected;
            }
            return outcome == MemberReplyOutcome.Delivered ? MemberReplyOutcome.Published : outcome;
        }
        catch (Exception)
        {
            // Neither an unknown transport outcome nor a missing acknowledgement
            // may trigger another publish or the local refusal path.
            return MemberReplyOutcome.Unknown;
        }
    }

    private async Task ReceiveActionTransferAsync(AgentStreamEntry entry, MemberReplyPacket packet,
        bool closing, CancellationToken ct)
    {
        if (_transfers is null || _actionScopes is null || entry.TransferTarget is not { } target ||
            MemberActionTransfer.Bind(packet, target) is not { } transfer) return;

        Guid? claim;
        // A packet removed from the live subscription belongs to this
        // registration even if close cancels delivery during the claim.
        // Claim has its own budget. A buffered close also has a drain deadline.
        try { claim = await _transfers.ClaimActionAsync(transfer, closing ? ct : CancellationToken.None); }
        catch (Exception) { return; }
        if (claim is not { } owned) return;

        var outcome = MemberReplyOutcome.Rejected;
        try
        {
            if (closing || ct.IsCancellationRequested) return;
            var invocation = new MemberActionInvocation(_actionScopes, transfer.Dispatch.AttemptId, transfer.Digest);

            async Task<Func<bool>?> ReserveAsync(OrganizationPublications store, CancellationToken token)
            {
                var permit = await store.ReserveReceivedActionAsync(transfer, owned, invocation.Reservation, token);
                if (permit is null || !await store.ActionStartCurrentAsync(permit, true, token)) return null;
                return permit.Current;
            }

            // The source charged the worker budget at publication. Reconstruct
            // authorization on this host after acquiring this exact writer.
            outcome = await DeliverActionReplyAsync(entry, packet.Reply,
                (begin, token) => invocation.RunAsync(ReserveAsync, begin, token),
                authorize: null, remaining: long.MaxValue, chargeOffer: null, ct);
        }
        catch (Exception)
        {
            // DeliverActionReplyAsync preserves uncertainty once a writer has
            // been entered. A cancelled wait before it starts can be withheld.
            outcome = MemberReplyOutcome.Rejected;
        }
        finally
        {
            // The history guard also requires proof of skip or recorded return
            // if a receiver reservation exists. Drain is an independent fact.
            if (outcome != MemberReplyOutcome.Unknown)
                await _transfers.FinishActionAsync(transfer, owned, withheld: outcome != MemberReplyOutcome.Delivered);
        }
    }
}
