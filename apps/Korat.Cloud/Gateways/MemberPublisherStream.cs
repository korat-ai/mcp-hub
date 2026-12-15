using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

internal sealed record MemberPublisherRegistration(SpaceId Space, IMemberPublisherAuthority Authority,
    Func<string, IPublisherSessionGrain> Session, Func<Task<bool>> IsCurrent);

// No pending item or decision survives a stream replacement.
internal sealed class MemberPublisherStream(NodeId publisher, Guid epoch, PublisherWriter writer,
    MemberPublisherRegistration registration, Func<bool> current, CancellationToken disconnected,
    ILogger logger)
{
    private sealed class Pending(MemberDispatchOffer offer)
    {
        public MemberDispatchOffer Offer { get; } = offer;
        public TaskCompletionSource<MemberDispatchCheck> Reply { get; } =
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
                pending.Reply.TrySetResult(check);
    }

    internal void Cancel(string? session = null)
    {
        lock (_gate)
            foreach (var (id, pending) in _pending)
                if (session is null || id == session) pending.Stop.Cancel();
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
        bool Live() => !token.IsCancellationRequested && current();
        try
        {
            // Consume before sending even an offer. A lost answer cannot
            // trigger a second attempt on another stream or gateway.
            if (!Live() || !await registration.IsCurrent().WaitAsync(token) ||
                !await registration.Session(offer.SessionId)
                .ClaimPublisherFrameAsync(connection, publisher, epoch, offer.SequenceNumber).WaitAsync(token) ||
                !await writer.WriteWhenAsync(new() { MemberDispatchOffer = offer }, Live, token))
                return false;
            var check = await pending.Reply.Task.WaitAsync(token);
            var decision = new MemberDispatchDecision { Offer = offer, Challenge = check.Challenge };
            return await writer.DecideAsync(decision, frame.Ciphertext, Live, Authorize, token);

            async Task<Func<bool>?> Authorize(CancellationToken timeout)
            {
                try
                {
                    var valid = await registration.Authority.CheckPublisherDispatchAsync(new(offer.SessionId), connection,
                        registration.Space, new(offer.McpServerId), publisher, Guid.ParseExact(check.ProfileId, "N"),
                        check.DefinitionDigest, timeout).WaitAsync(timeout);
                    // The local stream can still exist after a reconnect to another silo.
                    return valid is not null && await registration.IsCurrent().WaitAsync(timeout) ? valid : null;
                }
                catch (Exception ex) when (!timeout.IsCancellationRequested)
                {
                    logger.LogWarning("Publisher authority unavailable errorType={Type}", ex.GetType().Name);
                    return null;
                }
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
            lock (_gate) _pending.Remove(offer.SessionId);
            pending.Stop.Dispose();
        }
    }
}
