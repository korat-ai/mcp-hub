using Korat.GrainInterfaces;

namespace Korat.Cloud.Mcp.Space;

// One backend incarnation. Order the short database operations, never the
// network requests. Inbound notifications must not wait for discovery or
// for a database round trip. Coalesce a burst and record the observation gap.
internal sealed class MemberToolWatch(MemberToolObserver observer, MemberToolScope scope,
    Func<CancellationToken, Task<MemberToolWorkerStamp?>>? readStamp = null)
{
    private readonly object _gate = new();
    private Task<MemberToolReading> _state = Task.FromResult(MemberToolReading.Unavailable);
    private bool _changed, _gap, _closed, _queued;

    internal Task Settled { get { lock (_gate) return _state; } }

    internal Task<MemberToolReading> BeginAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed) return Task.FromResult(MemberToolReading.Unavailable);
            var next = BeginAfterAsync(_state, _changed, _gap, ct);
            _changed = _gap = false;
            return _state = next;
        }
    }

    private async Task<MemberToolReading> BeginAfterAsync(Task<MemberToolReading> last, bool changed,
        bool gap, CancellationToken ct)
    {
        var prior = await last;
        if (changed || prior.Status != MemberToolStatus.Current)
            return await observer.RefreshAsync(scope, changed && !gap ? prior.Revision : Guid.Empty, ct);
        return await observer.BeginAsync(scope, ct);
    }

    internal Task<MemberToolReading> CompleteAsync(MemberToolReading attempt, MemberToolDefinitions definitions,
        CancellationToken ct, bool allowStreamRetry = false)
    {
        lock (_gate)
        {
            if (!Owns(attempt)) return Task.FromResult(MemberToolReading.Unavailable);
            return _state = CompleteCoreAsync(attempt, definitions, ct, allowStreamRetry);
        }
    }

    private async Task<MemberToolReading> CompleteCoreAsync(MemberToolReading attempt, MemberToolDefinitions definitions,
        CancellationToken ct, bool allowStreamRetry)
    {
        var result = await observer.CompleteAsync(scope, attempt.Revision, definitions, ct, allowStreamRetry);
        // Do not retain the full definitions for the lifetime of this task.
        return result with { Snapshot = null, Admission = result.Status == MemberToolStatus.Pending ? attempt.Admission : null };
    }

    internal bool IsPending(MemberToolReading attempt)
    {
        lock (_gate) return Owns(attempt);
    }

    internal async Task<MemberToolReadStamp?> ReadStampAsync(MemberToolReading attempt, CancellationToken ct)
    {
        if (!IsPending(attempt)) return null;
        var stamp = await MemberToolWitness.ReadStampAsync(readStamp, ct, attempt.Admission);
        return stamp is not null && IsPending(attempt) ? new(scope, attempt.Revision, stamp) : null;
    }

    internal MemberToolWitness? CreateWitness(MemberToolReading completed, MemberToolReadStamp? before,
        MemberToolReadStamp? after)
    {
        lock (_gate)
            return !_closed && !_changed && !_gap && _state.IsCompletedSuccessfully &&
                ReferenceEquals(_state.Result, completed)
                    ? MemberToolWitness.Create(scope, completed, before, after) : null;
    }

    internal MemberToolWorkerStamp? ReadWitness(MemberToolWitness witness, MemberToolWitnessKey expected)
    {
        lock (_gate)
            return !_closed && !_changed && !_gap && _state.IsCompletedSuccessfully
                ? witness.Confirm(scope, _state.Result, expected) : null;
    }

    internal Task FinishObservationAsync(MemberToolReading attempt) => observer.FinishObservationAsync(scope, attempt);

    internal Task FailAsync(MemberToolReading attempt)
    {
        lock (_gate)
        {
            if (!Owns(attempt)) return Task.CompletedTask;
            return _state = observer.FailAsync(scope, attempt.Revision, CancellationToken.None);
        }
    }

    private bool Owns(MemberToolReading attempt) => !_closed && !_changed &&
        attempt.Status == MemberToolStatus.Pending && _state.IsCompletedSuccessfully &&
        ReferenceEquals(_state.Result, attempt);

    internal void Changed()
    {
        lock (_gate)
        {
            if (_closed) return;
            scope.Forget();
            if (_changed)
            {
                _gap = true;
                if (_queued) return;
            }
            _changed = _queued = true;
            _state = RecordChangeAfterAsync(_state);
        }
    }

    private async Task<MemberToolReading> RecordChangeAfterAsync(Task<MemberToolReading> last)
    {
        var prior = await last;
        // Coalesce only notifications still waiting to be recorded. A sibling
        // session may have published again without this backend refreshing.
        lock (_gate) _queued = false;
        return await observer.ChangedAsync(scope, prior.Revision);
    }

    internal void Closed()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            scope.Forget();
            if (!_changed) _state = InvalidateAfterAsync(_state);
        }
    }

    private async Task<MemberToolReading> InvalidateAfterAsync(Task<MemberToolReading> last)
    {
        var previous = await last;
        return previous.Status is MemberToolStatus.Pending or MemberToolStatus.Current
            ? await observer.InvalidateAsync(scope, previous.Revision, CancellationToken.None)
            : MemberToolReading.Unavailable;
    }
}
