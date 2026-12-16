using Google.Protobuf;
using Korat.Domain;
using Korat.Relay.V1;
using NATS.Client.Core;
using System.Runtime.ExceptionServices;

namespace Korat.Cloud.Gateways;

internal interface IObservedSubscription
{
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
public sealed class NatsRelayBackplane(INatsConnection nats, ILogger<NatsRelayBackplane> logger)
    : IRelayBackplane, IMemberBackplane
{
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
            logger.LogWarning("NATS publish failed targetNode={NodeId} errorType={ErrorType}", target.Value, ex.GetType().Name);
            return false;
        }
    }

    async Task<IAsyncDisposable> IMemberBackplane.SubscribeMemberAsync(NodeId publisher,
        Func<MemberForward, CancellationToken, Task> receive, CancellationToken ct)
    {
        var sub = await nats.SubscribeCoreAsync<byte[]>(NatsSubjects.MemberFrame(publisher), cancellationToken: ct);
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
        // Establish the subscription synchronously (SubscribeCoreAsync returns only after the
        // SUB is registered on the server) BEFORE returning — so a peer publishing immediately
        // after the node registers does not race ahead of the subscription. Core NATS is
        // at-most-once: a frame published to a not-yet-established subject is silently dropped.
        var sub = await nats.SubscribeCoreAsync<byte[]>(NatsSubjects.Frame(nodeId), cancellationToken: cancellationToken);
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
            logger.LogWarning("NATS publish failed targetConn={ConnectionId} errorType={ErrorType}", target.Value, ex.GetType().Name);
            return false;
        }
    }

    public async Task<IAsyncDisposable> SubscribeConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
    {
        // Same at-most-once guarantee as SubscribeNodeAsync: SUB is registered on the server
        // before returning, so the inbox is live before the first RequestSession (LOCKED #6).
        var sub = await nats.SubscribeCoreAsync<byte[]>(NatsSubjects.Conn(connectionId), cancellationToken: cancellationToken);
        var subscription = new NodeSubscription(sub, connectionId.Value, onMessage, logger);
        subscription.Start();
        return subscription;
    }

    internal async Task<IAsyncDisposable> SubscribeObservedConnectionAsync(
        ConnectionId connectionId,
        Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(nats.Opts.CommandTimeout);
        CancellationToken setupToken;
        INatsSub<byte[]> sub;
        // NATS retains the SUB token for the subscription's lifetime and starts UNSUB
        // without awaiting it when that token is canceled. Forward request cancellation
        // only during setup so that an installed inbox has one awaited shutdown path.
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            setupToken = setup.Token;
            sub = await nats.SubscribeCoreAsync<byte[]>(NatsSubjects.Conn(connectionId), cancellationToken: setupToken);
        }

        var subscription = new NodeSubscription(sub, key: null, onMessage, logger);
        if (setupToken.IsCancellationRequested)
        {
            await subscription.DisposeObservedAsync();
            setupToken.ThrowIfCancellationRequested();
        }
        subscription.Start();
        return subscription;
    }

    // ── 029: inference data plane ─────────────────────────────────────────────────────────────────

    // Wire encoding: 1-byte type tag (0x00 = Chunk, 0x01 = End) followed by the protobuf bytes
    // of InferenceChunk or InferenceEnd respectively. Simple, zero-copy-friendly.

    // Shared message-loop for both node and connection subscriptions — the only difference
    // is the NATS subject (already embedded in the INatsSub) and the log key string.
    private sealed class NodeSubscription : IAsyncDisposable, IObservedSubscription
    {
        private readonly INatsSub<byte[]> _sub;
        private readonly string? _key; // Omitted from logs for employee receivers.
        private readonly Func<GatewayToNodeMessage, CancellationToken, Task> _onMessage;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts = new();
        private Task<Exception?>? _loop;

        public NodeSubscription(
            INatsSub<byte[]> sub,
            string? key,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
            ILogger logger)
        {
            _sub = sub;
            _key = key;
            _onMessage = onMessage;
            _logger = logger;
        }

        public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

        private async Task<Exception?> RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var msg in _sub.Msgs.ReadAllAsync(cancellationToken))
                {
                    if (msg.Data is not { Length: > 0 } data)
                        continue;

                    GatewayToNodeMessage envelope;
                    try
                    {
                        envelope = GatewayToNodeMessage.Parser.ParseFrom(data);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("NATS frame parse failed key={Key} errorType={ErrorType}", _key, ex.GetType().Name);
                        continue;
                    }

                    try
                    {
                        await _onMessage(envelope, cancellationToken);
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

                try { if (_loop is not null) loopFailure = await _loop; }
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
            // Cancellation can win over a channel fault. Unsubscribe closes the writer,
            // and discarding frames left after admission closed lets Completion settle.
            var messages = _sub.Msgs;
            while (messages.TryRead(out _)) { }
            if (!messages.Completion.IsCompleted)
                throw new InvalidOperationException("The NATS message channel remained open after unsubscribe.");
            await messages.Completion;

            if (_sub is NatsSubBase { EndReason: not NatsSubEndReason.None })
                throw new InvalidOperationException("The NATS subscription ended before unsubscribe.");
        }
    }
}
