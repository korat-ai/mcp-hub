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
internal sealed partial class LocalWorkloadAdmission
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

    private sealed record Reservation(long Start, int ResponseLimit, Scope[] Scopes, SessionWork? Session)
    {
        public CancellationTokenSource? Worker { get; set; }
        public ITimer? Alarm { get; set; }
        public long BoundAt { get; set; }
        public TimeSpan SharedLifetime { get; set; }
    }
    private readonly Dictionary<Lease, Reservation> _active = [];
    private readonly Dictionary<Scope, Usage> _usage = [];

    public LocalWorkloadAdmission(OrganizationId organization, WorkloadBudget internalBudget,
        WorkloadBudget customerBudget, TimeSpan window, TimeSpan leaseLifetime,
        TimeSpan policyLifetime, TimeProvider time, WorkloadSessionLimits? sessionLimits = null)
    {
        if (organization.Value == Guid.Empty || window <= TimeSpan.Zero || leaseLifetime <= TimeSpan.Zero
            || policyLifetime <= TimeSpan.Zero || !Valid(internalBudget) || !Valid(customerBudget)
            || sessionLimits is { Valid: false })
            throw new ArgumentException("Invalid workload limits or organization.");

        _sessionLimits = sessionLimits;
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
            RefreshSessions();
            foreach (var lease in _active.Keys.ToArray())
                if (!StillAuthorized(lease.Partition)) Release(lease);
            return _routes is not null;
        }
    }

    private bool StillAuthorized(WorkloadPartition original) =>
        _routes?.GetValueOrDefault(original.Grant.Route) is { } current
        && current.Registration == original.Registration && current.Grant == original.Grant;

    public void Invalidate()
    {
        lock (_sync)
        {
            _routes = null;
            _sessions.Clear();
            foreach (var lease in _active.Keys.ToArray()) Release(lease);
        }
    }

    public WorkloadDecision Admit(WorkloadRoute route, int requestBytes, int responseLimit, out Lease? lease) =>
        AdmitCore(route, requestBytes, responseLimit, null, out lease);

    private WorkloadDecision AdmitCore(WorkloadRoute route, int requestBytes, int responseLimit,
        SessionWork? session, out Lease? lease)
    {
        lock (_sync)
        {
            lease = null;
            var now = _time.GetTimestamp();
            Sweep(now);
            if (_routes is null) return WorkloadDecision.Unavailable;
            if (requestBytes < 0 || responseLimit < 0 || route is null || !_routes.TryGetValue(route, out var key))
                return WorkloadDecision.Denied;

            if (session is not null)
            {
                var decision = CheckSession(session, route, responseLimit);
                if (decision != WorkloadDecision.Admitted) return decision;
            }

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
            _active.Add(lease, new(now, responseLimit, scopes, session));
            return WorkloadDecision.Admitted;

            bool Fits(Scope scope, WorkloadLimit limit) =>
                _usage.TryGetValue(scope, out var used) ? used.Fits(limit, cost) : cost <= limit.Bytes;
        }
    }

    // Revalidate after the remote reservation. Arm cancellation under the same lock
    // as withdrawal, before the adapter can start work outside this gate.
    internal bool TryBind(Lease lease, CancellationTokenSource worker, TimeSpan remaining)
    {
        var boundAt = _time.GetTimestamp();
        lock (_sync)
        {
            var now = _time.GetTimestamp();
            Sweep(now);
            if (!_active.TryGetValue(lease, out var reservation) || reservation.Worker is not null
                || worker.IsCancellationRequested || remaining <= _time.GetElapsedTime(boundAt, now))
                return false;
            reservation.BoundAt = boundAt;
            reservation.SharedLifetime = remaining;
            reservation.Worker = worker;
            reservation.Alarm = _time.CreateTimer(_ => OnDeadline(lease), null,
                NextCheck(reservation, now), Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    // A refresh can move the policy deadline while an old alarm is queued.
    // Re-read it under the withdrawal lock. Neither execution limit can move.
    private void OnDeadline(Lease lease)
    {
        lock (_sync)
        {
            var now = _time.GetTimestamp();
            Sweep(now);
            if (_active.TryGetValue(lease, out var reservation))
                reservation.Alarm!.Change(NextCheck(reservation, now), Timeout.InfiniteTimeSpan);
        }
    }

    private bool Expired(Reservation reservation, long now) =>
        _routes is null || _time.GetElapsedTime(_policyStart, now) >= _policyLifetime
        || reservation.Session is { } work && !_sessions.ContainsKey(work.Handle)
        || _time.GetElapsedTime(reservation.Start, now) >= _leaseLifetime
        || reservation.Worker is not null && _time.GetElapsedTime(reservation.BoundAt, now) >= reservation.SharedLifetime;

    private TimeSpan NextCheck(Reservation reservation, long now)
    {
        var policy = _policyLifetime - _time.GetElapsedTime(_policyStart, now);
        var local = _leaseLifetime - _time.GetElapsedTime(reservation.Start, now);
        var shared = reservation.SharedLifetime - _time.GetElapsedTime(reservation.BoundAt, now);
        var ticks = Math.Min(policy.Ticks, Math.Min(local.Ticks, shared.Ticks));
        if (reservation.Session is { } work)
        {
            var age = _time.GetElapsedTime(_sessions[work.Handle].Start, now);
            ticks = Math.Min(ticks, (_sessionLimits!.Lifetime - age).Ticks);
        }
        return TimeSpan.FromTicks(Math.Clamp(ticks, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerDay));
    }

    // Final, one-shot check at the delivery boundary. A wrong destination or oversized reply
    // consumes the handle too. Do not retry an uncertain dispatch.
    public bool TryComplete(Lease lease, WorkloadPartition destination, int responseBytes)
    {
        lock (_sync)
        {
            Sweep(_time.GetTimestamp());
            var reservation = Release(lease, cancel: false);
            return reservation is { Session: null } && reservation.Worker?.IsCancellationRequested != true
                && lease.Partition == destination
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
        reservation.Alarm?.Dispose();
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

        SweepSessions(now);
        foreach (var (lease, reservation) in _active)
            if (Expired(reservation, now))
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
