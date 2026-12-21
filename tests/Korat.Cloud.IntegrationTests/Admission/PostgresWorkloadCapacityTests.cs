using Korat.Cloud.Gateways.Admission;
using Npgsql;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;

namespace Korat.Cloud.IntegrationTests.Admission;

[Trait("Category", "WorkloadCapacityPostgres")]
public sealed class PostgresWorkloadCapacityTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [CapacityPostgresFact]
    public async Task Competing_connections_cannot_multiply_organization_capacity()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        const int limit = 3;
        await database.ProvisionAsync(pool, Budget(new(limit, 100, 1000)));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, 16).Select(async _ =>
        {
            var store = new PostgresWorkloadCapacity(database.Factory);
            await gate.Task;
            return await store.ReserveAsync(pool, Request(), Ct);
        }).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(calls);
        Assert.All(results, x => Assert.Contains(x.Decision, new[] { Admitted, Overloaded }));
        var admitted = results.Where(x => x.Decision == Admitted).ToArray();
        Assert.InRange(admitted.Length, 1, limit);
        Assert.Equal(admitted.Length, admitted.Select(x => x.Permit).Distinct().Count());

        // NOWAIT may reject below the numerical limit under pressure. In the absence of contention,
        // the exact remaining number of reservations must fit and one extra must be refused.
        var fresh = new PostgresWorkloadCapacity(database.Factory);
        for (var i = admitted.Length; i < limit; i++)
            await Acquire(fresh, pool, Request());
        Assert.Equal(Overloaded, (await fresh.ReserveAsync(pool, Request(), Ct)).Decision);
    }

    [CapacityPostgresFact]
    public async Task A_locked_pool_refuses_without_waiting_and_does_not_block_another_pool()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        var other = pool with { Traffic = WorkloadTraffic.Internal };
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100)));
        await database.ProvisionAsync(other, Budget(new(1, 10, 100)));
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT organization FROM workload_capacity.pools
            WHERE organization = @organization AND traffic = @traffic FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue("organization", pool.Organization);
        command.Parameters.AddWithValue("traffic", (int)pool.Traffic);
        Assert.Equal(pool.Organization, Assert.IsType<Guid>(await command.ExecuteScalarAsync()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var store = new PostgresWorkloadCapacity(database.Factory);
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), timeout.Token)).Decision);
        Assert.Equal(Admitted, (await store.ReserveAsync(other, Request(internalTraffic: true), timeout.Token)).Decision);
        await transaction.RollbackAsync();
        await Acquire(store, pool, Request());
    }

    [CapacityPostgresFact]
    public async Task Customer_limits_span_workloads_and_traffic_and_organization_pools_are_distinct()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        var internalPool = pool with { Traffic = WorkloadTraffic.Internal };
        var anotherOrganization = NewPool();
        var budget = Budget(new(2, 100, 1000), new(1, 100, 1000), new(1, 100, 1000));
        foreach (var p in new[] { pool, internalPool, anotherOrganization })
            await database.ProvisionAsync(p, budget);
        var store = new PostgresWorkloadCapacity(database.Factory);
        var original = Request();
        await Acquire(store, pool, original);
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(workload: original.Workload), Ct)).Decision);
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(customer: original.Customer), Ct)).Decision);
        await Acquire(store, pool, Request());
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        await Acquire(store, internalPool, Request(internalTraffic: true));
        await Acquire(store, anotherOrganization, Request(customer: original.Customer, workload: original.Workload));
    }

    [CapacityPostgresFact]
    public async Task Cancelled_reservations_charge_workload_requests_and_shared_customer_and_total_bytes()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100), new(1, 2, 100), new(1, 10, 80)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var first = Request(bytes: 80);
        await CancelReservation(first);
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(customer: first.Customer), Ct)).Decision);
        await CancelReservation(Request(workload: first.Workload, bytes: 10));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(workload: first.Workload), Ct)).Decision);
        await CancelReservation(Request(bytes: 10));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);

        async Task CancelReservation(CapacityRequest request)
        {
            var permit = await Acquire(store, pool, request);
            // Finish before Start releases concurrency but never refunds the budget.
            Assert.False(await store.FinishAsync(pool, request.Worker, permit, Ct));
        }
    }

    [CapacityPostgresFact]
    public async Task Workload_bytes_and_customer_request_caps_accumulate_across_other_boundaries()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 10, 80), new(1, 10, 40), new(1, 1, 80)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var original = Request(bytes: 40);
        var permit = await Acquire(store, pool, original);
        Assert.False(await store.FinishAsync(pool, original.Worker, permit, Ct));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(workload: original.Workload), Ct)).Decision);
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(customer: original.Customer), Ct)).Decision);
        // Neither rejection can have charged bytes, since the exact rest of the total fits.
        await Acquire(store, pool, Request(bytes: 40));
    }

    [CapacityPostgresFact]
    public async Task Completion_does_not_refund_total_requests_and_window_reset_preserves_active_slots()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(2, 2, 100)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var a = Request();
        var aPermit = await Acquire(store, pool, a);
        Assert.True(await store.StartAsync(pool, a.Worker, aPermit, Ct));
        var b = Request();
        var bPermit = await Acquire(store, pool, b);
        Assert.True(await store.StartAsync(pool, b.Worker, bPermit, Ct));
        Assert.True(await store.FinishAsync(pool, b.Worker, bPermit, Ct));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);

        await database.ExecuteAsync("UPDATE workload_capacity.permits SET window_end_ms = 1");
        Assert.Equal(Denied, (await store.ReserveAsync(pool, b, Ct)).Decision);
        await Acquire(store, pool, Request());
        // One request remains in the new window but there are already two occupied slots.
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        Assert.True(await store.FinishAsync(pool, a.Worker, aPermit, Ct));
        await Acquire(store, pool, Request());
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
    }

    [CapacityPostgresFact]
    public async Task Duplicate_and_foreign_transitions_never_release_another_permit_across_store_instances()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        var foreignPool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 20, 100)));
        await database.ProvisionAsync(foreignPool, Budget(new(1, 20, 100)));
        var first = Request();
        var permit = await Acquire(new PostgresWorkloadCapacity(database.Factory), pool, first);
        // A new store has a fresh DbContext and physical connection for each call.
        var fresh = new PostgresWorkloadCapacity(database.Factory);
        Assert.Equal(Denied, (await fresh.ReserveAsync(pool, first, Ct)).Decision);
        Assert.Equal(Denied, (await fresh.ReserveAsync(pool, first with { Worker = Guid.NewGuid() }, Ct)).Decision);
        Assert.False(await fresh.StartAsync(pool, Guid.NewGuid(), permit, Ct));
        Assert.False(await fresh.StartAsync(foreignPool, first.Worker, permit, Ct));
        Assert.True(await fresh.StartAsync(pool, first.Worker, permit, Ct));
        Assert.False(await fresh.StartAsync(pool, first.Worker, permit, Ct));
        Assert.False(await fresh.FinishAsync(pool, Guid.NewGuid(), permit, Ct));
        Assert.False(await fresh.FinishAsync(foreignPool, first.Worker, permit, Ct));
        Assert.False(await fresh.FinishAsync(pool, first.Worker, Guid.NewGuid(), Ct));
        Assert.Equal(Overloaded, (await fresh.ReserveAsync(pool, Request(), Ct)).Decision);
        Assert.True(await fresh.FinishAsync(pool, first.Worker, permit, Ct));
        Assert.Equal(Denied, (await fresh.ReserveAsync(pool, first, Ct)).Decision);
        var next = Request(worker: first.Worker);
        var nextPermit = await Acquire(fresh, pool, next);
        Assert.NotEqual(permit, nextPermit);
        Assert.False(await fresh.FinishAsync(pool, first.Worker, permit, Ct));
        Assert.False(await fresh.StartAsync(pool, first.Worker, permit, Ct));
        Assert.Equal(Overloaded, (await fresh.ReserveAsync(pool, Request(), Ct)).Decision);
    }

    [CapacityPostgresFact]
    public async Task Expiry_reclaims_abandoned_reservations_but_started_workers_hold_capacity_until_fenced()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var abandoned = Request();
        var abandonedPermit = await Acquire(store, pool, abandoned);
        await Expire(abandonedPermit);
        Assert.False(await store.StartAsync(pool, abandoned.Worker, abandonedPermit, Ct));
        Assert.Equal(Denied, (await store.ReserveAsync(pool, abandoned, Ct)).Decision);

        var running = Request();
        var runningPermit = await Acquire(store, pool, running);
        Assert.True(await store.StartAsync(pool, running.Worker, runningPermit, Ct));
        await Expire(runningPermit);
        Assert.False(await store.FinishAsync(pool, abandoned.Worker, abandonedPermit, Ct));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        Assert.True(await store.FenceStoppedWorkerAsync(pool, running.Worker, Ct));
        Assert.Equal(Denied, (await store.ReserveAsync(pool, Request(worker: running.Worker), Ct)).Decision);
        await Acquire(store, pool, Request());
        Assert.True(await store.FenceStoppedWorkerAsync(pool, running.Worker, Ct));
        Assert.False(await store.FinishAsync(pool, running.Worker, runningPermit, Ct));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);

        Task Expire(Guid permit) => database.ExecuteAsync("""
            UPDATE workload_capacity.permits SET expires_ms = 1 WHERE permit = @permit
            """, ("permit", permit));
    }

    [CapacityPostgresFact]
    public async Task A_late_finish_releases_started_capacity_without_authorizing_late_completion()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var running = Request();
        var permit = await Acquire(store, pool, running);
        Assert.True(await store.StartAsync(pool, running.Worker, permit, Ct));
        await database.ExecuteAsync("UPDATE workload_capacity.permits SET expires_ms = 1");
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        Assert.False(await store.FinishAsync(pool, running.Worker, permit, Ct));
        await Acquire(store, pool, Request());
        Assert.False(await store.FinishAsync(pool, running.Worker, permit, Ct));
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
    }

    [CapacityPostgresFact]
    public async Task Missing_or_stale_budget_fails_closed_and_version_change_never_releases_slots()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        var store = new PostgresWorkloadCapacity(database.Factory);
        Assert.Equal(Unavailable, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100)), version: 2);
        Assert.Equal(Unavailable, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
        var active = Request(version: 2);
        var permit = await Acquire(store, pool, active);
        Assert.True(await store.StartAsync(pool, active.Worker, permit, Ct));
        await database.ExecuteAsync("UPDATE workload_capacity.pools SET version = 3");
        var fresh = new PostgresWorkloadCapacity(database.Factory);
        Assert.Equal(Unavailable, (await fresh.ReserveAsync(pool, Request(version: 2), Ct)).Decision);
        Assert.Equal(Overloaded, (await fresh.ReserveAsync(pool, Request(version: 3), Ct)).Decision);
        Assert.False(await fresh.FinishAsync(pool, active.Worker, permit, Ct));
        await Acquire(fresh, pool, Request(version: 3));
    }

    [CapacityPostgresFact]
    public async Task Admission_timeout_blocks_late_start_but_does_not_interrupt_running_work()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        await database.ProvisionAsync(pool, Budget(new(1, 2, 100)));
        var store = new PostgresWorkloadCapacity(database.Factory);
        var late = Request();
        var latePermit = await Acquire(store, pool, late);
        await database.ExecuteAsync("UPDATE workload_capacity.permits SET deadline_ms = 1");
        Assert.False(await store.StartAsync(pool, late.Worker, latePermit, Ct));

        // The lost, unstarted permit releases concurrency without a worker fence.
        var running = Request();
        var permit = await Acquire(store, pool, running);
        Assert.True(await store.StartAsync(pool, running.Worker, permit, Ct));
        await database.ExecuteAsync("UPDATE workload_capacity.permits SET deadline_ms = 1");
        Assert.True(await store.FinishAsync(pool, running.Worker, permit, Ct));
        // Both reservations still count toward the request budget.
        Assert.Equal(Overloaded, (await store.ReserveAsync(pool, Request(), Ct)).Decision);
    }

    [CapacityPostgresFact]
    public async Task Admission_deadline_is_bounded_and_lease_lifetime_is_independent()
    {
        await using var database = await CapacityDatabase.CreateAsync();
        var pool = NewPool();
        const int leaseMs = 30000;
        await database.ProvisionAsync(pool, Budget(new(1, 10, 100)), leaseMs: leaseMs);
        var store = new PostgresWorkloadCapacity(database.Factory);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.Equal(Denied, (await store.ReserveAsync(pool, Request() with { DeadlineUnixMs = now - 1 }, Ct)).Decision);
        Assert.Equal(Denied, (await store.ReserveAsync(pool, Request() with { DeadlineUnixMs = now + 60000 }, Ct)).Decision);
        var request = Request();
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = await store.ReserveAsync(pool, request, Ct);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.Equal(Admitted, result.Decision);
        Assert.InRange(result.ExpiresUnixMs, before + leaseMs, after + leaseMs);
        Assert.True(result.ExpiresUnixMs > request.DeadlineUnixMs);
        Assert.NotEqual(Guid.Empty, result.Permit);
    }

    private static CapacityPool NewPool() => new(Guid.NewGuid(), WorkloadTraffic.CustomerFacing);

    private static WorkloadBudget Budget(WorkloadLimit total, WorkloadLimit? workload = null, WorkloadLimit? customer = null) =>
        new(total, workload ?? total, customer ?? total);

    private static CapacityRequest Request(Guid? worker = null, Guid? workload = null, Guid? customer = null,
        long bytes = 1, long version = 1, bool internalTraffic = false) => new(worker ?? Guid.NewGuid(), Guid.NewGuid(),
        workload ?? Guid.NewGuid(), internalTraffic ? null : customer ?? Guid.NewGuid(), bytes,
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 25000, version);

    private static async Task<Guid> Acquire(PostgresWorkloadCapacity store, CapacityPool pool, CapacityRequest request)
    {
        var reply = await store.ReserveAsync(pool, request, Ct);
        Assert.Equal(Admitted, reply.Decision);
        Assert.NotEqual(Guid.Empty, reply.Permit);
        return reply.Permit;
    }
}
