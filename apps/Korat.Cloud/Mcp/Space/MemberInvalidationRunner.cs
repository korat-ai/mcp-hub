using Korat.Cloud.Web.Spaces;
using Korat.Persistence;

namespace Korat.Cloud.Mcp.Space;

// Only a full verification attempt produces a decision. Cleanup pages alone
// never advance the owner's last-check time.
internal enum MemberInvalidationDecision { Checking, History, Confirmation, Timeout, Completed }

// One invocation claims one activation and attempts one bounded cleanup
// page. Only a separate full-history check can commit a completed withdrawal.
internal sealed class MemberInvalidationRunner(MemberInvalidationQueue queue, MemberSessionInvalidation invalidation,
    OrganizationPublications publications)
{
    internal int PageSize { get; init; } = 64;
    internal TimeSpan PageTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan ClaimLifetime { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromMinutes(1);
    internal bool CompletionEnabled { get; init; }
    internal TimeSpan CompletionTimeout { get; init; } = TimeSpan.FromSeconds(3);

    internal sealed record Turn(Guid OrganizationId, Guid ActivationId,
        MemberSessionInvalidation.Page Page, bool PassEnded, bool Saved)
    {
        internal bool Completed { get; init; }
    }

    internal async Task<Turn?> RunOnceAsync(CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PageSize, 64);
        ArgumentOutOfRangeException.ThrowIfLessThan(PageTimeout, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClaimLifetime, PageTimeout);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelay, TimeSpan.FromMilliseconds(1));
        if (CompletionEnabled)
            ArgumentOutOfRangeException.ThrowIfLessThan(CompletionTimeout, TimeSpan.FromMilliseconds(1));

        var item = await queue.ClaimAsync(ClaimLifetime, ct);
        if (item is null) return null;

        // Closing an assignment enqueues the original activation before
        // retirement. No peer call may hold the retirement transaction open.
        if (!await publications.PrepareMemberInvalidationAsync(item, ct))
            return new(item.OrganizationId, item.ActivationId, new(false), false, false);

        // Caller cancellation abandons the checkpoint. An expired worker
        // cannot commit over a new claim, even after a late peer response.
        using var deadline = new CancellationTokenSource(PageTimeout);
        var page = await invalidation.ProcessAsync(item, PageSize, deadline.Token, ct);
        ct.ThrowIfCancellationRequested();
        MemberInvalidationDecision? observation = null;
        var end = item.RegistryDone && item.BackendDone;
        if (end)
        {
            if (CompletionEnabled)
            {
                using var decision = CancellationTokenSource.CreateLinkedTokenSource(ct);
                decision.CancelAfter(CompletionTimeout);
                try
                {
                    observation = await publications.CheckMemberInvalidationAsync(item, decision.Token);
                    if (observation == MemberInvalidationDecision.Completed)
                        return new(item.OrganizationId, item.ActivationId, page, true, true) { Completed = true };
                }
                catch (OperationCanceledException) when (decision.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The decision has its own budget. Preserve the cleanup
                    // cursors even if the history is too large to verify.
                    observation = MemberInvalidationDecision.Timeout;
                }
            }
            // A pass can include uncertain operations. Keep retrying even
            // after an empty pass to discover inserts behind either cursor.
            item.RegistryDone = item.BackendDone = false;
        }
        var saved = await queue.SaveAsync(item, end ? RetryDelay : TimeSpan.Zero, ct, observation);
        return new(item.OrganizationId, item.ActivationId, page, end, saved);
    }
}
