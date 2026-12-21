using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Gateways.Admission;

// Default non-reentrant scheduling orders this pool's short operations only.
// No work runs inside a grain turn. PostgreSQL remains authoritative across
// activation changes, duplicate activations and loss of the RPC reply.
internal sealed class WorkloadCapacityGrain(IDbContextFactory<KoratDbContext> factory)
    : Grain, IWorkloadCapacityGrain
{
    private readonly IWorkloadCapacityStore _store = new PostgresWorkloadCapacity(factory);

    public Task<CapacityReply> ReserveAsync(CapacityRequest request, CancellationToken ct) =>
        Apply((pool, token) => _store.ReserveAsync(pool, request, token),
            new CapacityReply(WorkloadDecision.Unavailable), ct);

    public Task<bool> StartAsync(Guid worker, Guid permit, CancellationToken ct) =>
        Apply((pool, token) => _store.StartAsync(pool, worker, permit, token), false, ct);

    public Task<bool> FinishAsync(Guid worker, Guid permit, CancellationToken ct) =>
        Apply((pool, token) => _store.FinishAsync(pool, worker, permit, token), false, ct);

    public Task<bool> FenceStoppedWorkerAsync(Guid worker, CancellationToken ct) =>
        Apply((pool, token) => _store.FenceStoppedWorkerAsync(pool, worker, token), false, ct);

    private async Task<T> Apply<T>(Func<CapacityPool, CancellationToken, Task<T>> operation,
        T unavailable, CancellationToken ct)
    {
        var organization = this.GetPrimaryKey(out var extension);
        var pool = CapacityPool.FromKey(organization, extension);
        if (!pool.Valid || ct.IsCancellationRequested) return unavailable;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await operation(pool, timeout.Token);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or DbUpdateException
                                   or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            // A commit may have completed. Never retry on an uncertain database response.
            return unavailable;
        }
    }
}
