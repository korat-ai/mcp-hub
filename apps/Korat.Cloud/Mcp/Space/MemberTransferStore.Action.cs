using Korat.Cloud.Gateways;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// Derived independently from the prepared packet and the original registration.
// This identity contains no result bytes and does not grant write permission.
internal sealed record MemberActionTransfer(Guid Id, Guid SourceReservation, Guid Publication,
    MemberActionDispatch Dispatch, string Handle, string Digest)
{
    internal static MemberActionTransfer? Bind(MemberReplyPacket packet, MemberTransferTarget target)
    {
        var reply = packet.Reply;
        var d = reply.Dispatch;
        if (reply.IsRefusal || d.ReceiverId != target.ReceiverId ||
            !MemberReplyPacket.ValidIds(packet.TransferId, packet.SourceReservationId, packet.PublicationId, d.AttemptId) ||
            d.Evidence.ConnectionId != SpaceMcpConsumerIdentity.SyntheticConnectionId(target.Handle).Value)
            return null;
        return new(packet.TransferId, packet.SourceReservationId, packet.PublicationId, d, target.Handle, reply.Digest());
    }

    internal IQueryable<MemberTransferAttempt> Match(KoratDbContext db) =>
        db.Set<MemberTransferAttempt>().Where(t => t.AttemptId == Id && t.ActionId == Dispatch.AttemptId &&
            t.SourceReservationId == SourceReservation && t.PublicationId == Publication && t.ReplyDigest == Digest &&
            t.Handle == Handle && t.ReceiverId == Dispatch.ReceiverId && t.SessionId == Dispatch.Evidence.SessionId);

    public override string ToString() => nameof(MemberActionTransfer);
}

internal sealed partial class MemberTransferStore
{
    // The output and the #85 transfer must commit in the same transaction.
    // Neither a bare address nor a replacement subscription can reserve it.
    internal static async Task<bool> InsertActionAsync(KoratDbContext db, MemberActionTransfer transfer,
        CancellationToken ct)
    {
        var d = transfer.Dispatch;
        var e = d.Evidence;
        if (await ResolveReceiverAsync(db, transfer.Handle, e.SessionId, e.ConnectionId, ct) != d.ReceiverId ||
            d.ReceiverId == Guid.Empty) return false;
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt",
                "ActionId", "SourceReservationId", "PublicationId", "ReplyDigest")
            VALUES ({transfer.Id}, {transfer.Handle}, {d.ReceiverId}, {e.SessionId}, statement_timestamp(),
                {d.AttemptId}, {transfer.SourceReservation}, {transfer.Publication}, {transfer.Digest})
            """, ct) == 1;
    }

    internal async Task<Guid?> ClaimActionAsync(MemberActionTransfer transfer, CancellationToken ct)
    {
        // A fast subscriber may see the message before the publisher records
        // invocation. Never hold a transaction or the writer while waiting.
        var d = transfer.Dispatch;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        await using var db = await databases.CreateDbContextAsync(budget.Token);
        var delay = 10;
        while (true)
        {
            var state = await (from t in transfer.Match(db)
                join p in db.Set<MemberActionOutput>() on t.PublicationId equals p.ReservationId
                where p.AttemptId == d.AttemptId && p.Stage == "publication" && p.Digest == transfer.Digest
                    && t.ClaimedAt == null && t.FinishedAt == null
                select p.State).SingleOrDefaultAsync(budget.Token);
            if (state is "invoked" or "returned") break;
            if (state != "pending") return null;
            await Task.Delay(delay, budget.Token);
            delay = Math.Min(delay * 2, 200);
        }

        // No second invocation on an ambiguous claim. The database also
        // verifies the publication transition and protects legacy writers.
        var claim = Guid.NewGuid();
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts"
            SET "ActionClaimId" = {claim}, "ClaimedAt" = GREATEST(statement_timestamp(), "ReservedAt")
            WHERE "AttemptId" = {transfer.Id} AND "ActionId" = {d.AttemptId}
                AND "SourceReservationId" = {transfer.SourceReservation} AND "PublicationId" = {transfer.Publication}
                AND "ReplyDigest" = {transfer.Digest} AND "ReceiverId" = {d.ReceiverId}
                AND "Handle" = {transfer.Handle} AND "SessionId" = {d.Evidence.SessionId}
                AND "ClaimedAt" IS NULL AND "FinishedAt" IS NULL
            """, budget.Token);
        return updated == 1 ? claim : null;
    }

    // A sender can settle only a proven non-publication. Only the holder
    // of the original claim can record a receiver skip or observed return.
    internal async Task<bool> FinishActionAsync(MemberActionTransfer transfer, Guid? claim, bool withheld)
    {
        if (claim == Guid.Empty || (claim is null && !withheld)) return false;
        var finish = Guid.NewGuid();
        var d = transfer.Dispatch;
        for (var i = 0; i < 2; i++)
        {
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var ct = budget.Token;
                await using var db = await databases.CreateDbContextAsync(ct);
                var updated = await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberTransferAttempts"
                    SET "ActionFinishId" = {finish}, "Withheld" = {withheld},
                        "FinishedAt" = GREATEST(statement_timestamp(), "ReservedAt", "ClaimedAt")
                    WHERE "AttemptId" = {transfer.Id} AND "ActionId" = {d.AttemptId}
                        AND "SourceReservationId" = {transfer.SourceReservation} AND "PublicationId" = {transfer.Publication}
                        AND "ReplyDigest" = {transfer.Digest} AND "ReceiverId" = {d.ReceiverId}
                        AND "Handle" = {transfer.Handle} AND "SessionId" = {d.Evidence.SessionId}
                        AND "ActionClaimId" IS NOT DISTINCT FROM {claim}::uuid AND "FinishedAt" IS NULL
                    """, ct);
                return updated == 1 || await transfer.Match(db).AnyAsync(t => t.ActionClaimId == claim &&
                    t.ActionFinishId == finish && t.Withheld == withheld && t.FinishedAt != null, ct);
            }
            catch (Exception)
            {
                // Only repeat the same conditional confirmation. An unresolved
                // attempt remains visible after this subscriber has drained.
            }
        }
        return false;
    }
}
