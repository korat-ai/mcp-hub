using Korat.Domain.Organizations;

namespace Korat.Cloud.Gateways.Admission;

internal sealed record WorkloadLimit(int Concurrent, int Requests, long Bytes)
{
    public bool Valid => Concurrent > 0 && Requests > 0 && Bytes > 0;
}

internal sealed record WorkloadBudget(WorkloadLimit Total, WorkloadLimit PerWorkload, WorkloadLimit PerCustomer);

internal enum WorkloadDecision { Denied, Unavailable, Overloaded, Admitted, Indeterminate }

/// <summary>
/// One instance per organization for the lifetime of the process. Zero waiting slots.
/// Only the trusted policy adapter may update the snapshot or invalidate it on read failure.
/// This gate does not grant Space access, authenticate a credential or stop a backend worker.
/// </summary>
internal sealed class LocalWorkloadAdmission
{
    private readonly object _sync = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _window, _leaseLifetime, _policyLifetime;
    private readonly OrganizationId _organization;
    private readonly WorkloadBudget _internal, _external;
    private long _windowStart, _policyStart, _revision;
    private Dictionary<WorkloadRoute, WorkloadPartition>? _routes;

    private readonly record struct Scope(WorkloadTraffic Traffic, Guid? Workload, Guid? Customer);
    private sealed class Usage
    {
        public int Concurrent;
        public int Requests;
        public long Bytes;

        public bool Fits(WorkloadLimit limit, long bytes) =>
            Concurrent < limit.Concurrent && Requests < limit.Requests && bytes <= limit.Bytes - Bytes;
    }

    // A handle is a process-local capability. Reference equality prevents stale cancellation
    // and completion after the same partition has acquired a new reservation.
    internal sealed class Lease(WorkloadPartition partition)
    {
        public WorkloadPartition Partition { get; } = partition;
    }

    private sealed record Reservation(long Start, int ResponseLimit, Scope[] Scopes)
    {
        public CancellationTokenSource? Worker { get; set; }
    }
    private readonly Dictionary<Lease, Reservation> _active = [];
    private readonly Dictionary<Scope, Usage> _usage = [];

    public LocalWorkloadAdmission(OrganizationId organization, WorkloadBudget internalBudget,
        WorkloadBudget customerBudget, TimeSpan window, TimeSpan leaseLifetime,
        TimeSpan policyLifetime, TimeProvider time)
    {
        if (organization.Value == Guid.Empty || window <= TimeSpan.Zero || leaseLifetime <= TimeSpan.Zero
            || policyLifetime <= TimeSpan.Zero || !Valid(internalBudget) || !Valid(customerBudget))
            throw new ArgumentException("Invalid workload limits or organization.");

        _organization = organization;
        _internal = internalBudget;
        _external = customerBudget;
        _window = window;
        _leaseLifetime = leaseLifetime;
        _policyLifetime = policyLifetime;
        _time = time;
        _windowStart = time.GetTimestamp();

        static bool Valid(WorkloadBudget budget) =>
            budget is { Total.Valid: true, PerWorkload.Valid: true, PerCustomer.Valid: true };
    }

    public bool Install(WorkloadPolicy snapshot)
    {
        if (snapshot.Organization != _organization) return false;
        lock (_sync)
        {
            if (snapshot.Revision <= _revision) return false;
            var now = _time.GetTimestamp();
            Sweep(now);
            _revision = snapshot.Revision;
            _policyStart = now;
            _routes = snapshot.Index();
            // New lookups cannot reuse cached data from an older policy. An existing call
            // may finish on its original partition only if its authority is still identical.
            foreach (var lease in _active.Keys.ToArray())
            {
                var current = _routes?.GetValueOrDefault(lease.Partition.Grant.Route);
                if (current is null || current.Registration != lease.Partition.Registration
                    || current.Grant != lease.Partition.Grant)
                    Release(lease);
            }
            return _routes is not null;
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _routes = null;
            foreach (var lease in _active.Keys.ToArray()) Release(lease);
        }
    }

    public WorkloadDecision Admit(WorkloadRoute route, int requestBytes, int responseLimit, out Lease? lease)
    {
        lock (_sync)
        {
            lease = null;
            var now = _time.GetTimestamp();
            Sweep(now);
            if (_routes is null) return WorkloadDecision.Unavailable;
            if (requestBytes < 0 || responseLimit < 0 || route is null || !_routes.TryGetValue(route, out var key))
                return WorkloadDecision.Denied;

            var traffic = key.Registration.Traffic;
            var budget = traffic == WorkloadTraffic.Internal ? _internal : _external;
            var cost = (long)requestBytes + responseLimit;
            Scope total = new(traffic, null, null);
            Scope workload = new(traffic, route.Caller.Workload, null);
            Scope customer = new(traffic, null, route.Caller.Customer);
            var external = traffic == WorkloadTraffic.CustomerFacing;
            if (!Fits(total, budget.Total) || !Fits(workload, budget.PerWorkload)
                || external && !Fits(customer, budget.PerCustomer))
                return WorkloadDecision.Overloaded;

            Scope[] scopes = external ? [total, workload, customer] : [total, workload];
            foreach (var scope in scopes)
            {
                if (!_usage.TryGetValue(scope, out var usage)) _usage.Add(scope, usage = new());
                usage.Concurrent++;
                usage.Requests++;
                usage.Bytes += cost;
            }
            lease = new(key);
            _active.Add(lease, new(now, responseLimit, scopes));
            return WorkloadDecision.Admitted;

            bool Fits(Scope scope, WorkloadLimit limit) =>
                _usage.TryGetValue(scope, out var used) ? used.Fits(limit, cost) : cost <= limit.Bytes;
        }
    }

    // Revalidate after the remote reservation. Arm cancellation under the same lock
    // as withdrawal, before the adapter can start work outside this gate.
    internal bool TryBind(Lease lease, CancellationTokenSource worker, TimeSpan remaining)
    {
        lock (_sync)
        {
            var now = _time.GetTimestamp();
            Sweep(now);
            if (!_active.TryGetValue(lease, out var reservation) || reservation.Worker is not null)
                return false;
            var policy = _policyLifetime - _time.GetElapsedTime(_policyStart, now);
            var local = _leaseLifetime - _time.GetElapsedTime(reservation.Start, now);
            var lifetime = remaining < local ? remaining : local;
            if (policy < lifetime) lifetime = policy;
            if (lifetime <= TimeSpan.Zero || worker.IsCancellationRequested) return false;
            worker.CancelAfter(lifetime);
            reservation.Worker = worker;
            return true;
        }
    }

    // Final, one-shot check at the delivery boundary. A wrong destination or oversized reply
    // consumes the handle too. Do not retry an uncertain dispatch.
    public bool TryComplete(Lease lease, WorkloadPartition destination, int responseBytes)
    {
        lock (_sync)
        {
            Sweep(_time.GetTimestamp());
            var reservation = Release(lease, cancel: false);
            return reservation is not null && lease.Partition == destination
                && responseBytes >= 0 && responseBytes <= reservation.ResponseLimit;
        }
    }

    public void Cancel(Lease lease)
    {
        lock (_sync) Release(lease);
    }

    private Reservation? Release(Lease lease, bool cancel = true)
    {
        if (!_active.Remove(lease, out var reservation)) return null;
        foreach (var scope in reservation.Scopes) _usage[scope].Concurrent--;
        if (cancel && reservation.Worker is { } worker) _ = SignalStopAsync(worker);
        return reservation;
    }

    private static async Task SignalStopAsync(CancellationTokenSource worker)
    {
        // CancelAsync changes token state synchronously but schedules callbacks off the lock.
        try { await worker.CancelAsync(); }
        catch (AggregateException) { /* A callback cannot undo the withdrawal. */ }
    }

    private void Sweep(long now)
    {
        if (_routes is not null && _time.GetElapsedTime(_policyStart, now) >= _policyLifetime)
            _routes = null;

        foreach (var (lease, reservation) in _active)
            if (_routes is null || _time.GetElapsedTime(reservation.Start, now) >= _leaseLifetime)
                Release(lease);

        if (_time.GetElapsedTime(_windowStart, now) < _window) return;
        _windowStart = now;
        _usage.Clear();
        foreach (var reservation in _active.Values)
            foreach (var scope in reservation.Scopes)
            {
                if (!_usage.TryGetValue(scope, out var usage)) _usage.Add(scope, usage = new());
                usage.Concurrent++;
            }
    }
}
