using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The caller has the complete response and has just checked the grain binding.
    // Commit orders admission against withdrawal. It says nothing about delivery.
    internal async Task<(DateTimeOffset CheckedAt, DateTimeOffset Until)?> AdmitResponseAsync(
        MemberBindingKey key, MemberServicePin pin, ConsumerId consumer, string handle,
        MemberAccessEvidence access, DateTimeOffset observed, CancellationToken ct)
    {
        var started = clock.GetUtcNow();
        if (started < observed || started >= access.ExpiresAt) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var current = await PinOpeningAsync(db, key, started, ct);
        if (current is null || MemberServicePolicy.Pin(current) != pin ||
            current.Target.Grant.ConsumerId != consumer) return null;

        // Match exchange lock order. Even a valid replacement token for this
        // same activation cannot authorize a response to the original request.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "OpenIddictTokens" WHERE "Id" = {access.TokenId} FOR SHARE
            """, ct);
        if (await ReadAccessKeyAsync(db, access, started, ct) != key) return null;

        // Opening intents are append-only. An initialize reply needs no backend.
        var binding = current.Binding;
        if (!await (from h in db.Set<MemberHandleIntent>()
                    join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
                    where h.Handle == handle && h.ActivationId == pin.ActivationId &&
                        h.GrantId == pin.GrantId && h.ConsumerId == consumer.Value &&
                        h.ActivationVersion == binding.ActivationVersion && h.Stamp == pin.Stamp &&
                        a.IssuedAt <= h.CreatedAt && h.CreatedAt <= started
                    select h).AnyAsync(ct)) return null;

        var until = new[] { access.ExpiresAt, current.DirectoryUntil, binding.ExpiresAt, binding.Path.ExpiresAt }.Min();
        var ready = clock.GetUtcNow();
        if (ready < current.CheckedAt || ready >= until) return null;
        await tx.CommitAsync(ct);
        return (ready, until);
    }
}
