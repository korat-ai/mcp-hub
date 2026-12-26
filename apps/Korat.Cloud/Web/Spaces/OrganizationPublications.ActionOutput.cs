using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Called only after the recipient's writer and frame checks. The caller
    // owns the new reservation id even if the commit acknowledgement is lost.
    internal async Task<Func<bool>?> ReserveActionOutputAsync(MemberStartPermit start, Guid reservation,
        string digest, CancellationToken ct)
    {
        if (!start.Current() || reservation == Guid.Empty) return null;
        var dispatch = start.Dispatch;
        var evidence = dispatch.Evidence;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var pinned = await PinActionDecisionAsync(db, dispatch, ct);
        if (pinned is null || pinned.Ticket != start.Ticket ||
            !await OwnStart(db, dispatch, start.ReservationId, "started").AnyAsync(ct) ||
            await db.Set<MemberActionOutput>().AnyAsync(r => r.AttemptId == dispatch.AttemptId, ct)) return null;

        db.Add(new MemberActionOutput
        {
            AttemptId = dispatch.AttemptId, ReservationId = reservation, Digest = digest,
            ActivationId = evidence.ActivationId, GrantId = evidence.GrantId, ReservedAt = pinned.CheckedAt
        });
        await db.SaveChangesAsync(ct);
        if (!pinned.Current() || !start.Current()) return null;
        await tx.CommitAsync(ct);
        return () => start.Current() && pinned.Current();
    }

    // Only the owner of this exact output may record progress. Repeating the
    // same observation is safe. No observation permits another invocation.
    internal async Task<bool> RecordActionOutputAsync(Guid attempt, Guid reservation, string digest,
        string state, CancellationToken ct)
    {
        if (state is not ("invoked" or "skipped" or "uncertain" or "returned")) return false;
        var previous = state == "returned" ? "invoked" : "pending";
        await using var db = await factory.CreateDbContextAsync(ct);
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActionOutputs" SET "State" = {state},
                "InvokedAt" = CASE WHEN {state} = 'invoked' THEN GREATEST(clock_timestamp(), "ReservedAt")
                                   ELSE "InvokedAt" END,
                "FinishedAt" = CASE WHEN {state} IN ('skipped', 'returned')
                                    THEN GREATEST(clock_timestamp(), "InvokedAt", "ReservedAt") ELSE NULL END
            WHERE "AttemptId" = {attempt} AND "ReservationId" = {reservation}
                AND "Digest" = {digest} AND "State" = {previous}
            """, ct);
        return changed == 1 || await db.Set<MemberActionOutput>().AnyAsync(r => r.AttemptId == attempt &&
            r.ReservationId == reservation && r.Digest == digest && r.State == state, ct);
    }
}
