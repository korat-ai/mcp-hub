using Korat.Domain;
using Korat.Persistence;

namespace Korat.Cloud.Mcp.Space;

internal sealed partial class MemberOpeningRecovery
{
    // Run inside the caller's decision transaction. Cleanup pages have different
    // snapshots and may have timed out or skipped entries, even on a clean tail.
    internal static async Task<MemberInvalidationDecision> CheckHistoryAsync(KoratDbContext db, Guid organizationId,
        Guid activationId, string grantId, CancellationToken ct)
    {
        var target = await ReadTargetAsync(db, organizationId, activationId, grantId, ct);
        if (target is null) return MemberInvalidationDecision.History;
        var summary = await target.InspectAsync(db, ct);
        if (summary.History is not (OpeningHistory.NoOpenings or OpeningHistory.Recorded))
            return MemberInvalidationDecision.History;
        // A sealed session or a stopped HTTP execution cannot settle an
        // individual attempt whose start acknowledgement is still missing.
        if (await MemberActionStart.HasOutstandingForRemovalAsync(db, activationId, grantId, ct))
            return MemberInvalidationDecision.Confirmation;
        if (summary.History == OpeningHistory.NoOpenings) return MemberInvalidationDecision.Completed;

        Position? after = null;
        Item? previousParent = null;
        do
        {
            var page = await ReadPageAsync(db, target, organizationId, activationId, grantId, after, Limit,
                ReadMode.VerifyCompletion, previousParent, ct);
            if (page is not { Skipped: 0, Items.Count: > 0 }) return MemberInvalidationDecision.History;
            if (!page.Items.All(Completed))
                return page.Items.Any(HasHistoryGap)
                    ? MemberInvalidationDecision.History : MemberInvalidationDecision.Confirmation;
            after = (Position?)page.Next;
            previousParent = page.Items[^1];
        } while (after != null);
        return MemberInvalidationDecision.Completed;
    }

    // Explain a failed page using only evidence from this snapshot. A known
    // gap on that page takes precedence over outstanding work. Never infer
    // anything about later pages that the decision did not need to read.
    private static bool HasHistoryGap(Item item) =>
        item.DisputedSessionId != null || item.Registration == RegistrationHistory.Unknown ||
        item.ResponseWrites == ResponseHistory.Unknown || item.DisputedResponse ||
        item.Transfers == TransferHistory.Unknown || item.Receiver == ReceiverHistory.Unknown ||
        item.Receiver == ReceiverHistory.Blocked &&
            (item.ResponseWrites != ResponseHistory.NoWrites || item.Transfers != TransferHistory.NoTransfers ||
                item.Backend != null && item.Evidence != Admission.Blocked) ||
        item.Backend != null && (item.Evidence == Admission.Unknown || item.DisputedTransport);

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
