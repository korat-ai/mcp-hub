using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberHttpPermit(MemberStartPermit Start, MemberResponseAdmission Receipt);

internal sealed partial class OrganizationPublications
{
    // Reuse one server-generated write identity only on known transaction
    // aborts. A lost commit acknowledgement must never permit a write.
    internal async Task<MemberHttpPermit?> AdmitActionHttpAsync(
        MemberBindingKey key, MemberServicePin pin, ConsumerId consumer, string handle, MemberAccessEvidence access,
        DateTimeOffset observed, MemberActionResult result, Guid reservation, CancellationToken ct)
    {
        if (result.Source.IsRefusal || reservation == Guid.Empty) return null;
        var request = new ResponseRequest(key, pin, consumer, handle, access, observed);
        for (var retry = 0; ; retry++)
        {
            try
            {
                return await ReserveActionHttpAsync(request, result, reservation, ct);
            }
            catch (Exception ex) when (retry < 3 && ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                await Task.Delay(Random.Shared.Next(5, 30) * (retry + 1), ct);
            }
        }
    }

    private async Task<MemberHttpPermit?> ReserveActionHttpAsync(
        ResponseRequest request, MemberActionResult result, Guid reservation, CancellationToken ct)
    {
        var dispatch = result.Source.Dispatch;
        var digest = result.Source.Digest();
        return await ReserveWhenAvailableAsync<MemberHttpPermit>(dispatch, async (db, pinned) =>
        {
            if (pinned.CheckedAt >= request.Access.ExpiresAt ||
                await ActionReceiptRows(db, dispatch, pinned.Ticket, digest).SingleOrDefaultAsync(ct)
                    is not { State: "invoked" or "returned" } source) return null;

            // The previous output binds the original reply. This one binds
            // the final body, typed client ID and reason to one specific write.
            var write = new MemberResponseWrite
            {
                Handle = request.Handle, AttemptId = reservation, ActivationId = request.Pin.ActivationId,
                ActivationVersion = pinned.Ticket.Scope.ActivationVersion, ConsumerId = request.Consumer.Value,
                GrantId = request.Pin.GrantId, Stamp = request.Pin.Stamp, ReservedAt = pinned.CheckedAt
            };
            db.Add(write);
            db.Add(new MemberActionOutput
            {
                Stage = "http", AttemptId = dispatch.AttemptId, ReservationId = reservation,
                ActivationId = write.ActivationId, GrantId = write.GrantId,
                Digest = result.Digest, ReservedAt = write.ReservedAt
            });
            await db.SaveChangesAsync(ct);

            var accessCurrent = SessionDeadline(clock, request.Observed, request.Access.ExpiresAt, TimeSpan.Zero);
            bool Current() => accessCurrent() && pinned.Current();
            if (!Current()) return null;
            return new(new(dispatch, source.StartReservation, pinned.Ticket, Current), ReceiptFor(factory, clock, write));
        }, ct, request);
    }
}
