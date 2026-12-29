using Google.Protobuf;
using Grpc.Core;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

/// <summary>
/// One physical write lock for offers, decisions, heartbeats and ordinary replies.
///
/// A peer that stops reading leaves a write waiting for as long as its connection stays up, and
/// whoever relays to it waits too: one stuck agent would stop its publisher's stream, and with it
/// every other session of that publisher. After <paramref name="stallLimit"/> the write fails, the
/// call ends and <paramref name="onStalled"/> tells its handler.
///
/// gRPC ends the whole call when a write is cancelled. So a write is cancelled only to end the call:
/// at the limit, or when it is over for the peer itself (<paramref name="callOver"/>): it lost its
/// access, or the hub stops. A sender can cancel its message until its turn comes. Otherwise an app
/// that leaves would take the peer's other sessions with it.
/// </summary>
internal sealed class PublisherWriter(IServerStreamWriter<GatewayToNodeMessage> inner,
    Action? onStalled = null, TimeSpan? stallLimit = null, CancellationToken callOver = default)
    : IServerStreamWriter<GatewayToNodeMessage>
{
    private static readonly TimeSpan DefaultStallLimit = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _ended = CancellationTokenSource.CreateLinkedTokenSource(callOver);
    public WriteOptions? WriteOptions { get => inner.WriteOptions; set => inner.WriteOptions = value; }

    public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);

    public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await WriteOrFailAsync(message); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> WriteWhenAsync(GatewayToNodeMessage message, Func<bool> current, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!current()) return false;
            await WriteOrFailAsync(message);
            return true;
        }
        finally { _gate.Release(); }
    }

    private async Task WriteOrFailAsync(GatewayToNodeMessage message)
    {
        // A message that did not start must not cut the call: its handler may still say why it ends.
        _ended.Token.ThrowIfCancellationRequested();
        var write = inner.WriteAsync(message, _ended.Token);
        try
        {
            await write.WaitAsync(stallLimit ?? DefaultStallLimit);
        }
        catch (TimeoutException) when (!write.IsCompleted)
        {
            // Ending the stream fails the write that is still waiting; nobody else will observe it.
            _ = write.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            onStalled?.Invoke();
            // The caller still holds its locks here, so what follows must not run on this thread.
            _ = _ended.CancelAsync();
            throw;
        }
    }

    internal Task<bool> DecideAsync(MemberDispatchDecision decision, ByteString payload,
        Func<bool> current, Func<CancellationToken, Task<Func<bool>?>> authorize, CancellationToken ct) =>
        DecideCoreAsync(current, authorize, allowed =>
        {
            decision.Allowed = allowed;
            decision.Payload = allowed ? payload : ByteString.Empty;
            decision.RequestStopReceipt = allowed && decision.Offer?.SequenceNumber == 1;
            return new() { MemberDispatchDecision = decision };
        }, ct);

    internal Task<bool> RenewAsync(MemberLeaseCheck check, Func<bool> current,
        Func<CancellationToken, Task<Func<bool>?>> authorize, CancellationToken ct) =>
        DecideCoreAsync(current, authorize, allowed => new()
        {
            MemberLeaseDecision = new() { Check = check, Allowed = allowed }
        }, ct);

    private async Task<bool> DecideCoreAsync(Func<bool> current,
        Func<CancellationToken, Task<Func<bool>?>> authorize,
        Func<bool, GatewayToNodeMessage> reply, CancellationToken ct)
    {
        // If another message wins the writer during the read, discard the
        // result and repeat once. Never hold a database lock over a send.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await _gate.WaitAsync(ct);
            _gate.Release();
            if (!current()) return false;
            var valid = await authorize(ct);
            if (valid is null) break;
            if (!_gate.Wait(0)) continue;
            try
            {
                if (!current() || !valid()) break;
                await WriteOrFailAsync(reply(true));
                return true;
            }
            finally { _gate.Release(); }
        }

        await WriteWhenAsync(reply(false), current, ct);
        return false;
    }
}
