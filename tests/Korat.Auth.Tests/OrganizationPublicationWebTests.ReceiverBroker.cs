using Grpc.Core;
using Korat.Cloud;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Relay.V1;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableFact]
    public Task ReceiverBrokerRestartWaitsForTheOriginalWriteAcrossRoutingTables() =>
        Broker.WithBrokerAsync(url => WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var opts = NatsUrl.ToOpts(url, "receiver-source") with
            {
                RetryOnInitialConnect = false,
                MaxReconnectRetry = 0
            };
            await using var senderConnection = new NatsConnection(opts);
            await using var firstConnection = new NatsConnection(opts with { Name = "receiver-first" });
            await using var secondConnection = new NatsConnection(opts with { Name = "receiver-second" });
            await using var sender = Broker.NewTable(senderConnection, new MemberTransferStore(opening.Databases));
            await using var first = Broker.NewTable(firstConnection, new MemberTransferStore(opening.ReceiverDatabases));
            await using var second = Broker.NewTable(secondConnection);
            var handle = MintIntentHandle();
            var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
            var originalSession = SessionId.New();
            var owner = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await owner.StartAsync(ct));
            var held = new HeldReceiverWriter(ct);
            var original = first.BeginMemberStreamRegistration(address, held, ct, owner);
            await original.Registered.WaitAsync(ct);
            Assert.True(await opening.BackendAsync(handle, originalSession, ct));
            await ReceiveAsync(Receiver(opening, originalSession), ReceiverRequest(opening, handle, originalSession));
            Assert.True(original.TryBindBackend(originalSession.Value));
            await firstConnection.PingAsync(ct);

            try
            {
                var oldFrame = TransferFrame(originalSession, 0x17);
                Assert.True(await SendTransferAsync(sender, address, owner, oldFrame, ct));
                Assert.Equal(oldFrame, await held.Began.Task.WaitAsync(ct));
                await opening.Withdraw();
                // Route the stop request to the original table. It can return
                // before the writer and the local subscription loop have exited.
                var stopRequests = 0;
                await RunRestartPassAsync(opening, new RestartTransports(closeHandle: key =>
                {
                    Assert.Equal(handle, key);
                    stopRequests++;
                    original.Close();
                    return Task.FromResult(true);
                }));
                Assert.Equal(1, stopRequests);
                Assert.False(original.IsActive);
                Assert.False(original.Cleanup.IsCompleted);
                Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);

                // Reuse the broker subject deliberately on another connection.
                // No database right to the original receiver travels with it.
                var freshSession = SessionId.New();
                var replacement = new Broker.RecordingWriter();
                var next = await Broker.RegisterAsync(second, address, replacement, freshSession, ct);
                var separate = SpaceMcpConsumerIdentity.SyntheticConnectionId(MintIntentHandle());
                var peerSession = SessionId.New();
                var peer = new Broker.RecordingWriter();
                var independent = await Broker.RegisterAsync(second, separate, peer, peerSession, ct);
                await secondConnection.PingAsync(ct);
                Assert.True(await sender.SendToConnectionAsync(address, oldFrame, ct));
                Assert.True(await sender.SendToConnectionAsync(address, new GatewayToNodeMessage
                {
                    CloseSession = new CloseSession { SessionId = originalSession.Value, Reason = "synthetic-close" }
                }, ct));
                var freshFrame = Broker.Frame(freshSession, 0x21);
                Assert.True(await sender.SendToConnectionAsync(address, freshFrame, ct));
                Assert.Equal(new[] { freshFrame }, await replacement.ReadThroughAsync(freshFrame, ct));
                next.Close();
                await next.Cleanup.WaitAsync(ct);
                Assert.False(original.Cleanup.IsCompleted);
                Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);
                Assert.Equal(1, held.Count);
                await AssertRestartStillPendingAsync(opening);

                held.Release.TrySetResult();
                await original.Cleanup.WaitAsync(ct);
                Assert.Equal(ReceiverHistory.Drained, (await ReceiverSnapshotAsync(opening, ct))[handle]);
                Assert.Equal(1, held.Count);
                var otherFrame = Broker.Frame(peerSession, 0x33);
                Assert.True(await sender.SendToConnectionAsync(separate, otherFrame, ct));
                Assert.Equal(otherFrame, await peer.ReadAsync(ct));
                independent.Close();
                await independent.Cleanup.WaitAsync(ct);
                await AssertRestartStillPendingAsync(opening);
            }
            finally
            {
                held.Release.TrySetResult();
                original.Close();
            }
        }));

    private sealed class HeldReceiverWriter(CancellationToken deadline) : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        internal TaskCompletionSource<GatewayToNodeMessage> Began { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);

        public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            Began.TrySetResult(message);
            // Unsubscribing cancels the waiter's token. A previously admitted
            // operation can still finish. Only its actual return is evidence.
            await Release.Task.WaitAsync(deadline);
        }
    }
}
