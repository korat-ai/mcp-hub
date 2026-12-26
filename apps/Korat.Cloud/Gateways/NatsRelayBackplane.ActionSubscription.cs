using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Korat.Domain;
using NATS.Client.Core;

namespace Korat.Cloud.Gateways;

public sealed partial class NatsRelayBackplane
{
    // Capability discovery carries no reply, action, grant, or raw handle. It
    // is neither a delivery acknowledgement nor authorization to publish.
    private sealed record Probe(Guid Nonce, Guid ReceiverId, string SessionId, string ConnectionHash)
    {
        internal static string Hash(string address) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address)));
        public override string ToString() => nameof(Probe);
    }

    internal async Task<bool> CheckReplyReceiverAsync(MemberReplyPacket packet, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var d = packet.Reply.Dispatch;
        var e = d.Evidence;
        if (packet.Reply.IsRefusal || d.ReceiverId == Guid.Empty ||
            !MemberReplyPacket.ValidSession(e.SessionId) || !MemberReplyPacket.ValidConnection(e.ConnectionId))
            return false;
        var request = JsonSerializer.SerializeToUtf8Bytes(
            new Probe(Guid.NewGuid(), d.ReceiverId, e.SessionId, Probe.Hash(e.ConnectionId)));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var response = await nats.RequestAsync<byte[], byte[]>(NatsSubjects.MemberReplyReady(d.ReceiverId),
                request, cancellationToken: budget.Token).AsTask().WaitAsync(budget.Token);
            return !budget.IsCancellationRequested && response.Data is { Length: 32 } receipt &&
                receipt.AsSpan().SequenceEqual(SHA256.HashData(request));
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    internal Func<Task<bool>> PrepareReplyPublication(MemberReplyPacket packet, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = packet.Encode();
        var subject = NatsSubjects.MemberReply(packet.Reply.Dispatch.ReceiverId);
        var used = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException();
            ct.ThrowIfCancellationRequested();
            // Invoke the broker inside the caller's synchronous admission gate.
            // Propagate even synchronous failures. A fault is not a known return.
            return ObserveAsync(nats.PublishAsync(subject, bytes, cancellationToken: ct));
        };

        static async Task<bool> ObserveAsync(ValueTask publication)
        {
            await publication;
            return true;
        }
    }

    internal async Task<IAsyncDisposable> SubscribeRepliesAsync(Guid receiver, ConnectionId connection,
        Func<string, bool> bound, Func<MemberReplyPacket, bool, CancellationToken, Task> receive, CancellationToken ct)
    {
        var inbox = await ReplyInbox.SubscribeAsync(nats, NatsSubjects.MemberReply(receiver),
            (message, closing, token) => MemberReplyPacket.TryDecode(message.Data, receiver) is { } packet &&
                packet.Reply.Dispatch.Evidence.ConnectionId == connection.Value
                    ? receive(packet, closing, token) : Task.CompletedTask, drain: true, ct);
        try
        {
            var connectionHash = Probe.Hash(connection.Value);
            var readiness = await ReplyInbox.SubscribeAsync(nats, NatsSubjects.MemberReplyReady(receiver),
                RespondAsync, drain: false, ct);
            return new ReplySubscriptions(inbox, readiness);

            async Task RespondAsync(NatsMsg<byte[]> message, bool closing, CancellationToken token)
            {
                if (closing || message.Data is not { Length: > 0 and <= 512 } data ||
                    string.IsNullOrEmpty(message.ReplyTo)) return;
                Probe? probe;
                try { probe = JsonSerializer.Deserialize<Probe>(data); }
                catch (JsonException) { return; }
                if (probe is null || probe.Nonce == Guid.Empty || probe.ReceiverId != receiver ||
                    probe.ConnectionHash != connectionHash || !MemberReplyPacket.ValidSession(probe.SessionId) ||
                    !data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(probe)) ||
                    !inbox.Listening || !bound(probe.SessionId)) return;
                var receipt = SHA256.HashData(data);
                try { await message.ReplyAsync(receipt, cancellationToken: token); }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    // A failed readiness response says nothing about the lifetime
                    // of the subscription. Keep serving fresh probes.
                    logger.LogWarning("NATS readiness response failed errorType={ErrorType}", ex.GetType().Name);
                }
            }
        }
        catch
        {
            await inbox.DisposeAsync();
            throw;
        }
    }

    private sealed class ReplySubscriptions(ReplyInbox inbox, ReplyInbox readiness) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            new(Task.WhenAll(inbox.DisposeAsync().AsTask(), readiness.DisposeAsync().AsTask()));
    }

    private sealed class ReplyInbox(INatsSub<byte[]> sub,
        Func<NatsMsg<byte[]>, bool, CancellationToken, Task> handle, bool drain) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private Task? _reader;

        internal bool Listening => _reader is { IsCompleted: false } && !_stop.IsCancellationRequested &&
            !sub.Msgs.Completion.IsCompleted && sub is not NatsSubBase { EndReason: not NatsSubEndReason.None };

        internal static async Task<ReplyInbox> SubscribeAsync(INatsConnection connection, string subject,
            Func<NatsMsg<byte[]>, bool, CancellationToken, Task> handle, bool drain, CancellationToken ct)
        {
            // NATS retains the SUB token. Disconnect it from the registering
            // caller before installing a reader with its own observed teardown.
            INatsSub<byte[]> sub;
            CancellationToken token;
            using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                setup.CancelAfter(connection.Opts.CommandTimeout);
                token = setup.Token;
                sub = await connection.SubscribeCoreAsync<byte[]>(subject,
                    // Keep accepted messages in the bounded tail without blocking
                    // the connection's shared reader when another message arrives.
                    opts: new NatsSubOpts { ChannelOpts = new() { Capacity = 16, FullMode = BoundedChannelFullMode.DropWrite } },
                    cancellationToken: token);
            }
            var inbox = new ReplyInbox(sub, handle, drain);
            if (token.IsCancellationRequested)
            {
                await inbox.DisposeAsync();
                token.ThrowIfCancellationRequested();
            }
            inbox._reader = Task.Run(inbox.ReadAsync);
            return inbox;
        }

        private async Task ReadAsync()
        {
            var token = _stop.Token;
            try
            {
                // One dequeue per cancellation check. Leave the buffered tail
                // in the bounded channel until UNSUB succeeds.
                while (!token.IsCancellationRequested)
                {
                    if (!await sub.Msgs.WaitToReadAsync(token))
                        throw new InvalidOperationException("Reply subscription ended early.");
                    if (!token.IsCancellationRequested && sub.Msgs.TryRead(out var message))
                        await handle(message, false, token);
                }
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested && ex.CancellationToken == token) { }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                try
                {
                    await Task.WhenAll(_stop.CancelAsync(), _reader ?? Task.CompletedTask);
                    if (_reader is not null && sub.Msgs.Completion.IsCompleted)
                        throw new InvalidOperationException("Reply subscription ended early.");
                }
                finally
                {
                    await sub.DisposeAsync();
                }

                // The original registration owns the tail. Never run another
                // writer during shutdown or infer a receipt for unseen bytes.
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (sub.Msgs.TryRead(out var message))
                {
                    if (!drain || _reader is null || budget.IsCancellationRequested) continue;
                    try { await handle(message, true, budget.Token).WaitAsync(budget.Token); }
                    catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
                }
                if (!sub.Msgs.Completion.IsCompleted || sub is NatsSubBase { EndReason: not NatsSubEndReason.None })
                    throw new InvalidOperationException("Reply unsubscribe unconfirmed.");
                await sub.Msgs.Completion;
            }
            finally { _stop.Dispose(); }
        }
    }
}
