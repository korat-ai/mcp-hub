namespace Korat.Cloud.Gateways.Admission;

internal enum WorkloadSessionOperation { Call, Discover, Subscribe, Notify, ReadEvent }

internal sealed record WorkloadSessionTarget(Guid SessionId, WorkloadPartition Partition);

internal sealed record WorkloadSessionResponse(WorkloadSessionTarget Recipient,
    ReadOnlyMemory<byte> Payload, bool Stopped = false);

// Only the exact object issued to this connection is a handle. Its ID is for
// checking replies, never for looking up authority on behalf of a client.
internal sealed class WorkloadSession
{
    public Guid Id { get; } = Guid.NewGuid();
}

internal sealed record WorkloadSessionLimits(int PerClass, int PerWorkload, int PerCustomer,
    int EventCount, int MaxPayloadBytes, TimeSpan Lifetime, TimeSpan CacheLifetime)
{
    public bool Valid => PerClass > 0 && PerWorkload > 0 && PerCustomer > 0
        && EventCount > 0 && MaxPayloadBytes > 0 && Lifetime > TimeSpan.Zero && CacheLifetime > TimeSpan.Zero;
}

internal sealed partial class LocalWorkloadAdmission
{
    private readonly WorkloadSessionLimits? _sessionLimits;
    private readonly Dictionary<WorkloadSession, SessionState> _sessions = [];

    private sealed record Catalog(long Start, byte[] Payload);
    private enum Subscription { None, Attempted, Active }

    private sealed class SessionState(WorkloadSessionTarget target, long start, ReadConnection? connection)
    {
        public WorkloadSessionTarget Target { get; } = target;
        public long Start { get; } = start;
        public ReadConnection? Connection { get; } = connection;
        public Catalog? Discovery { get; set; }
        public long LatestDiscovery { get; set; }
        public Subscription Status { get; set; }
        public Queue<byte[]> Events { get; } = new();
    }

    // Kept only by an active reservation. Cancellation and unconfirmed Finish
    // discard staged work without changing the connection's published state.
    private sealed class SessionWork(WorkloadSession handle, WorkloadSessionOperation operation, bool customerRead = false)
    {
        public WorkloadSession Handle { get; } = handle;
        public WorkloadSessionOperation Operation { get; } = operation;
        public bool CustomerRead { get; } = customerRead;
        public ReadConnection? Connection { get; set; }
        public bool TargetChecked { get; set; }
        public Catalog? Hit { get; set; }
        public long DiscoveryOrder { get; set; }
    }

    public WorkloadDecision OpenSession(WorkloadRoute route, out WorkloadSession? session) =>
        OpenSessionCore(route, null, out session);

    private WorkloadDecision OpenSessionCore(WorkloadRoute route, ReadConnection? connection,
        out WorkloadSession? session, WorkloadPartition? verified = null, CancellationToken ct = default)
    {
        lock (_sync)
        {
            session = null;
            var now = _time.GetTimestamp();
            Sweep(now);
            if (_sessionLimits is null || _routes is null) return WorkloadDecision.Unavailable;
            if (_authority is not null && verified is null) return WorkloadDecision.Unavailable;
            if (route is null || !_routes.TryGetValue(route, out var partition)) return WorkloadDecision.Denied;
            if (ct.IsCancellationRequested || verified is not null && partition != verified)
                return WorkloadDecision.Denied;

            var traffic = partition.Registration.Traffic;
            if (connection is not null && (traffic != WorkloadTraffic.CustomerFacing
                || connection.Identity.Binding != partition.Grant.Binding
                || connection.Identity.UpstreamPrincipal != partition.Grant.UpstreamPrincipal))
                return WorkloadDecision.Denied;
            int total = 0, workload = 0, customer = 0;
            foreach (var state in _sessions.Values)
            {
                if (connection is not null && state.Connection?.Identity.ConnectionId == connection.Identity.ConnectionId)
                    return WorkloadDecision.Denied;
                var other = state.Target.Partition;
                if (other.Registration.Traffic != traffic) continue;
                total++;
                if (other.Registration.Workload == route.Caller.Workload) workload++;
                if (traffic == WorkloadTraffic.CustomerFacing && other.Grant.Route.Caller.Customer == route.Caller.Customer)
                    customer++;
            }
            if (total >= _sessionLimits.PerClass || workload >= _sessionLimits.PerWorkload
                || customer >= _sessionLimits.PerCustomer)
                return WorkloadDecision.Overloaded;

            if (connection is not null && (!connection.Live || !_openedSources.TryAdd(connection.Source, new object())))
                return WorkloadDecision.Denied;
            session = new();
            _sessions.Add(session, new(new(session.Id, partition), now, connection));
            return WorkloadDecision.Admitted;
        }
    }

    public bool CloseSession(WorkloadSession session)
    {
        lock (_sync)
        {
            Sweep(_time.GetTimestamp());
            if (session is null || !_sessions.Remove(session)) return false;
            foreach (var (lease, reservation) in _active)
                if (reservation.Session?.Handle == session) Release(lease);
            return true;
        }
    }

    internal WorkloadDecision AdmitSession(WorkloadSession session, WorkloadRoute route,
        WorkloadSessionOperation operation, int requestBytes, int responseLimit, out Lease? lease) =>
        AdmitCore(route, requestBytes, responseLimit, new(session, operation), out lease);

    private WorkloadDecision CheckSession(SessionWork work, WorkloadRoute route, int responseLimit)
    {
        if (_sessionLimits is null || responseLimit > _sessionLimits.MaxPayloadBytes
            || work.Handle is null || !_sessions.TryGetValue(work.Handle, out var state)
            || state.Target.Partition.Grant.Route != route || !Enum.IsDefined(work.Operation)
            || work.CustomerRead != (state.Connection is not null)
            || work.CustomerRead && work.Operation != WorkloadSessionOperation.Call)
            return WorkloadDecision.Denied;
        work.Connection = state.Connection;

        // Pending leases reserve the single subscription or one queue slot
        // without exposing a subscription or an event until commit.
        int Pending() => _active.Values.Count(r => r.Session is { } other
            && other.Handle == work.Handle && other.Operation == work.Operation);
        switch (work.Operation)
        {
            case WorkloadSessionOperation.Subscribe when state.Status != Subscription.None || Pending() != 0:
            case WorkloadSessionOperation.Notify when state.Status != Subscription.Active:
            case WorkloadSessionOperation.ReadEvent when state.Status != Subscription.Active || state.Events.Count == 0:
                return WorkloadDecision.Denied;
            case WorkloadSessionOperation.Notify when Pending() >= _sessionLimits.EventCount - state.Events.Count:
                return WorkloadDecision.Overloaded;
            default:
                return WorkloadDecision.Admitted;
        }
    }

    internal bool TryDispatch(Lease lease, WorkloadDeadline deadline, CancellationToken admission,
        out WorkloadSessionTarget? target, out bool skipDispatch)
    {
        lock (_sync)
        {
            target = null;
            skipDispatch = false;
            var now = _time.GetTimestamp();
            Sweep(now);
            // Time spent waiting for this lock counts towards admission. Refuse
            // before choosing a destination or consuming a subscription attempt.
            if (deadline.Remaining() <= TimeSpan.Zero || admission.IsCancellationRequested
                || !_active.TryGetValue(lease, out var reservation)
                || reservation.PendingCost is not null
                || reservation.Worker is not { IsCancellationRequested: false })
                return false;
            if (reservation.Session is not { } work) return true;
            if (work.TargetChecked || !_sessions.TryGetValue(work.Handle, out var state)
                || state.Connection is { Live: false }) return false;

            // The target stays bound to the original partition. Only a lease
            // admitted in the current revision may use its discovery cache.
            if (work.Operation == WorkloadSessionOperation.Discover && lease.Partition.PolicyRevision == _revision)
            {
                work.Hit = state.Discovery;
                if (work.Hit is null) work.DiscoveryOrder = ++state.LatestDiscovery;
            }
            // Once a subscription can reach the source, an uncertain outcome
            // requires a fresh connection. Its old events carry this exact target.
            if (work.Operation == WorkloadSessionOperation.Subscribe)
                state.Status = Subscription.Attempted;
            work.TargetChecked = true;
            target = state.Target;
            skipDispatch = work.Hit is not null || work.Operation == WorkloadSessionOperation.ReadEvent;
            return true;
        }
    }

    internal WorkloadResult CompleteSession(Lease lease, WorkloadSessionTarget recipient, byte[] payload)
    {
        lock (_sync)
        {
            var now = _time.GetTimestamp();
            Sweep(now);
            var reservation = Release(lease, cancel: false);
            if (reservation?.Session is not { TargetChecked: true } work
                || reservation.Worker is not { IsCancellationRequested: false }
                || !_sessions.TryGetValue(work.Handle, out var state) || state.Target != recipient
                || payload is null || payload.Length > reservation.ResponseLimit
                || state.Connection is { Live: false })
                return new(WorkloadDecision.Denied);

            switch (work.Operation)
            {
                case WorkloadSessionOperation.Call:
                    break;
                case WorkloadSessionOperation.Discover:
                    if (work.Hit is { } hit)
                    {
                        // An already selected answer follows the same authority
                        // and age checks as any other in-flight reply.
                        if (hit.Payload.Length > reservation.ResponseLimit
                            || _time.GetElapsedTime(hit.Start, now) >= _sessionLimits!.CacheLifetime)
                            return new(WorkloadDecision.Denied);
                        return new(WorkloadDecision.Admitted, hit.Payload.ToArray());
                    }
                    // Overlapping misses may finish in any order. Only the most
                    // recently dispatched miss can populate the current catalog.
                    if (lease.Partition.PolicyRevision == _revision && work.DiscoveryOrder == state.LatestDiscovery)
                        state.Discovery = new(now, payload.ToArray());
                    break;
                case WorkloadSessionOperation.Subscribe:
                    if (state.Status != Subscription.Attempted) return new(WorkloadDecision.Denied);
                    state.Status = Subscription.Active;
                    break;
                case WorkloadSessionOperation.Notify:
                    if (state.Status != Subscription.Active) return new(WorkloadDecision.Denied);
                    if (state.Events.Count >= _sessionLimits!.EventCount) return new(WorkloadDecision.Overloaded);
                    state.Events.Enqueue(payload.ToArray());
                    return new(WorkloadDecision.Admitted);
                case WorkloadSessionOperation.ReadEvent:
                    if (state.Status != Subscription.Active || !state.Events.TryPeek(out var next)
                        || next.Length > reservation.ResponseLimit)
                        return new(WorkloadDecision.Denied);
                    return new(WorkloadDecision.Admitted, state.Events.Dequeue());
                default:
                    return new(WorkloadDecision.Denied);
            }
            // The coordinator passed a detached, bounded snapshot. No session
            // retains this array, even when a separate catalog copy was made.
            return new(WorkloadDecision.Admitted, payload);
        }
    }

    private void RefreshSessions()
    {
        foreach (var (handle, state) in _sessions)
        {
            if (!StillAuthorized(state.Target.Partition)) _sessions.Remove(handle);
            else state.Discovery = null;
        }
    }

    private void SweepSessions(long now)
    {
        if (_sessionLimits is null) return;
        foreach (var (handle, state) in _sessions)
        {
            if (_routes is null || _time.GetElapsedTime(state.Start, now) >= _sessionLimits.Lifetime
                || state.Connection is { Live: false })
                _sessions.Remove(handle);
            else if (state.Discovery is { } catalog
                && _time.GetElapsedTime(catalog.Start, now) >= _sessionLimits.CacheLifetime)
                state.Discovery = null;
        }
    }
}
