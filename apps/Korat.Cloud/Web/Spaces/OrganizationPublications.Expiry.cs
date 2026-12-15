using System.Data;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

// Owned by one worker. This bounds a pass even while new activations
// arrive. Restarting at the beginning is safe because retirement is durable.
internal sealed class MemberExpiryCursor
{
    internal Guid? After { get; set; }
    internal Guid? Through { get; set; }
}

internal sealed partial class OrganizationPublications
{
    private sealed record ExpiryCandidate(Guid Id, Guid RequestId, Guid Version, Guid OrganizationId, bool Due);

    // Limit the primary-key range BEFORE testing deadlines. There is no
    // deadline index for live activations in the current deployment schema.
    internal async Task<int> RetireExpiredActivationsAsync(MemberExpiryCursor cursor, int limit,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 64);
        if (audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member expiry requires transactional audit.");

        ExpiryCandidate[] page;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Member expiry requires PostgreSQL.");
            cursor.Through ??= await db.Set<MemberActivation>().OrderByDescending(a => a.Id)
                .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);
            if (cursor.Through is not { } through) return 0;

            var rows = db.Set<MemberActivation>();
            var range = cursor.After is { } after
                ? rows.FromSql($"""SELECT * FROM "MemberActivations" WHERE "Id" > {after} AND "Id" <= {through}""")
                : rows.FromSql($"""SELECT * FROM "MemberActivations" WHERE "Id" <= {through}""");
            var now = clock.GetUtcNow();
            page = await (from a in range.OrderBy(a => a.Id).Take(limit)
                          join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                          orderby a.Id
                          select new ExpiryCandidate(a.Id, a.RequestId, a.Version, r.OrganizationId,
                              a.RevokedAt == null && (a.ExpiresAt <= now || a.PathExpiresAt <= now)))
                .ToArrayAsync(ct);
        }

        var count = 0;
        foreach (var candidate in page)
        {
            ct.ThrowIfCancellationRequested();
            // A lock timeout or invalid row must not pin every later page.
            // The host retries skipped rows when the cursor wraps.
            cursor.After = candidate.Id;
            if (!candidate.Due) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            if (await RetireExpiredAsync(chain, candidate, timeout.Token)) count++;
        }
        if (page.Length < limit || cursor.After == cursor.Through)
            cursor.After = cursor.Through = null;
        return count;
    }

    private async Task<bool> RetireExpiredAsync(ITransactionalAuditLog chain, ExpiryCandidate candidate,
        CancellationToken ct)
    {
        Action mirror;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

                // Match withdrawal's lock order. Re-read the exact version after
                // any wait. Never follow the current grant for the consumer.
                var request = await db.Set<MemberServiceRequest>().FromSql($"""
                    SELECT * FROM "MemberServiceRequests"
                    WHERE "Id" = {candidate.RequestId} AND "OrganizationId" = {candidate.OrganizationId}
                    FOR UPDATE
                    """).SingleOrDefaultAsync(ct);
                if (request is null) return false;
                var activation = await db.Set<MemberActivation>().FromSql($"""
                    SELECT * FROM "MemberActivations"
                    WHERE "Id" = {candidate.Id} AND "RequestId" = {candidate.RequestId}
                      AND "Version" = {candidate.Version} AND "RevokedAt" IS NULL
                    FOR UPDATE
                    """).SingleOrDefaultAsync(ct);
                var now = clock.GetUtcNow();
                if (activation is null || (activation.ExpiresAt > now && activation.PathExpiresAt > now))
                    return false;

                mirror = await StageRetirementAsync(db, chain, request, activation, null, now, "expired", ct);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                break;
            }
            catch (Exception ex) when (attempt < 3 && (ex is DbUpdateConcurrencyException ||
                ex.GetBaseException() is PostgresException
                    { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }))
            {
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }
        mirror();
        return true;
    }
}
