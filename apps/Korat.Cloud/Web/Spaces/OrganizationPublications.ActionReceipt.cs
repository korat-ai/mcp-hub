using Korat.Cloud.Gateways;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal enum MemberReceiptProof { Missing, Withheld, Confirmed }

internal sealed partial class OrganizationPublications
{
    // The grain and HTTP writer both require the exact source start and
    // its admitted output. Only the grain may wait for the invocation.
    private sealed record ReceiptRow(Guid StartReservation, string State);

    private static IQueryable<ReceiptRow> ActionReceiptRows(KoratDbContext db,
        Korat.GrainInterfaces.MemberActionDispatch d, MemberActionTicket ticket, string digest)
    {
        var e = d.Evidence;
        return from output in db.Set<MemberActionOutput>()
               join start in db.Set<MemberActionStart>() on output.AttemptId equals start.AttemptId
               where output.AttemptId == d.AttemptId && output.Digest == digest &&
                   output.ActivationId == e.ActivationId && output.GrantId == e.GrantId &&
                   (output.Stage == "local" || output.Stage == "receiver") &&
                   start.State == "started" && start.ActivationId == e.ActivationId &&
                   start.OrganizationId == ticket.Scope.Organization.Value && start.GrantId == e.GrantId &&
                   start.ActivationVersion == e.Worker.ActivationVersion && start.PolicyRevision == d.PolicyRevision &&
                   start.SessionId == e.SessionId && start.ExecutionId == e.Worker.ExecutionId &&
                   start.RequestId == d.RequestId
               select new ReceiptRow(start.ReservationId, output.State);
    }

    // A callback can outrun the sender's invocation record. A return can
    // only be recorded *after* the callback, so never wait for a return here.
    // Both the source identity and the exact output digest are required.
    internal async Task<MemberReceiptProof> ReadActionReceiptAsync(MemberActionReply reply, MemberActionTicket ticket,
        Func<bool> stillWaiting, CancellationToken ct)
    {
        var d = reply.Dispatch;
        var digest = reply.Digest();
        if (d.AdmissionDigest != MemberActionOffer.AdmissionDigest(ticket.Admission, ticket.Scope) ||
            d.ReceiverId != ticket.Admission.ReceiverId || d.Generation != ticket.Selection?.Generation ||
            d.PolicyRevision != ticket.Revision || d.Evidence.Worker != ticket.Witness?.Stamp) return MemberReceiptProof.Missing;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(MemberActionInvocation.ProgressTimeout * MemberActionInvocation.ProgressAttempts +
            TimeSpan.FromSeconds(1));
        var token = budget.Token;
        await using var db = await factory.CreateDbContextAsync(token);

        // A refusal has no source bytes. Never reinterpret a real response
        // (even one with exactly the generic error text) as a refusal.
        if (reply.IsRefusal)
            return stillWaiting() && !await db.Set<MemberActionOutput>().AnyAsync(
                o => o.AttemptId == d.AttemptId && (o.Stage != "local" || o.State != "skipped"), token) &&
                stillWaiting() ? MemberReceiptProof.Confirmed : MemberReceiptProof.Missing;

        var proofs = ActionReceiptRows(db, d, ticket, digest);
        var delay = 10;
        var matched = false;
        try
        {
            while (stillWaiting())
            {
                var state = (await proofs.SingleOrDefaultAsync(token))?.State;
                if (!stillWaiting()) break;
                if (state is "invoked" or "returned") return MemberReceiptProof.Confirmed;
                if (state != "pending") break;
                matched = true;
                await Task.Delay(delay, token);
                delay = Math.Min(delay * 2, 200);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // An exact pending record proves which waiter may stop waiting.
            // It cannot confirm a write, settle the output or authorize disclosure.
        }
        return matched ? MemberReceiptProof.Withheld : MemberReceiptProof.Missing;
    }
}
