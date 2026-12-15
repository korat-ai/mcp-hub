using Google.Protobuf;
using Grpc.Core;
using Korat.Relay.V1;

namespace Korat.Cloud.Gateways;

// One physical write lock for offers, decisions, heartbeats and ordinary replies.
internal sealed class PublisherWriter(IServerStreamWriter<GatewayToNodeMessage> inner)
    : IServerStreamWriter<GatewayToNodeMessage>
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public WriteOptions? WriteOptions { get => inner.WriteOptions; set => inner.WriteOptions = value; }

    public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);

    public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await inner.WriteAsync(message, ct); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> WriteWhenAsync(GatewayToNodeMessage message, Func<bool> current, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!current()) return false;
            // Cancelling a single member wait must not cancel the gRPC call.
            await inner.WriteAsync(message);
            return true;
        }
        finally { _gate.Release(); }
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
                await inner.WriteAsync(reply(true));
                return true;
            }
            finally { _gate.Release(); }
        }

        await WriteWhenAsync(reply(false), current, ct);
        return false;
    }
}
