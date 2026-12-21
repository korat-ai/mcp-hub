namespace Korat.Cloud.Gateways.Admission;

// Read independently of the worker and the capacity ledger. Only a trusted
// publisher may advance the organization snapshot used by this reader.
internal interface IWorkloadAuthority
{
    Task<bool> IsCurrentAsync(WorkloadPartition partition, CancellationToken ct);
}

internal sealed partial class LocalWorkloadAdmission
{
    private readonly IWorkloadAuthority? _authority;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromMilliseconds(500);

    public Task<(WorkloadDecision Decision, WorkloadSession? Session)> OpenSessionAsync(
        WorkloadRoute route, CancellationToken ct = default) =>
        OpenVerifiedSessionAsync(route, null, ct);

    private async Task<(WorkloadDecision Decision, WorkloadSession? Session)> OpenVerifiedSessionAsync(
        WorkloadRoute route, ReadConnection? connection, CancellationToken ct)
    {
        WorkloadPartition? partition;
        lock (_sync)
        {
            Sweep(_time.GetTimestamp());
            if (_authority is null || _sessionLimits is null || _routes is null)
                return (WorkloadDecision.Unavailable, null);
            if (route is null || !_routes.TryGetValue(route, out partition))
                return (WorkloadDecision.Denied, null);
        }

        var decision = await CheckAuthorityAsync(partition, ct);
        if (decision != WorkloadDecision.Admitted) return (decision, null);
        decision = OpenSessionCore(route, connection, out var session, partition, ct);
        return (decision, session);
    }

    internal async ValueTask<WorkloadDecision> CheckAuthorityAsync(WorkloadPartition partition, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return WorkloadDecision.Denied;
        if (_authority is null) return WorkloadDecision.Admitted;

        var deadline = new WorkloadDeadline(_time, _time.GetTimestamp(), _time.GetUtcNow(), ReadTimeout);
        using var timeout = new CancellationTokenSource(ReadTimeout, _time);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var current = await _authority.IsCurrentAsync(partition, read.Token).WaitAsync(read.Token);
            if (!current)
            {
                RetireApproval(partition);
                return WorkloadDecision.Denied;
            }
            if (ct.IsCancellationRequested) return WorkloadDecision.Denied;
            if (!read.IsCancellationRequested && deadline.Remaining() > TimeSpan.Zero)
                return WorkloadDecision.Admitted;
        }
        catch (Exception)
        {
            // Ending one request or its monitor does not withdraw anyone else's approval.
            if (ct.IsCancellationRequested) return WorkloadDecision.Denied;
        }

        RetireApproval(partition);
        return WorkloadDecision.Unavailable;
    }

    private void RetireApproval(WorkloadPartition partition)
    {
        lock (_sync)
        {
            // A slow read for a previous grant must not retire its replacement.
            if (!StillAuthorized(partition)) return;
            _routes!.Remove(partition.Grant.Route);
            foreach (var (handle, session) in _sessions)
                if (!StillAuthorized(session.Target.Partition)) _sessions.Remove(handle);
            foreach (var lease in _active.Keys)
                if (!StillAuthorized(lease.Partition)) Release(lease);
        }
    }

    // Do not race a worker against a cancellation signal. A reply (including
    // an acknowledged stop) is required before its central slot can be freed.
    internal IAsyncDisposable? Observe(Lease lease, CancellationToken stop) =>
        _authority is null ? null : new Observation(this, lease, stop);

    private sealed class Observation : IAsyncDisposable
    {
        private readonly CancellationTokenSource _watching;
        private readonly Task _monitor;

        public Observation(LocalWorkloadAdmission gate, Lease lease, CancellationToken stop)
        {
            _watching = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _monitor = gate.WatchAsync(lease, _watching.Token);
        }

        public async ValueTask DisposeAsync()
        {
            using (_watching)
            {
                await _watching.CancelAsync();
                await _monitor;
            }
        }
    }

    private async Task WatchAsync(Lease lease, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(RecheckInterval, _time, ct);
                if (await CheckAuthorityAsync(lease.Partition, ct) != WorkloadDecision.Admitted) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
