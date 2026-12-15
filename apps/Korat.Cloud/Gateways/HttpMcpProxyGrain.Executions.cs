using Korat.Domain.Persistence;

namespace Korat.Cloud.Gateways;

public sealed partial class HttpMcpProxyGrain
{
    private async Task<HttpExecutionReservation?> RegisterExecutionAsync(
        IMemberHttpExecutionStore store, ConsumerUpstream consumer, HttpDispatchTarget? target)
    {
        try
        {
            // A close may race the commit. Let the bounded registration
            // resolve independently, so an admitted worker can still confirm.
            using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
            return await store.ReserveHttpExecutionAsync(consumer.SessionId, consumer.ConnectionId,
                target, consumer.Execution.ExecutionId, timeout.Token);
        }
        catch (Exception)
        {
            logger.LogWarning("HTTP worker registration could not be verified");
            return null;
        }
    }

    private async Task<bool> CheckOpeningAsync(ConsumerUpstream consumer)
    {
        if (!consumer.PinKind(employee: true)) return false;
        // The registration transaction cannot grant permission. Even a
        // parse or configuration error needs a current employee decision.
        return await CheckEmployeeAsync(consumer, false, new NotificationWindow(NotificationClock),
            consumer.Lifetime.Token);
    }

    private async Task ConfirmExecutionAsync(IMemberHttpExecutionStore store, MemberHttpExecutionBinding binding)
    {
        // Retry only the idempotent acknowledgement. No frame is replayed.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(MemberDispatchProtocol.Lifetime);
                if (await store.ConfirmHttpExecutionAsync(binding, timeout.Token)) return;
            }
            catch (Exception) { /* A fresh context verifies the same execution on retry. */ }
        }
        logger.LogWarning("HTTP worker shutdown remains unconfirmed");
    }
}
