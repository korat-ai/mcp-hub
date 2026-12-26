using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Choose exactly one initial route after the writer or publication waits.
    // The caller owns the reservation even if the acknowledgement is lost.
    internal async Task<Func<bool>?> ReserveActionOutputAsync(MemberStartPermit start, Guid reservation,
        string digest, CancellationToken ct, MemberActionTransfer? publication = null)
    {
        if (!start.Current() || reservation == Guid.Empty) return null;
        var dispatch = start.Dispatch;
        var evidence = dispatch.Evidence;
        if (publication is not null && (publication.Dispatch != dispatch ||
            publication.SourceReservation != start.ReservationId || publication.Publication != reservation ||
            publication.Digest != digest || publication.Handle != start.Ticket.Admission.Handle)) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var pinned = await PinActionDecisionAsync(db, dispatch, ct);
        if (pinned is null || pinned.Ticket != start.Ticket ||
            !await OwnStart(db, dispatch, start.ReservationId, "started").AnyAsync(ct) ||
            await db.Set<MemberActionOutput>().AnyAsync(r => r.AttemptId == dispatch.AttemptId, ct)) return null;

        db.Add(new MemberActionOutput
        {
            Stage = publication is null ? "local" : "publication",
            AttemptId = dispatch.AttemptId, ReservationId = reservation, Digest = digest,
            ActivationId = evidence.ActivationId, GrantId = evidence.GrantId, ReservedAt = pinned.CheckedAt
        });
        await db.SaveChangesAsync(ct);
        if (publication is not null && !await MemberTransferStore.InsertActionAsync(db, publication, ct)) return null;
        if (!pinned.Current() || !start.Current()) return null;
        await tx.CommitAsync(ct);
        return () => start.Current() && pinned.Current();
    }

    // Build a new permit at the original receiver. A publisher's local
    // deadline, object references and callbacks never travel on the broker.
    internal async Task<MemberStartPermit?> ReserveReceivedActionAsync(MemberActionTransfer transfer,
        Guid claim, Guid reservation, CancellationToken ct)
    {
        var d = transfer.Dispatch;
        if (claim == Guid.Empty || reservation == Guid.Empty || DateTimeOffset.UtcNow >= d.ExpiresAt) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var pinned = await PinActionDecisionAsync(db, d, ct);
        if (pinned is null || pinned.Ticket.Admission.Handle != transfer.Handle ||
            !await OwnStart(db, d, transfer.SourceReservation, "started").AnyAsync(ct) ||
            !await transfer.Match(db).AnyAsync(t => t.ActionClaimId == claim &&
                t.ClaimedAt != null && t.FinishedAt == null, ct) ||
            !await db.Set<MemberActionOutput>().AnyAsync(o => o.AttemptId == d.AttemptId &&
                o.Stage == "publication" && o.ReservationId == transfer.Publication &&
                o.Digest == transfer.Digest && (o.State == "invoked" || o.State == "returned"), ct))
            return null;

        db.Add(new MemberActionOutput
        {
            AttemptId = d.AttemptId, ReservationId = reservation, Stage = "receiver", Digest = transfer.Digest,
            ActivationId = d.Evidence.ActivationId, GrantId = d.Evidence.GrantId, ReservedAt = pinned.CheckedAt
        });
        await db.SaveChangesAsync(ct);
        if (!pinned.Current()) return null;
        await tx.CommitAsync(ct);
        return new(d, transfer.SourceReservation, pinned.Ticket, pinned.Current);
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
