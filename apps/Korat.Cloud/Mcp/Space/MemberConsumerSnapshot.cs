using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// A closed registration removes a lookup, never confirms a receiver drain or a withdrawal.
internal sealed class MemberConsumerSnapshot
{
    private const int PageSize = 64;
    internal HashSet<string> Shadowed { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, MemberServicePin?> Open { get; } = new(StringComparer.Ordinal);

    internal static async Task<MemberConsumerSnapshot> ReadAsync(IDbContextFactory<KoratDbContext> databases,
        string consumer, ConsumerSessionEntry[] legacy, bool close)
    {
        var result = new MemberConsumerSnapshot();
        await using var db = await databases.CreateDbContextAsync();
        if (db.Database.IsInMemory()) return result;

        var pages = await result.CaptureAsync(db, consumer, legacy, close);
        if (pages.Count > 0) await CloseAsync(db, consumer, pages);
        return result;
    }

    private async Task<List<MemberConsumerRegistration[]>> CaptureAsync(KoratDbContext db, string consumer,
        ConsumerSessionEntry[] legacy, bool close)
    {
        // Freeze the entire set, including the original pins, before taking any
        // write locks. A later approval can never enter this withdrawal.
        var pages = new List<MemberConsumerRegistration[]>();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        if (await MemberConsumerIndex.SchemaAsync(db, default) != MemberConsumerIndex.Schema.Indexed) return pages;
        var registrations = db.Set<MemberConsumerRegistration>();

        // A stale in-memory copy must never turn a durable handle (even a closed
        // or foreign one) into an unconditional TerminateAsync call.
        foreach (var batch in legacy.Select(e => e.SessionId).Chunk(PageSize))
            Shadowed.UnionWith(await registrations.Where(s => batch.Contains(s.Handle))
                .Select(s => s.Handle).ToArrayAsync());

        var after = "";
        while (true)
        {
            var page = await registrations.FromSql($"""
                    SELECT * FROM "MemberConsumerRegistrations" WHERE "Handle" > {after}
                    """)
                .Where(s => s.ConsumerId == consumer && !s.Closed)
                .OrderBy(s => s.Handle).Take(PageSize).AsNoTracking().ToArrayAsync();
            if (page.Length == 0) break;
            foreach (var row in page) Open.Add(row.Handle, null);
            if (close)
            {
                pages.Add(page);
                await ReadPinsAsync(db, consumer, page.Select(s => s.Handle).ToArray());
            }
            if (page.Length < PageSize) break;
            after = page[^1].Handle;
        }
        await tx.CommitAsync();
        return pages;
    }

    private static async Task CloseAsync(KoratDbContext db, string consumer, List<MemberConsumerRegistration[]> pages)
    {
        // Lock immutable handles in the same database order across all pages.
        // READ COMMITTED sees a concurrent winner's closed row after waiting.
        // Verify the exact original receiver even for that already-closed row.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var registrations = db.Set<MemberConsumerRegistration>();
        foreach (var page in pages)
        {
            var handles = page.Select(s => s.Handle).ToArray();
            var locked = await registrations.FromSql($"""
                SELECT * FROM "MemberConsumerRegistrations"
                WHERE "ConsumerId" = {consumer} AND "Handle" = ANY ({handles})
                ORDER BY "Handle" FOR UPDATE
                """).AsNoTracking().ToArrayAsync();
            if (!locked.Select(s => (s.Handle, s.ReceiverId)).SequenceEqual(page.Select(s => (s.Handle, s.ReceiverId))))
                throw new DbUpdateConcurrencyException("The original consumer registration is missing or changed.");

            var count = await registrations.Where(s => s.ConsumerId == consumer && !s.Closed &&
                    handles.Contains(s.Handle))
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Closed, true));
            if (count != locked.Count(s => !s.Closed))
                throw new DbUpdateConcurrencyException("A locked consumer registration could not be closed.");
        }
        await tx.CommitAsync();
    }

    private async Task ReadPinsAsync(KoratDbContext db, string consumer, string[] handles)
    {
        // Consent can be withdrawn while the grant is still active or after its
        // version rotated. Reconstruct the historical pin in both cases.
        var rows = await (from s in db.Set<MemberConsumerRegistration>()
                          join stop in db.Set<MemberReceiverStop>() on s.Handle equals stop.Handle
                          join h in db.Set<MemberHandleIntent>() on s.Handle equals h.Handle
                          join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
                          join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                          join g in db.Grants on h.GrantId equals g.Id
                          where handles.Contains(s.Handle) && s.ReceiverId == stop.ReceiverId &&
                              s.ConsumerId == consumer && h.ConsumerId == consumer && g.ConsumerId == consumer &&
                              a.GrantId == h.GrantId && g.MemberActivationId == a.Id && a.AccountId == r.EmployeeId &&
                              g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId
                          select new { Intent = h, Activation = a, Request = r, g.ApprovedAt, g.ApprovedByUserId })
            .AsNoTracking().ToArrayAsync();
        foreach (var row in rows)
        {
            var a = row.Activation;
            var r = row.Request;
            var client = new MemberClient(new(new(r.OrganizationId), new(a.AccountId), a.MemberGeneration),
                new(r.SpaceId), r.ClientId);
            if (client.Consumer.Value != consumer || row.ApprovedByUserId != r.OwnerId.ToString("N")) continue;
            var pin = MemberOpeningRecovery.OriginalPin(a, r, client, row.ApprovedAt, row.Intent.ActivationVersion);
            if (pin.Stamp == row.Intent.Stamp) Open[row.Intent.Handle] = pin;
        }
    }
}
