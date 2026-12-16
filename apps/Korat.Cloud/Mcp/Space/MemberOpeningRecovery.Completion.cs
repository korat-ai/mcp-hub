using Korat.Domain;
using Korat.Persistence;

namespace Korat.Cloud.Mcp.Space;

internal sealed partial class MemberOpeningRecovery
{
    // Run inside the caller's decision transaction. Cleanup pages have different
    // snapshots and may have timed out or skipped entries, even on a clean tail.
    internal static async Task<bool> HasCompleteHistoryAsync(KoratDbContext db, Guid organizationId,
        Guid activationId, string grantId, CancellationToken ct)
    {
        var target = await ReadTargetAsync(db, organizationId, activationId, grantId, ct);
        if (target is null) return false;
        var summary = await target.InspectAsync(db, ct);
        if (summary.History == OpeningHistory.NoOpenings) return true;
        if (summary.History != OpeningHistory.Recorded) return false;

        Position? after = null;
        Item? previousParent = null;
        do
        {
            var page = await ReadPageAsync(db, target, organizationId, activationId, grantId, after, Limit,
                ReadMode.VerifyCompletion, previousParent, ct);
            if (page is not { Skipped: 0, Items.Count: > 0 } || !page.Items.All(Completed)) return false;
            after = (Position?)page.Next;
            previousParent = page.Items[^1];
        } while (after != null);
        return true;
    }

    private static bool Completed(Item item)
    {
        if (item.DisputedSessionId != null || item.Registration != RegistrationHistory.Closed ||
            item.ResponseWrites is not (ResponseHistory.NoWrites or ResponseHistory.AllReturned) ||
            item.Transfers is not (TransferHistory.NoTransfers or TransferHistory.AllSettled)) return false;

        if (item.Receiver == ReceiverHistory.Blocked)
            return item.ResponseWrites == ResponseHistory.NoWrites && item.Transfers == TransferHistory.NoTransfers &&
                (item.Backend is null || item.Evidence == Admission.Blocked);
        if (item.Receiver != ReceiverHistory.Drained) return false;
        if (item.Backend is null || item.Evidence == Admission.Blocked) return true;

        // A terminal session proves neither that a worker was never registered
        // nor that it stopped. Only HTTP has an explicit covered zero.
        if (!item.SealedTerminal) return false;
        return item.Backend.Transport switch
        {
            McpServerTransports.HttpCloud => item.LocalStop is null &&
                item.LocalHttpStop is HttpStop.NoRegisteredWork or HttpStop.Confirmed,
            "Stdio" => item.LocalHttpStop is null && item.LocalStop == PublisherStop.Confirmed,
            _ => false
        };
    }
}
