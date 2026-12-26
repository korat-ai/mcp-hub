using Korat.Domain.Entities;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

public sealed partial class HttpMcpProxyGrain
{
    public Task CancelRestrictedMemberToolAsync(MemberActionDispatch dispatch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dispatch?.Evidence is { Worker: { } worker } evidence &&
            !string.IsNullOrWhiteSpace(evidence.SessionId) && evidence.ServerId == _server?.Id.Value &&
            _consumers.TryGetValue(evidence.SessionId, out var consumer) && consumer.Employee &&
            evidence.ConnectionId == consumer.ConnectionId.Value && worker.ExecutionId == consumer.Execution.ExecutionId)
            consumer.Attempts.Cancel(dispatch);
        return Task.CompletedTask;
    }

    // A FIFO has at most one active action. The grain turn can signal it while
    // the detached worker is waiting for HTTP, the push gate or a receiver.
    internal sealed class ActionAttempts(int capacity)
    {
        // Even a minimal normalized result with a positive numeric ID is over
        // 32 bytes. A withheld attempt must also occupy a slot for this execution.
        internal const int Limit = (int)(PayloadLimitPolicy.DefaultSessionHardLimitBytes / 32);
        internal enum Decision { New, Duplicate, Full, Cancelled }

        private readonly HashSet<Guid> _seen = [];
        private readonly HashSet<string> _early = [];
        private ActiveAction? _current;
        private Guid? _chargeable;

        internal void Cancel(MemberActionDispatch dispatch)
        {
            lock (_seen)
            {
                if (_current?.Dispatch == dispatch)
                    _current.Cancel();
                else if (!_seen.Contains(dispatch.AttemptId) && _seen.Count + _early.Count < capacity &&
                    dispatch.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    // Clock skew can put an early command outside the five-minute
                    // admission window even if the later dispatch is within it.
                    // The refused digest binds every dispatch field without retaining
                    // unbounded caller strings. No eviction: an early signal consumes a
                    // slot, then exchanges it for a seen ID on the matching dequeue.
                    _early.Add(MemberActionReply.Refused(dispatch).Digest());
                }
            }
        }

        internal ActiveAction Begin(MemberActionDispatch dispatch, CancellationToken lifetime)
        {
            lock (_seen)
            {
                // A duplicate cannot free a slot. Otherwise, a command received
                // at capacity could be overtaken by a delayed registration.
                var cancelled = _early.Count > 0 && !_seen.Contains(dispatch.AttemptId) &&
                    _early.Remove(MemberActionReply.Refused(dispatch).Digest());
                var result = Begin(dispatch.AttemptId);
                if (cancelled && result == Decision.New)
                {
                    _chargeable = null;
                    result = Decision.Cancelled;
                }
                var action = new ActiveAction(this, dispatch, result, lifetime);
                if (result == Decision.New) _current = action;
                return action;
            }
        }

        internal Decision Begin(Guid attempt)
        {
            _chargeable = null;
            if (_seen.Contains(attempt)) return Decision.Duplicate;
            if (_seen.Count + _early.Count >= capacity) return Decision.Full;
            _seen.Add(attempt);
            _chargeable = attempt;
            return Decision.New;
        }

        internal void Charge(Guid attempt)
        {
            if (_chargeable != attempt)
                throw new InvalidOperationException("An action reply was not pending.");
            _chargeable = null;
        }

        internal sealed class ActiveAction : IAsyncDisposable
        {
            private readonly ActionAttempts _owner;
            private readonly CancellationTokenSource? _stop;
            private Task? _callbacks;
            internal MemberActionDispatch Dispatch { get; }
            internal Decision Result { get; }
            internal CancellationToken Token => _stop!.Token;

            internal ActiveAction(ActionAttempts owner, MemberActionDispatch dispatch, Decision result, CancellationToken lifetime)
            {
                _owner = owner;
                Dispatch = dispatch;
                Result = result;
                if (result != Decision.New) return;
                _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                var remaining = dispatch.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero) _stop.CancelAfter(remaining);
                else _stop.Cancel();
            }

            // CancelAsync sets the flag synchronously. Never execute or wait
            // for arbitrary HTTP cancellation callbacks on the Orleans turn.
            internal void Cancel() => _callbacks ??= _stop!.CancelAsync();

            public async ValueTask DisposeAsync()
            {
                if (_stop is null) return;
                lock (_owner._seen)
                    _owner._current = null;
                try
                {
                    if (_callbacks is not null) await _callbacks;
                }
                catch (Exception) { /* A failed callback cannot undo withdrawal. */ }
                finally { _stop.Dispose(); }
            }
        }
    }
}
