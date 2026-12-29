using System.Data;
using System.Diagnostics;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // A pending start/output temporarily holds the grant for an edit. It does not
    // invalidate a second reply. Never wait with the owner's locks or retry a
    // reservation after entering its write path, even on a missing commit reply.
    private async Task<T?> ReserveWhenAvailableAsync<T>(MemberActionDispatch dispatch,
        Func<KoratDbContext, PinnedActionDecision, Task<T?>> reserve, CancellationToken ct,
        ResponseRequest? response = null, Func<bool>? current = null, bool starting = false) where T : class
    {
        var evidence = dispatch.Evidence;
        var began = Stopwatch.GetTimestamp();
        var delay = 5;
        bool InTime() => DateTimeOffset.UtcNow < dispatch.ExpiresAt &&
            Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(8) && (current is null || current());

        while (InTime())
        {
            ct.ThrowIfCancellationRequested();
            await using var db = await factory.CreateDbContextAsync(ct);
            if (!db.Database.IsNpgsql()) return null;
            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                var pinned = await PinActionDecisionAsync(db, dispatch, ct, response);
                if (pinned is null || !InTime()) return null;
                if (!await MemberActionStart.HasPendingAsync(db, evidence.ActivationId, evidence.GrantId, ct))
                {
                    var result = await reserve(db, pinned);
                    if (result is null || !pinned.Current() || !InTime()) return null;
                    await tx.CommitAsync(ct);
                    return result;
                }

                // A source worker already serializes starts. Preserve immediate refusal
                // for a second start behind an unsettled start, including a replay.
                if (starting && await db.Set<MemberActionStart>().AnyAsync(s =>
                    s.ActivationId == evidence.ActivationId && s.GrantId == evidence.GrantId &&
                    s.FinishedAt == null, ct)) return null;
            }

            // Probe the indexed pair without a transaction. A free slot is only a
            // hint to reconstruct the entire decision under fresh locks.
            while (InTime() && await MemberActionStart.HasPendingAsync(db,
                       evidence.ActivationId, evidence.GrantId, ct))
            {
                await Task.Delay(Random.Shared.Next(delay, delay * 2), ct);
                delay = Math.Min(delay * 2, 100);
            }
        }
        return null;
    }
}
