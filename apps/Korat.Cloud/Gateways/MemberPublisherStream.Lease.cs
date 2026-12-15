using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

internal sealed partial class MemberPublisherStream
{
    private sealed record Binding(SessionId Session, ConnectionId Connection, McpServerId Server,
        Guid Profile, string Digest);

    private readonly record struct Window(long Started, DateTimeOffset Utc);
    private TimeProvider Clock => registration.Clock ?? TimeProvider.System;
    private Window Now() => new(Clock.GetTimestamp(), Clock.GetUtcNow());

    private bool Timely(Window start)
    {
        var age = Clock.GetElapsedTime(start.Started);
        var wall = Clock.GetUtcNow() - start.Utc;
        var lifetime = MemberDispatchProtocol.Lifetime;
        return age >= TimeSpan.Zero && age < lifetime && wall >= TimeSpan.Zero && wall < lifetime;
    }

    private sealed class Lease(string id, Binding binding, Window start)
    {
        public string Id { get; } = id;
        public Binding Binding { get; } = binding;
        public Window Start = start;
        public ulong Renewals;
        public ulong Outputs;
        public bool Renewing;
    }

    private readonly Dictionary<string, Lease> _leases = new();

    private bool LiveLocked(Lease lease)
    {
        var id = lease.Binding.Session.Value;
        if (!_leases.TryGetValue(id, out var installed) || installed != lease) return false;
        if (!disconnected.IsCancellationRequested && current() && Timely(lease.Start)) return true;
        _leases.Remove(id);
        return false;
    }

    // Called at the writer after consuming the input claim. A later input
    // has its own check but cannot create or extend a running lease.
    private bool AcceptInputLocked(MemberDispatchOffer offer, Binding binding, Window start)
    {
        if (!Timely(start)) return false;
        if (offer.SequenceNumber != 1)
            return _leases.TryGetValue(offer.SessionId, out var lease) &&
                lease.Binding == binding && LiveLocked(lease);

        const int capacity = 256;
        if (_leases.Count >= capacity)
            foreach (var stale in _leases.Values.Where(item => !Timely(item.Start)).ToArray())
                _leases.Remove(stale.Binding.Session.Value);
        return _leases.Count < capacity &&
            _leases.TryAdd(offer.SessionId, new Lease(offer.OfferId, binding, start));
    }

    private async Task<Func<bool>?> ReadAuthorityAsync(Binding binding, CancellationToken ct)
    {
        try
        {
            var valid = await registration.Authority.CheckPublisherDispatchAsync(binding.Session,
                binding.Connection, registration.Space, binding.Server, publisher, binding.Profile,
                binding.Digest, ct).WaitAsync(ct);
            if (valid is null || !await registration.Session(binding.Session.Value)
                .HasPublisherClaimAsync(binding.Connection, publisher, epoch).WaitAsync(ct))
                return null;
            // The local stream can still exist after a reconnect to another silo.
            return await registration.IsCurrent().WaitAsync(ct) ? valid : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Publisher authority unavailable errorType={Type}", ex.GetType().Name);
            return null;
        }
    }

    internal async Task<bool> RenewAsync(MemberLeaseCheck check, CancellationToken ct)
    {
        var start = Now();
        if (!Canonical(check.Challenge) || check.SequenceNumber == 0) return false;
        Lease lease;
        lock (_gate)
        {
            if (!_leases.TryGetValue(check.SessionId, out var found) || found.Id != check.LeaseId ||
                found.Renewing || check.SequenceNumber != found.Renewals + 1 || !LiveLocked(found))
                return false;
            lease = found;
            lease.Renewing = true;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(disconnected, ct);
        budget.CancelAfter(MemberDispatchProtocol.Lifetime);
        var allowed = false;
        try
        {
            allowed = await writer.RenewAsync(check, Current, Authorize, budget.Token);
            return allowed;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            logger.LogWarning("Publisher renewal stopped errorType={Type}", ex.GetType().Name);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                lease.Renewing = false;
                if (!allowed && _leases.GetValueOrDefault(check.SessionId) == lease)
                    _leases.Remove(check.SessionId);
            }
        }

        bool Current() => !budget.IsCancellationRequested && current();

        async Task<Func<bool>?> Authorize(CancellationToken timeout)
        {
            var valid = await ReadAuthorityAsync(lease.Binding, timeout);
            if (valid is null) return null;
            return () =>
            {
                lock (_gate)
                {
                    if (!Current() || !valid() || !LiveLocked(lease) || !Timely(start)) return false;
                    lease.Start = start;
                    lease.Renewals = check.SequenceNumber;
                    return true;
                }
            };
        }
    }

    // Reserve the output sequence before accounting. Read authority after
    // waiting for the consumer writer, or immediately before remote publish.
    internal Func<CancellationToken, Task<bool>>? PrepareOutput(SessionRouteInfo route,
        string leaseId, RelayFrame frame)
    {
        if (frame is not { Direction: "server_to_client", Enc: 0, Meta: null, McpServerId: "",
                SourceNodeId: "", TargetNodeId: "" } || frame.Ciphertext.IsEmpty || frame.SequenceNumber == 0 ||
            route.IsHttpCloud || route.SpaceId != registration.Space || route.Publisher != publisher)
            return null;
        Lease lease;
        lock (_gate)
        {
            if (!_leases.TryGetValue(frame.SessionId, out var found) || found.Id != leaseId ||
                found.Binding.Connection != route.AgentConnectionId || found.Binding.Server != route.McpServerId ||
                frame.SequenceNumber != found.Outputs + 1 || !LiveLocked(found))
                return null;
            lease = found;
            lease.Outputs = frame.SequenceNumber;
        }
        return Authorize;

        async Task<bool> Authorize(CancellationToken ct)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(disconnected, ct);
            budget.CancelAfter(MemberDispatchProtocol.Lifetime);
            try
            {
                var valid = await ReadAuthorityAsync(lease.Binding, budget.Token);
                lock (_gate)
                    if (!budget.IsCancellationRequested && valid?.Invoke() == true && LiveLocked(lease))
                        return true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.LogWarning("Publisher output stopped errorType={Type}", ex.GetType().Name);
            }
            lock (_gate)
                if (_leases.GetValueOrDefault(frame.SessionId) == lease) _leases.Remove(frame.SessionId);
            return false;
        }
    }
}
