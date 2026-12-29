using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;

namespace Korat.Cloud.Gateways;

internal enum MemberReplyOutcome { Withheld, Delivered, Published, Rejected, Unknown, CapExceeded }
internal delegate Task<bool>? BeginMemberReply(Func<bool> current);
internal delegate Task<MemberReplyOutcome> AdmitMemberReply(BeginMemberReply begin, CancellationToken ct);

// Stays with the owning worker through both queues. It can choose a local
// callback or a broker publication exactly once, including on a lost reply.
internal sealed class MemberActionRelease(IServiceScopeFactory services, MemberStartPermit start,
    HttpMcpToolWitness witness, CancellationToken cancellation, MemberActionReply reply)
{
    private readonly MemberActionInvocation _invocation = new(services, start.Dispatch.AttemptId, reply.Digest());
    internal MemberActionReply Reply => reply;
    internal string Handle => start.Ticket.Admission.Handle;
    internal bool Current => !cancellation.IsCancellationRequested && start.Current() && witness.IsCurrent();
    internal MemberReplyPacket PrepareTransfer() =>
        new(Guid.NewGuid(), start.ReservationId, _invocation.Reservation, reply);

    internal Task<MemberReplyOutcome> WriteAsync(BeginMemberReply begin, CancellationToken ct) =>
        ReleaseAsync(null, begin, ct);

    internal async Task<MemberReplyOutcome> ReleaseAsync(MemberActionTransfer? publication,
        BeginMemberReply begin, CancellationToken ct)
    {
        if (reply.Dispatch != start.Dispatch || reply.IsRefusal) return MemberReplyOutcome.Rejected;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation);
        return await _invocation.RunAsync(ReserveAsync, begin, deadline.Token, witness);

        async Task<Func<bool>?> ReserveAsync(OrganizationPublications store, CancellationToken token)
        {
            if (!Current) return null;
            var current = await store.ReserveActionOutputAsync(start, _invocation.Reservation,
                _invocation.Digest, token, publication);
            if (current is null || !await store.ActionStartCurrentAsync(start, true, token)) return null;
            return () => current() && Current;
        }
    }
}

// Each of the local, publication and receipt stages has its own reservation
// and completion proof. Only the publisher has a local HTTP witness.
internal sealed class MemberActionInvocation(IServiceScopeFactory services, Guid attempt, string digest)
{
    internal const int ProgressAttempts = 2;
    internal static readonly TimeSpan ProgressTimeout = TimeSpan.FromSeconds(4);

    private int _used;
    internal Guid Reservation { get; } = Guid.NewGuid();
    internal string Digest => digest;

    internal async Task<MemberReplyOutcome> RunAsync(
        Func<OrganizationPublications, CancellationToken, Task<Func<bool>?>> reserve,
        BeginMemberReply begin, CancellationToken ct, HttpMcpToolWitness? witness = null)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) return MemberReplyOutcome.Rejected;
        Task<bool>? write = null;
        var state = "skipped";
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var current = await reserve(store, budget.Token);
            if (current is not null)
            {
                bool Ready() => !budget.IsCancellationRequested && current();
                void Invoke()
                {
                    if (!Ready()) return;
                    state = "uncertain";
                    write = begin(Ready);
                    state = write is null ? "skipped" : "invoked";
                }

                if (witness is null) Invoke();
                else witness.InvokeIfCurrent(Invoke);
            }
        }
        catch (Exception)
        {
            // A failed commit acknowledgement can leave our own reservation
            // present. A synchronous throw after entering begin is uncertain.
        }

        var recorded = await RecordAsync(state);
        if (write is null)
            return state == "skipped" ? MemberReplyOutcome.Withheld : MemberReplyOutcome.Unknown;

        bool delivered;
        try { delivered = await write; }
        catch (Exception) { return MemberReplyOutcome.Unknown; }
        // Record an actual return, including an explicit refusal. A lost
        // recording cannot be repaired by a later stage or another write.
        if (recorded) await RecordAsync("returned");
        return delivered ? MemberReplyOutcome.Delivered : MemberReplyOutcome.Rejected;
    }

    internal async Task<bool> RecordAsync(string state)
    {
        for (var i = 0; i < ProgressAttempts; i++)
        {
            try
            {
                using var deadline = new CancellationTokenSource(ProgressTimeout);
                await using var scope = services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
                    .RecordActionOutputAsync(attempt, Reservation, digest, state, deadline.Token);
            }
            catch (Exception) { }
        }
        return false;
    }
}
