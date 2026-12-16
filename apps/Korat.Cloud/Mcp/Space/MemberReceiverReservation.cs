using System.Data.Common;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// The callbacks stay with one opening. They cannot be reconstructed
// by looking up today's occupant of the same address.
internal sealed record MemberReceiverReservation(
    Func<CancellationToken, Task<bool>> StartAsync,
    Func<CancellationToken, Task> ConfirmAsync,
    Func<CancellationToken, Task<bool>> IsIndexedAsync,
    Func<CancellationToken, Task> CloseIndexAsync,
    Func<string, CancellationToken, Task<bool>> AdmitFrameAsync)
{
    internal MemberTransferTarget? TransferTarget { get; init; }
    public override string ToString() => nameof(MemberReceiverReservation);
}

internal interface IMemberReceiverPolicy : IMemberServicePolicy
{
    Task<MemberReceiverReservation?> ReserveReceiverAsync(
        MemberServicePin pin, ConsumerId consumer, string handle, CancellationToken ct);
}

internal sealed partial class MemberServicePolicy
{
    public async Task<MemberReceiverReservation?> ReserveReceiverAsync(
        MemberServicePin pin, ConsumerId consumer, string handle, CancellationToken ct)
    {
        var receiver = Guid.NewGuid();
        var reserved = false;
        try
        {
            reserved = await ReserveAsync(pin, consumer, handle, null, ct, receiver);
            if (!reserved) return null;
        }
        finally
        {
            // An interrupted commit may have published the opening. Only
            // this attempt's ID is eligible, even on a duplicate handle.
            if (!reserved)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await CloseIndexAsync(budget.Token); }
                catch (Exception) { /* Durable withdrawal can still find the opening. */ }
            }
        }

        // Never retry a start, even after an ambiguous commit. Only the
        // successful caller can give its exact routing entry a completion.
        var state = 0;
        return new(StartAsync, ConfirmAsync, IsIndexedAsync, CloseIndexAsync, AdmitFrameAsync)
        {
            TransferTarget = new(handle, receiver)
        };

        async Task<bool> AdmitFrameAsync(string session, CancellationToken token)
        {
            if (Volatile.Read(ref state) != 2 || session is not { Length: 32 } ||
                !session.All(char.IsAsciiHexDigitLower)) return false;
            await using var scope = scopes.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            return await publications.AdmitReceiverFrameAsync(pin, consumer, handle, receiver, session, token);
        }

        IQueryable<MemberConsumerRegistration> Original(KoratDbContext db) =>
            db.Set<MemberConsumerRegistration>().Where(i => i.Handle == handle &&
                i.ReceiverId == receiver && i.ConsumerId == consumer.Value && !i.Closed);

        async Task<bool> IsIndexedAsync(CancellationToken token)
        {
            await using var scope = scopes.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            return await Original(db).AnyAsync(token);
        }

        async Task CloseIndexAsync(CancellationToken token)
        {
            await using var scope = scopes.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            await Original(db).ExecuteUpdateAsync(set => set.SetProperty(i => i.Closed, true), token);
        }

        async Task<bool> StartAsync(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return false;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            await using var scope = scopes.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            if (!await publications.StartReceiverAsync(pin, consumer, handle, receiver, budget.Token))
                return false;
            Volatile.Write(ref state, 2);
            return true;
        }

        async Task ConfirmAsync(CancellationToken token)
        {
            if (Volatile.Read(ref state) != 2) return;
            var now = clock.GetUtcNow();
            try
            {
                await RecordDrainAsync(now, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is DbException { IsTransient: true } or
                    InvalidOperationException { InnerException: DbException { IsTransient: true } })
            {
                // EF can wrap a transient provider failure. Only replay this conditional
                // write, once, with a fresh context and the original cleanup deadline.
                // If the first attempt committed, DrainedAt is already set.
                await Task.Delay(Random.Shared.Next(50, 151), token);
                await RecordDrainAsync(now, token);
            }
        }

        async Task RecordDrainAsync(DateTimeOffset now, CancellationToken token)
        {
            // This can run after the activation, request, and grant have
            // ended. There is no lookup of the current route or authority.
            await using var scope = scopes.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            await db.Set<MemberReceiverStop>()
                .Where(s => s.Handle == handle && s.ReceiverId == receiver &&
                    s.StartedAt != null && s.StartedAt <= now && s.BlockedAt == null && s.DrainedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.DrainedAt, now), token);
        }
    }
}
