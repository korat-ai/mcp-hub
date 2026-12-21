using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Gateways.Admission;

// The separately provisioned ledger owns the clock, budgets and state transitions.
// No process-local fallback and no retry of an uncertain commit.
internal sealed class PostgresWorkloadCapacity(IDbContextFactory<KoratDbContext> factory) : IWorkloadCapacityStore
{
    private sealed record Reservation(string Decision, Guid? Permit, long? Expires);

    public async Task<CapacityReply> ReserveAsync(CapacityPool pool, CapacityRequest request, CancellationToken ct)
    {
        if (!pool.Valid || request is null || request.Worker == Guid.Empty || request.Attempt == Guid.Empty
            || request.Workload == Guid.Empty || request.Customer == Guid.Empty
            || (pool.Traffic == WorkloadTraffic.CustomerFacing) != request.Customer.HasValue
            || request.Bytes < 0 || request.BudgetVersion <= 0)
            return new(WorkloadDecision.Denied);

        var result = await ExecuteAsync<Reservation>($"""
            SELECT decision AS "Decision", token AS "Permit", expires AS "Expires"
            FROM workload_capacity.reserve({pool.Organization}, {(int)pool.Traffic}, {request.Worker},
                {request.Attempt}, {request.Workload}, {request.Customer}::uuid,
                {request.Bytes}, {request.DeadlineUnixMs}, {request.BudgetVersion})
            """, new("Overloaded", null, null), ct);

        return result switch
        {
            { Decision: "Admitted", Permit: Guid permit, Expires: long expires } when permit != Guid.Empty && expires > 0
                => new(WorkloadDecision.Admitted, permit, expires),
            { Decision: "Overloaded" } => new(WorkloadDecision.Overloaded),
            { Decision: "Denied" } => new(WorkloadDecision.Denied),
            _ => new(WorkloadDecision.Unavailable),
        };
    }

    public Task<bool> StartAsync(CapacityPool pool, Guid worker, Guid permit, CancellationToken ct) =>
        ExecuteAsync($"""
            SELECT workload_capacity.start_permit({pool.Organization}, {(int)pool.Traffic}, {worker}, {permit})
            """, false, ct);

    public Task<bool> FinishAsync(CapacityPool pool, Guid worker, Guid permit, CancellationToken ct) =>
        ExecuteAsync($"""
            SELECT workload_capacity.finish_permit({pool.Organization}, {(int)pool.Traffic}, {worker}, {permit})
            """, false, ct);

    public Task<bool> FenceStoppedWorkerAsync(CapacityPool pool, Guid worker, CancellationToken ct) =>
        !pool.Valid || worker == Guid.Empty ? Task.FromResult(false) : ExecuteAsync($"""
            SELECT workload_capacity.fence_stopped_worker({pool.Organization}, {(int)pool.Traffic}, {worker})
            """, false, ct);

    private async Task<T> ExecuteAsync<T>(FormattableString sql, T contention, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var rows = await db.Database.SqlQuery<T>(sql).ToArrayAsync(ct);
            var result = rows.Single();
            await tx.CommitAsync(ct);
            return result;
        }
        // The Npgsql EF execution strategy wraps a transient 55P03 in
        // InvalidOperationException. Other database failures must fail closed.
        catch (Exception error) when (error.GetBaseException() is PostgresException
                                     { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            return contention;
        }
    }
}
