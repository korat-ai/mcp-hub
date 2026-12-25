namespace Korat.Cloud.Web.Spaces;

// Process-local gate for a disposable installation. PostgreSQL also coordinates
// distinct processes that use the same installation marker and activation slots.
internal sealed class MemberToolMaintenanceGate(Guid installationId, bool budget = false,
    Guid? observationWorkerId = null) : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = new();
    private int _waiting;

    internal Guid InstallationId { get; } = installationId != Guid.Empty
        ? installationId : throw new ArgumentException("Installation ID is required.", nameof(installationId));

    internal bool Budget { get; } = budget;

    internal Guid? ObservationWorkerId => ObservationCapacity?.WorkerId;

    internal MemberToolObservationCapacity? ObservationCapacity { get; } = observationWorkerId is { } worker
        ? budget && worker != Guid.Empty ? new(installationId, worker)
            : throw new ArgumentException("An observation worker requires a budget and a nonempty ID.", nameof(observationWorkerId))
        : null;

    public void Dispose() => ObservationCapacity?.Stop();

    public ValueTask DisposeAsync() => new(ObservationCapacity?.Stop() ?? Task.CompletedTask);

    internal int TrackedActivationCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    internal int WaitingObserverCount
    {
        get { lock (_gate) return _waiting; }
    }

    private sealed class Entry
    {
        internal int Observers;
        internal TaskCompletionSource? MaintenanceEnded;
    }

    internal async ValueTask<IDisposable> ObserveAsync(Guid activationId, CancellationToken ct)
    {
        while (true)
        {
            Task maintenanceEnded;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!_entries.TryGetValue(activationId, out var entry))
                    _entries.Add(activationId, entry = new Entry());

                if (entry.MaintenanceEnded is null)
                {
                    entry.Observers++;
                    return new Lease(() => EndObservation(activationId));
                }
                maintenanceEnded = entry.MaintenanceEnded.Task;
                _waiting++;
            }
            // Cancellation abandons only this wait. Recheck under the lock
            // since another operator may now own the activation.
            try { await maintenanceEnded.WaitAsync(ct); }
            finally { lock (_gate) _waiting--; }
        }
    }

    internal IDisposable? TryMaintain(Guid activationId)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(activationId)) return null;
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _entries.Add(activationId, new Entry { MaintenanceEnded = ended });
            return new Lease(() => EndMaintenance(activationId, ended));
        }
    }

    private void EndObservation(Guid activationId)
    {
        lock (_gate)
        {
            if (--_entries[activationId].Observers == 0)
                _entries.Remove(activationId);
        }
    }

    private void EndMaintenance(Guid activationId, TaskCompletionSource ended)
    {
        lock (_gate)
            _entries.Remove(activationId);
        ended.SetResult();
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
