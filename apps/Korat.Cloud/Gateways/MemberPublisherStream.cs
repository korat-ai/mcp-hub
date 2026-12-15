using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

internal sealed record MemberPublisherRegistration(SpaceId Space, IMemberPublisherAuthority Authority,
    IMemberPublisherStopStore Stops, Func<string, IPublisherSessionGrain> Session, Func<Task<bool>> IsCurrent,
    TimeProvider? Clock = null);

// No pending item or decision survives a stream replacement.
internal sealed partial class MemberPublisherStream(NodeId publisher, Guid epoch, PublisherWriter writer,
    MemberPublisherRegistration registration, Func<bool> current, CancellationToken disconnected,
    ILogger logger)
{
    private sealed class Pending(MemberDispatchOffer offer)
    {
        public MemberDispatchOffer Offer { get; } = offer;
        public TaskCompletionSource<(MemberDispatchCheck Check, Window Start)> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Stop { get; } = new();
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Pending> _pending = new();

    internal void Answer(MemberDispatchCheck check)
    {
        if (check.Offer is not { } offer || !Canonical(check.Challenge) ||
            !Canonical(check.ProfileId) || check.DefinitionDigest.Length != McpServerDefinition.DigestHexLength)
            return;
        lock (_gate)
            if (_pending.TryGetValue(offer.SessionId, out var pending) && pending.Offer.Equals(offer))
                pending.Reply.TrySetResult((check, Now()));
    }

    internal void Cancel(string? session = null)
    {
        lock (_gate)
        {
            if (session is null) _leases.Clear();
            else _leases.Remove(session);
            foreach (var (id, pending) in _pending)
                if (session is null || id == session) _ = pending.Stop.CancelAsync();
        }
    }

    private static bool Canonical(string value) =>
        Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;

    internal async Task<bool> DispatchAsync(MemberForward work, CancellationToken ct)
    {
        if (work.SpaceId != registration.Space.Value || work.PublisherNodeId != publisher.Value ||
            !work.AgentConnectionId.StartsWith(ConnectionId.AggregatorPrefix, StringComparison.Ordinal) ||
            work.Frame is not { Enc: 0, Meta: null, Direction: "client_to_server" } frame ||
            frame.SequenceNumber == 0 || !Canonical(frame.SessionId) || !Canonical(frame.McpServerId) ||
            frame.Ciphertext.Length == 0 || frame.Ciphertext.Length > Domain.Entities.PayloadLimitPolicy.DefaultPerMessageBytes)
            return false;

        var offer = new MemberDispatchOffer
        {
            OfferId = Guid.NewGuid().ToString("N"), SessionId = frame.SessionId,
            McpServerId = frame.McpServerId, SequenceNumber = frame.SequenceNumber
        };
        var connection = new ConnectionId(work.AgentConnectionId);
        var pending = new Pending(offer);
        lock (_gate)
        {
            if (!current() || _pending.Count >= 128 || !_pending.TryAdd(offer.SessionId, pending))
                return false;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, pending.Stop.Token, disconnected);
        budget.CancelAfter(MemberDispatchProtocol.Lifetime);
        var token = budget.Token;
        bool Live() => !token.IsCancellationRequested && !pending.Stop.IsCancellationRequested && current();
        bool claimed = false, delivered = false;
        try
        {
            // Consume before sending even an offer. A lost answer cannot
            // trigger a second attempt on another stream or gateway.
            if (!Live() || !await registration.IsCurrent().WaitAsync(token) ||
                !await registration.Session(offer.SessionId)
                .ClaimPublisherFrameAsync(connection, publisher, epoch, offer.SequenceNumber).WaitAsync(token))
                return false;
            claimed = true;
            if (!await writer.WriteWhenAsync(new() { MemberDispatchOffer = offer }, Live, token))
                return false;
            var (check, start) = await pending.Reply.Task.WaitAsync(token);
            var binding = new Binding(new(offer.SessionId), connection, new(offer.McpServerId),
                Guid.ParseExact(check.ProfileId, "N"), check.DefinitionDigest);
            var decision = new MemberDispatchDecision { Offer = offer, Challenge = check.Challenge };
            delivered = await writer.DecideAsync(decision, frame.Ciphertext, Live, Authorize, token);
            return delivered;

            async Task<Func<bool>?> Authorize(CancellationToken timeout)
            {
                // The writer can retry this read after contention. Persist one
                // immutable obligation before any first decision can start a
                // child. Check current permission *after* waiting for storage.
                if (offer.SequenceNumber == 1 && !await registration.Stops.ReservePublisherStopAsync(
                    binding.Session, connection, registration.Space, binding.Server, publisher, epoch,
                    Guid.ParseExact(offer.OfferId, "N"), timeout).WaitAsync(timeout))
                    return null;
                var valid = await ReadAuthorityAsync(binding, timeout);
                if (valid is null) return null;
                return () =>
                {
                    lock (_gate)
                        return Live() && valid() && AcceptInputLocked(offer, binding, start);
                };
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            logger.LogWarning("Member dispatch stopped errorType={Type}", ex.GetType().Name);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(offer.SessionId);
                if (claimed && !delivered) _leases.Remove(offer.SessionId);
            }
            pending.Stop.Dispose();
        }
    }
}
