using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

internal static class MemberConsumerIndex
{
    internal enum Schema { BeforeReceivers, ReceiversOnly, Indexed }

    // Recognize actual pre-index layouts only. For an unexpected catalog,
    // run the real index query and surface the database error to the caller.
    internal static async Task<Schema> SchemaAsync(KoratDbContext db, CancellationToken ct)
    {
        var absent = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberConsumerRegistrations"') IS NULL AS "Value"
            """).SingleAsync(ct);
        if (!absent) return Schema.Indexed;
        var legacy = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"MemberReceiverStops"') IS NULL AS "Value"
            """).SingleAsync(ct);
        return (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() switch
        {
            "20261215130702_AddMemberPublisherStops" or "20261215175826_AddMemberHttpExecutions"
                or "20261215231604_AddMemberResponseWrites" when legacy => Schema.BeforeReceivers,
            "20261216001154_AddMemberReceiverStops" when !legacy => Schema.ReceiversOnly,
            _ => Schema.Indexed
        };
    }

    // An explicit close and each admission must agree on their order even
    // when the grant itself stays valid (consumer-wide session termination).
    // Read the index before touching the receiver, as in opening recovery.
    internal static async Task<bool> PinAsync(KoratDbContext db, string handle,
        ConsumerId consumer, CancellationToken ct, Guid? expected = null)
    {
        if (expected is null)
        {
            var schema = await SchemaAsync(db, ct);
            if (schema == Schema.BeforeReceivers) return true;
            if (schema == Schema.ReceiversOnly)
                return !await db.Set<MemberReceiverStop>().AnyAsync(s => s.Handle == handle, ct);
        }
        var row = await db.Database.SqlQuery<Guid>($"""
            SELECT i."ReceiverId" AS "Value"
            FROM "MemberConsumerRegistrations" i
            JOIN "MemberReceiverStops" s ON s."Handle" = i."Handle" AND s."ReceiverId" = i."ReceiverId"
            WHERE i."Handle" = {handle} AND i."ConsumerId" = {consumer.Value} AND NOT i."Closed"
            FOR SHARE OF i
            """).SingleOrDefaultAsync(ct);
        if (row != Guid.Empty) return expected is null || expected == row;
        // Older direct backend reservations without any receiver keep their
        // existing path. A tracked receiver can never downgrade to that path.
        return expected is null && !await db.Set<MemberReceiverStop>().AnyAsync(s => s.Handle == handle, ct);
    }
}
