using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

public sealed partial class SessionRoutingTable
{
    private readonly MemberTransferStore? _transfers;

    private async Task<FrameForwardOutcome> PublishTransferAsync(NatsRelayBackplane nats, ConnectionId address,
        GatewayToNodeMessage message, Func<CancellationToken, Task<bool>>? authorize, CancellationToken ct)
    {
        if (_transfers is null || message.Frame is not { } frame)
            return FrameForwardOutcome.Rejected;
        MemberTransfer? transfer;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            transfer = await _transfers.ReserveAsync(address, frame.SessionId, budget.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Employee transfer reservation could not be confirmed");
            return FrameForwardOutcome.Rejected;
        }

        if (transfer is null) return FrameForwardOutcome.Rejected;
        var submitted = false;
        try
        {
            // Preserve the producer's last check immediately before publication.
            if (authorize is not null && !await AuthorizeOutputAsync(authorize, ct))
                return FrameForwardOutcome.Rejected;
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(message.Frame, frame) || frame.SessionId != transfer.SessionId)
                return FrameForwardOutcome.Rejected;
            submitted = true;
            return ClassifyBackplaneResult(await nats.PublishTransferAsync(address, message, transfer.AttemptId, ct));
        }
        finally
        {
            // Even a failed publication may have handed off bytes. Only a
            // sender which never entered the transport can certify withholding.
            if (!submitted)
                await ConfirmTransferAsync(transfer, MemberTransferOutcome.NotPublished);
        }
    }

    private async Task<bool> ClaimTransferAsync(MemberTransfer transfer, CancellationToken ct)
    {
        if (_transfers is null) return false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            return await _transfers.ClaimAsync(transfer, budget.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Employee transfer claim could not be confirmed");
            return false;
        }
    }

    private async Task WithholdClosedTransferAsync(AgentStreamEntry entry, Guid attempt, string session,
        CancellationToken budget)
    {
        // Closing clears the backend bindings. The original entry and the database
        // still identify this particular attempt, even if the address is reused.
        if (entry.TransferTarget is not { } target || attempt == Guid.Empty ||
            session.Length != 32 || !session.All(char.IsAsciiHexDigitLower) ||
            entry.Connection != SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle)) return;
        lock (_agentRegistrationGate)
        {
            if (!entry.Closed) return;
        }

        var transfer = new MemberTransfer(attempt, target, session);
        if (await ClaimTransferAsync(transfer, budget))
            await ConfirmTransferAsync(transfer, MemberTransferOutcome.Withheld, budget);
    }

    private async Task ReceiveTransferAsync(AgentStreamEntry entry, GatewayToNodeMessage message,
        MemberTransfer transfer, CancellationToken ct)
    {
        // The frame is already out of the inbox. Give its one claim a bounded
        // lifetime independent of reader shutdown. Only the writer can admit it.
        if (!await ClaimTransferAsync(transfer, CancellationToken.None)) return;
        var began = false;
        var returned = false;
        try
        {
            if (ct.IsCancellationRequested) return;
            returned = await WriteToAgentRegistrationAsync(entry, message, ct, authorize: null,
                beginTransferWrite: () => began = true);
        }
        catch (OperationCanceledException) when (!began && ct.IsCancellationRequested)
        {
            // The permission check uses a linked deadline. Shutdown interrupted it
            // before any write, so this is a refusal, not a failed reader.
        }
        finally
        {
            // No callback is possible on a pre-write refusal. A callback that
            // threw, was canceled or failed to report a result stays pending.
            if (!began || returned)
                await ConfirmTransferAsync(transfer, began ? MemberTransferOutcome.Returned : MemberTransferOutcome.Withheld);
        }
    }

    private async Task ConfirmTransferAsync(MemberTransfer transfer, MemberTransferOutcome outcome,
        CancellationToken shutdownBudget = default)
    {
        if (_transfers is null) return;
        for (var i = 0; i < 2 && !shutdownBudget.IsCancellationRequested; i++)
        {
            try
            {
                // A closing subscription cancels the reader token. Confirm
                // independently. Only the acknowledgement may be repeated.
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(shutdownBudget);
                budget.CancelAfter(TimeSpan.FromSeconds(3));
                if (await _transfers.FinishAsync(transfer, outcome, budget.Token)) return;
            }
            catch (Exception) { /* A fresh context can verify an ambiguous commit. */ }
        }
        _logger.LogWarning("Employee transfer outcome remains unconfirmed");
    }
}
