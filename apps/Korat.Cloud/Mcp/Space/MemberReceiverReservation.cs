using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Mcp.Space;

// The two callbacks stay with one opening. They cannot be reconstructed
// by looking up today's occupant of the same address.
internal sealed record MemberReceiverReservation(
    Func<CancellationToken, Task<bool>> StartAsync,
    Func<CancellationToken, Task> ConfirmAsync)
{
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
        if (!await ReserveAsync(pin, consumer, handle, null, ct, receiver)) return null;

        // Never retry a start, even after an ambiguous commit. Only the
        // successful caller can give its exact routing entry a completion.
        var state = 0;
        return new(StartAsync, ConfirmAsync);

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
            // This can run after the activation, request, and grant have
            // ended. There is no lookup of the current route or authority.
            await using var scope = scopes.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            var now = clock.GetUtcNow();
            await db.Set<MemberReceiverStop>()
                .Where(s => s.Handle == handle && s.ReceiverId == receiver &&
                    s.StartedAt != null && s.StartedAt <= now && s.BlockedAt == null && s.DrainedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.DrainedAt, now), token);
        }
    }
}
