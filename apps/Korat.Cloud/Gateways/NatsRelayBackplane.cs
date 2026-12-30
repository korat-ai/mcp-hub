using Google.Protobuf;
using Korat.Domain;
using Korat.Relay.V1;
using NATS.Client.Core;
using System.Runtime.ExceptionServices;

namespace Korat.Cloud.Gateways;

internal interface IObservedSubscription
{
    bool Listening { get; }
    ValueTask DisposeObservedAsync();
}

/// <summary>
/// 009-nats-relay-backplane: Core NATS implementation of <see cref="IRelayBackplane"/>.
/// Ephemeral, at-most-once — same delivery model as the in-process relay (a lost frame
/// surfaces as a session error; nothing is persisted/replayed). One background subscribe
/// loop per locally-connected node.
///
/// 022: adds connection-keyed methods (SubscribeConnectionAsync / PublishToConnectionAsync)
/// for the AGENT data plane. Uses a distinct NATS subject prefix (korat.relay.conn.) so
/// connection subjects can never alias node subjects regardless of encoded id values.
/// </summary>
public sealed partial class NatsRelayBackplane(INatsConnection nats, ILogger<NatsRelayBackplane> logger)
    : IRelayBackplane, IMemberBackplane, IPublisherAnnouncements
{
    // Zero is an invalid Protobuf tag. Older readers reject the entire envelope.
    private const byte TransferMarker = 0;
    private const byte TransferVersion = 1;
    private const int TransferAttemptOffset = 2;
    private const int TransferAttemptLength = 16;
    private const int TransferPayloadOffset = TransferAttemptOffset + TransferAttemptLength;

    public async Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var inbox = message.MemberForward is null ? NatsSubjects.Frame(target) : NatsSubjects.MemberFrame(target);
            await nats.PublishAsync(inbox, message.ToByteArray(), cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("NATS publish failed targetNode={NodeId} bytes={Bytes} brokerLimit={BrokerLimit} errorType={ErrorType}",
                target.Value, message.CalculateSize(), nats.ServerInfo?.MaxPayload, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Returns once the server knows the subscription. SubscribeCoreAsync only sends the SUB; the
    /// server answers commands of a connection in order, so the reply to a PING sent after it
    /// confirms it. Core NATS silently drops a frame published to a subject nobody listens to, and
    /// a peer may publish as soon as the node or connection is registered.
    /// </summary>
    private async Task<INatsSub<byte[]>> SubscribeConfirmedAsync(string subject, CancellationToken ct)
    {
        var sub = await nats.SubscribeCoreAsync<byte[]>(subject, cancellationToken: ct);
        try
        {
            await nats.PingAsync(ct);
            return sub;
        }
        catch
        {
            await sub.DisposeAsync();
            throw;
        }
    }

    Task<bool> IPublisherAnnouncements.AnnouncePublisherAsync(NodeId publisher, PublisherOrder stream, CancellationToken ct) =>
        PublishToNodeAsync(publisher, PublisherAnnouncement.Create(stream), ct);

    Task<bool> IPublisherAnnouncements.AskForSessionAsync(NodeId publisher, SessionId session, CancellationToken ct) =>
        PublishToNodeAsync(publisher, PublisherAnnouncement.Unserved(session), ct);

    async Task<IAsyncDisposable> IMemberBackplane.SubscribeMemberAsync(NodeId publisher,
        Func<MemberForward, CancellationToken, Task> receive, CancellationToken ct)
    {
        var sub = await SubscribeConfirmedAsync(NatsSubjects.MemberFrame(publisher), ct);
        var subscription = new NodeSubscription(sub, publisher.Value,
            (message, token) => message.MemberForward is { } work ? receive(work, token) : Task.CompletedTask, logger);
        subscription.Start();
        return subscription;
    }

    public async Task<IAsyncDisposable> SubscribeNodeAsync(
        NodeId nodeId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
    {
        var sub = await SubscribeConfirmedAsync(NatsSubjects.Frame(nodeId), cancellationToken);
        var subscription = new NodeSubscription(sub, nodeId.Value, onMessage, logger);
        subscription.Start();
        return subscription;
    }

    // 022: connection-keyed methods — mirror the node-keyed ones exactly.
    // Subject prefix is korat.relay.conn. + base64url(connectionId.Value), distinct
    // from korat.relay.frame. so subjects can never collide (LOCKED #6).

    public async Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await nats.PublishAsync(NatsSubjects.Conn(target), message.ToByteArray(), cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("NATS publish failed targetConn={ConnectionId} bytes={Bytes} brokerLimit={BrokerLimit} errorType={ErrorType}",
                target.Value, message.CalculateSize(), nats.ServerInfo?.MaxPayload, ex.GetType().Name);
            return false;
        }
    }

    public async Task<IAsyncDisposable> SubscribeConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
    {
        var sub = await SubscribeConfirmedAsync(NatsSubjects.Conn(connectionId), cancellationToken);
        var subscription = new NodeSubscription(sub, connectionId.Value, onMessage, logger);
        subscription.Start();
        return subscription;
    }

    internal async Task<bool> PublishTransferAsync(
        ConnectionId target, GatewayToNodeMessage message, Guid attempt, CancellationToken cancellationToken)
    {
        if (message.Frame is null || attempt == Guid.Empty)
            return false;

        try
        {
            var data = new byte[TransferPayloadOffset + message.CalculateSize()];
            data[0] = TransferMarker;
            data[1] = TransferVersion;
            attempt.TryWriteBytes(data.AsSpan(TransferAttemptOffset, TransferAttemptLength), bigEndian: true, out _);
            message.WriteTo(data.AsSpan(TransferPayloadOffset));
            await nats.PublishAsync(NatsSubjects.Conn(target), data, cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("NATS transfer publish failed errorType={ErrorType}", ex.GetType().Name);
            return false;
        }
    }

    internal Task<IAsyncDisposable> SubscribeObservedConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken) =>
        SubscribeObservedConnectionAsync(connectionId, (message, _, token) => onMessage(message, token),
            readTransfers: false, cancellationToken);

    internal Task<IAsyncDisposable> SubscribeTransferAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, Guid?, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken,
        Func<Guid, string, CancellationToken, Task>? onWithheld = null) =>
        SubscribeObservedConnectionAsync(connectionId, onMessage, readTransfers: true, cancellationToken, onWithheld);

    private async Task<IAsyncDisposable> SubscribeObservedConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, Guid?, CancellationToken, Task> onMessage,
        bool readTransfers,
        CancellationToken cancellationToken,
        Func<Guid, string, CancellationToken, Task>? onWithheld = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(nats.Opts.CommandTimeout);
        INatsSub<byte[]> sub;
        // NATS retains the SUB token for the subscription's lifetime and starts UNSUB
        // without awaiting it on cancellation. Detach that token before waiting for PONG.
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(budget.Token))
            sub = await nats.SubscribeCoreAsync<byte[]>(NatsSubjects.Conn(connectionId), cancellationToken: setup.Token);

        var subscription = new NodeSubscription(sub, key: null, onMessage, logger, readTransfers, onWithheld,
            nats.Opts.SubPendingChannelCapacity);
        await ConfirmInboxAsync(nats, sub, budget.Token, subscription.DisposeObservedAsync);
        subscription.Start();
        return subscription;
    }

    // As in SubscribeConfirmedAsync, the broker must process SUB before a peer can send.
    // A tracked receiver also owes its caller observed cleanup if confirmation fails.
    private static async Task ConfirmInboxAsync(INatsConnection connection, INatsSub<byte[]> sub,
        CancellationToken token, Func<ValueTask> discard)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            await connection.PingAsync(token);
            token.ThrowIfCancellationRequested();
            if (!InboxOpen(sub))
                throw new InvalidOperationException("The NATS inbox ended during registration.");
        }
        catch
        {
            await discard();
            throw;
        }
    }

    private static bool InboxOpen(INatsSub<byte[]> sub) =>
        !sub.Msgs.Completion.IsCompleted && sub is not NatsSubBase { EndReason: not NatsSubEndReason.None };

    // ── 029: inference data plane ─────────────────────────────────────────────────────────────────

    // Wire encoding: 1-byte type tag (0x00 = Chunk, 0x01 = End) followed by the protobuf bytes
    // of InferenceChunk or InferenceEnd respectively. Simple, zero-copy-friendly.

    // Shared message-loop for both node and connection subscriptions — the only difference
    // is the NATS subject (already embedded in the INatsSub) and the log key string.
    private sealed class NodeSubscription : IAsyncDisposable, IObservedSubscription
    {
        private readonly INatsSub<byte[]> _sub;
        private readonly string? _key; // Omitted from logs for employee receivers.
        private readonly Func<GatewayToNodeMessage, Guid?, CancellationToken, Task> _onMessage;
        private readonly ILogger _logger;
        private readonly bool _readTransfers;
        private readonly Func<Guid, string, CancellationToken, Task>? _onWithheld;
        private readonly int _capacity;
        private List<(Guid Attempt, string Session)>? _dequeued;
        private readonly CancellationTokenSource _cts = new();
        private Task<Exception?>? _loop;

        public NodeSubscription(
            INatsSub<byte[]> sub,
            string? key,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
            ILogger logger)
            : this(sub, key, (message, _, token) => onMessage(message, token), logger, readTransfers: false)
        {
        }

        public NodeSubscription(
            INatsSub<byte[]> sub,
            string? key,
            Func<GatewayToNodeMessage, Guid?, CancellationToken, Task> onMessage,
            ILogger logger,
            bool readTransfers,
            Func<Guid, string, CancellationToken, Task>? onWithheld = null,
            int capacity = 0)
        {
            _sub = sub;
            _key = key;
            _onMessage = onMessage;
            _logger = logger;
            _readTransfers = readTransfers;
            _onWithheld = onWithheld;
            _capacity = capacity;
        }

        public bool Listening => _loop is { IsCompleted: false } && !_cts.IsCancellationRequested && InboxOpen(_sub);

        public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

        private async Task<Exception?> RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                var stopping = 0;
                await foreach (var msg in _sub.Msgs.ReadAllAsync(cancellationToken))
                {
                    var envelope = TryParseEnvelope(msg.Data, out var attempt);
                    // ReadAllAsync may yield ready items after cancellation. Preserve
                    // only identities, up to one inbox even if a producer keeps sending.
                    if (_readTransfers && cancellationToken.IsCancellationRequested)
                    {
                        if (_onWithheld is not null && TransferIdentity(envelope, attempt) is { } identity)
                            (_dequeued ??= []).Add(identity);
                        if (++stopping >= _capacity) return null;
                        continue;
                    }
                    if (envelope is null)
                        continue;

                    try
                    {
                        await _onMessage(envelope, attempt, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("NATS inbound delivery failed key={Key} errorType={ErrorType}", _key, ex.GetType().Name);
                    }
                }
                // The adapter cancels the reader before disposing the subscription.
                // Reaching EOF on its own means that something else closed the inbox.
                return new InvalidOperationException("The NATS message channel closed before unsubscribe.");
            }
            catch (OperationCanceledException ex)
            {
                return cancellationToken.IsCancellationRequested && ex.CancellationToken == cancellationToken
                    ? null
                    : ex;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("NATS subscribe loop ended key={Key} errorType={ErrorType}", _key, ex.GetType().Name);
                return ex;
            }
        }

        private static (Guid Attempt, string Session)? TransferIdentity(GatewayToNodeMessage? envelope, Guid? attempt) =>
            attempt is { } id && envelope?.Frame is { } frame && frame.SessionId.Length <= 32 &&
                !string.IsNullOrWhiteSpace(frame.SessionId)
                ? (id, frame.SessionId) : null;

        private GatewayToNodeMessage? TryParseEnvelope(byte[]? data, out Guid? attempt)
        {
            attempt = null;
            if (data is not { Length: > 0 }) return null;
            try { return ParseEnvelope(data, out attempt); }
            catch (Exception ex)
            {
                _logger.LogWarning("NATS frame parse failed key={Key} errorType={ErrorType}", _key, ex.GetType().Name);
                return null;
            }
        }

        private GatewayToNodeMessage? ParseEnvelope(byte[] data, out Guid? attempt)
        {
            attempt = null;
            if (data[0] != TransferMarker)
                return GatewayToNodeMessage.Parser.ParseFrom(data);

            if (!_readTransfers || data.Length <= TransferPayloadOffset || data[1] != TransferVersion)
                return null;

            var transferAttempt = new Guid(data.AsSpan(TransferAttemptOffset, TransferAttemptLength), bigEndian: true);
            if (transferAttempt == Guid.Empty)
                return null;

            var envelope = GatewayToNodeMessage.Parser.ParseFrom(data.AsSpan(TransferPayloadOffset));
            if (envelope.Frame is null)
                return null;

            attempt = transferAttempt;
            return envelope;
        }

        public ValueTask DisposeAsync() => DisposeAsync(observeFailures: false);

        public ValueTask DisposeObservedAsync() => DisposeAsync(observeFailures: true);

        private async ValueTask DisposeAsync(bool observeFailures)
        {
            Exception? cancellationFailure = null;
            Exception? loopFailure = null;
            Exception? unsubscribeFailure = null;
            try
            {
                try { await _cts.CancelAsync(); }
                catch (Exception ex) { cancellationFailure = ex; }

                try
                {
                    if (_loop is not null)
                    {
                        loopFailure = await _loop;
                        // Cancellation may have won over a premature EOF hidden by queued frames.
                        if (_readTransfers && loopFailure is null && _sub.Msgs.Completion.IsCompletedSuccessfully)
                            loopFailure = new InvalidOperationException("The NATS message channel closed before unsubscribe.");
                    }
                }
                catch (Exception ex) { loopFailure = ex; }

                try
                {
                    await _sub.DisposeAsync();
                    if (observeFailures) await ObserveChannelCompletionAsync();
                }
                catch (Exception ex) { unsubscribeFailure = ex; }
            }
            finally
            {
                _cts.Dispose();
            }

            var failure = cancellationFailure ?? (observeFailures ? unsubscribeFailure ?? loopFailure : null);
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        }

        private async ValueTask ObserveChannelCompletionAsync()
        {
            // Only a started transfer inbox may attest to messages it actually read.
            // One budget covers both the dequeued identities and the buffered tail.
            var messages = _sub.Msgs;
            if (_loop is not null && _onWithheld is not null)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                if (_dequeued is not null)
                {
                    foreach (var identity in _dequeued)
                    {
                        if (budget.IsCancellationRequested) break;
                        await ReportWithheldAsync(identity, budget.Token);
                    }
                    _dequeued = null;
                }
                while (!budget.IsCancellationRequested && messages.TryRead(out var msg))
                {
                    if (msg.Data is not [TransferMarker, ..]) continue;
                    var envelope = TryParseEnvelope(msg.Data, out var attempt);
                    if (TransferIdentity(envelope, attempt) is { } identity)
                        await ReportWithheldAsync(identity, budget.Token);
                }
            }

            // Even an exhausted budget must not mask a buffered channel failure.
            while (messages.TryRead(out _)) { }
            if (!messages.Completion.IsCompleted)
                throw new InvalidOperationException("The NATS message channel remained open after unsubscribe.");
            await messages.Completion;

            if (_sub is NatsSubBase { EndReason: not NatsSubEndReason.None })
                throw new InvalidOperationException("The NATS subscription ended before unsubscribe.");
        }

        private async Task ReportWithheldAsync((Guid Attempt, string Session) identity, CancellationToken ct)
        {
            try { await ReportAsync().WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogWarning("NATS transfer confirmation deadline elapsed");
            }

            async Task ReportAsync()
            {
                // Observe late faults too if storage outlives the wait. This
                // callback can only record receipts, never invoke the writer.
                try { await _onWithheld!(identity.Attempt, identity.Session, ct); }
                catch (Exception ex)
                {
                    _logger.LogWarning("NATS transfer withholding unconfirmed errorType={ErrorType}", ex.GetType().Name);
                }
            }
        }
    }
}
