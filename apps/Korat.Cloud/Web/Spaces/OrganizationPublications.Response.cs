using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // The caller has the complete response and has just checked the grain binding.
    // Commit orders admission against withdrawal. It says nothing about delivery.
    internal async Task<(DateTimeOffset CheckedAt, DateTimeOffset Until, MemberResponseAdmission Receipt)?> AdmitResponseAsync(
        MemberBindingKey key, MemberServicePin pin, ConsumerId consumer, string handle,
        MemberAccessEvidence access, DateTimeOffset observed, CancellationToken ct)
    {
        var attemptId = Guid.NewGuid();
        for (var retry = 0; ; retry++)
        {
            try
            {
                return await ReserveResponseAsync(key, pin, consumer, handle, access, observed, attemptId, ct);
            }
            catch (Exception ex) when (retry < 3 && ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                // Two replies on one handle can contend for the coverage row.
                // Retry only a known transaction abort, never an uncertain commit.
                await Task.Delay(Random.Shared.Next(5, 30) * (retry + 1), ct);
            }
        }
    }

    private async Task<(DateTimeOffset CheckedAt, DateTimeOffset Until, MemberResponseAdmission Receipt)?> ReserveResponseAsync(
        MemberBindingKey key, MemberServicePin pin, ConsumerId consumer, string handle,
        MemberAccessEvidence access, DateTimeOffset observed, Guid attemptId, CancellationToken ct)
    {
        var started = clock.GetUtcNow();
        if (started < observed || started >= access.ExpiresAt) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsNpgsql()) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

        var current = await PinOpeningAsync(db, key, started, ct);
        if (current is null || !await PinResponseIdentityAsync(db, current,
            new(key, pin, consumer, handle, access, observed), started, ct)) return null;

        // The insert advances coverage in the same transaction. Losing the
        // commit response leaves a pending write and never grants permission.
        var write = new MemberResponseWrite
        {
            Handle = handle, AttemptId = attemptId, ActivationId = pin.ActivationId,
            ActivationVersion = current.Binding.ActivationVersion, ConsumerId = consumer.Value,
            GrantId = pin.GrantId, Stamp = pin.Stamp, ReservedAt = current.CheckedAt
        };
        db.Add(write);
        await db.SaveChangesAsync(ct);
        var until = new[] { access.ExpiresAt, current.DirectoryUntil, current.Binding.ExpiresAt, current.Binding.Path.ExpiresAt }.Min();
        var ready = clock.GetUtcNow();
        if (ready < current.CheckedAt || ready >= until) return null;
        await tx.CommitAsync(ct);
        return (ready, until, ReceiptFor(factory, clock, write));
    }

    private sealed record ResponseRequest(MemberBindingKey Key, MemberServicePin Pin, ConsumerId Consumer,
        string Handle, MemberAccessEvidence Access, DateTimeOffset Observed)
    {
        public override string ToString() => nameof(ResponseRequest);
    }

    private static async Task<bool> PinResponseIdentityAsync(KoratDbContext db, MemberServiceSnapshot current,
        ResponseRequest request, DateTimeOffset started, CancellationToken ct, Guid? receiver = null)
    {
        var (key, pin, consumer, handle, access, observed) = request;
        if (current.Binding.Key != key || MemberServicePolicy.Pin(current) != pin ||
            current.Target.Grant.ConsumerId != consumer || started < observed || started >= access.ExpiresAt)
            return false;

        // Match exchange lock order. Even a valid replacement token for this
        // same activation cannot authorize a response to the original request.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "OpenIddictTokens" WHERE "Id" = {access.TokenId} FOR SHARE
            """, ct);
        if (await ReadAccessKeyAsync(db, access, started, ct) != key) return false;

        // Opening intents are append-only. An initialize reply needs no backend.
        var binding = current.Binding;
        if (!await (from h in db.Set<MemberHandleIntent>()
                    join coverage in db.Set<MemberResponseCoverage>() on h.Handle equals coverage.Handle
                    join a in db.Set<MemberActivation>() on h.ActivationId equals a.Id
                    where h.Handle == handle && h.ActivationId == pin.ActivationId &&
                        h.GrantId == pin.GrantId && h.ConsumerId == consumer.Value &&
                        h.ActivationVersion == binding.ActivationVersion && h.Stamp == pin.Stamp &&
                        a.IssuedAt <= h.CreatedAt && h.CreatedAt <= started
                    select h).AnyAsync(ct) || !await MemberConsumerIndex.PinAsync(db, handle, consumer, ct, receiver)) return false;
        return true;
    }

    // The request scope and assignment may both have ended. Keep only the
    // original write identity, a context factory and the clock for confirmation.
    private static MemberResponseAdmission ReceiptFor(IDbContextFactory<KoratDbContext> databases,
        TimeProvider time, MemberResponseWrite write)
    {
        return new(ConfirmAsync);

        async Task<bool> ConfirmAsync(CancellationToken ct)
        {
            var confirmed = false;
            await MemberReceiptConfirmation.RecordAsync(time, async (returnedAt, token) =>
            {
                confirmed = await RecordReturnAsync(returnedAt, token);
            }, ct);
            return confirmed;
        }

        async Task<bool> RecordReturnAsync(DateTimeOffset returnedAt, CancellationToken ct)
        {
            if (returnedAt < write.ReservedAt) return false;
            await using var db = await databases.CreateDbContextAsync(ct);
            // A lost reply after commit leaves the first timestamp intact.
            // Zero matching rows ends this callback. Recovery reads the row independently.
            var updated = await db.Set<MemberResponseWrite>().Where(w =>
                w.Handle == write.Handle && w.AttemptId == write.AttemptId &&
                w.ActivationId == write.ActivationId && w.ActivationVersion == write.ActivationVersion &&
                w.GrantId == write.GrantId && w.ConsumerId == write.ConsumerId &&
                w.Stamp == write.Stamp && w.ReservedAt == write.ReservedAt &&
                w.ConfirmedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, returnedAt), ct);
            return updated == 1;
        }
    }
}
