using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Web.Spaces;

namespace Korat.Cloud.Gateways;

internal enum MemberReplyOutcome { Withheld, Delivered, Rejected, Unknown, CapExceeded }

// Stays with the owning worker through both queues. The recipient gets the
// immutable reply only. No database permit or callback crosses the boundary.
internal sealed class MemberActionRelease(IServiceScopeFactory services, MemberStartPermit start,
    HttpMcpToolWitness witness, CancellationToken cancellation, MemberActionReply reply)
{
    private readonly Guid _reservation = Guid.NewGuid();
    private readonly string _digest = reply.Digest();
    private int _used;
    internal MemberActionReply Reply => reply;
    internal string Handle => start.Ticket.Admission.Handle;
    internal bool Current => !cancellation.IsCancellationRequested && start.Current() && witness.IsCurrent();

    // A null task means the local registration refused before invocation.
    // Once a callback was entered, an exception must never cause a second
    // write, even if the caller cannot determine whether anything arrived.
    internal async Task<MemberReplyOutcome> WriteAsync(Func<Func<bool>, Task<bool>?> begin, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0 || reply.Dispatch != start.Dispatch || reply.IsRefusal)
            return MemberReplyOutcome.Rejected;

        Task<bool>? write = null;
        var state = "skipped";
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            if (!Current) return MemberReplyOutcome.Withheld;
            var current = await store.ReserveActionOutputAsync(start, _reservation, _digest, budget.Token);
            if (current is null) return MemberReplyOutcome.Withheld;
            // Recheck service withdrawal after commit. An action edit is
            // held by the reservation until this exact invocation settles.
            if (await store.ActionStartCurrentAsync(start, true, budget.Token))
            {
                witness.InvokeIfCurrent(() =>
                {
                    if (!current() || budget.IsCancellationRequested) return;
                    state = "uncertain";
                    write = begin(() => current() && !budget.IsCancellationRequested && witness.IsCurrent());
                    state = write is null ? "skipped" : "invoked";
                });
            }
        }
        catch (Exception)
        {
            // A failed commit acknowledgement can leave our reservation
            // present. Settle only this id with the known local outcome.
        }

        var recorded = await RecordAsync(state);
        if (write is null)
            return state == "skipped" ? MemberReplyOutcome.Withheld : MemberReplyOutcome.Unknown;

        bool delivered;
        try { delivered = await write; }
        catch (Exception) { return MemberReplyOutcome.Unknown; }
        // Record only observed returns, including an explicit refusal. Losing
        // this confirmation leaves a removal obligation, never a delivery retry.
        // A missing database confirmation does not erase the recipient's
        // local return. The two removal obligations are independent.
        if (recorded) await RecordAsync("returned");
        return delivered ? MemberReplyOutcome.Delivered : MemberReplyOutcome.Rejected;
    }

    private async Task<bool> RecordAsync(string state)
    {
        for (var i = 0; i < 2; i++)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await using var scope = services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
                    .RecordActionOutputAsync(start.Dispatch.AttemptId, _reservation, _digest, state, deadline.Token);
            }
            catch (Exception) { }
        }
        return false;
    }
}
