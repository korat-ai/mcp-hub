using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public sealed partial class NatsRecipientIntegrationTests
{
    [SkippableFact]
    public Task TransferInboxReceivesImmediatelyAfterSubscription() =>
        WithBrokerAsync(url => VerifyImmediateConnectionDeliveryAsync(url, readTransfers: true));

    [SkippableFact]
    public Task ObservedConnectionInboxReceivesImmediatelyAfterSubscription() =>
        WithBrokerAsync(url => VerifyImmediateConnectionDeliveryAsync(url, readTransfers: false));

    private static async Task VerifyImmediateConnectionDeliveryAsync(string url, bool readTransfers)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var opts = TransferTestOptions(url);
        await using var senderConnection = new NatsConnection(opts);
        await using var receiverConnection = new NatsConnection(opts with { Name = "transfer-it-receiver" });
        var sender = TransferBackplane(senderConnection);
        var receiver = TransferBackplane(receiverConnection);
        var target = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var peer = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var session = SessionId.New();
        var peerSession = SessionId.New();
        var first = Frame(session, 0x40);
        var peerFirst = Frame(peerSession, 0x41);
        var marker = Frame(session, 0x42);
        var peerMarker = Frame(peerSession, 0x43);
        var attempt = Guid.NewGuid();
        var peerAttempt = Guid.NewGuid();
        var actual = Channel.CreateUnbounded<(GatewayToNodeMessage Message, Guid? Attempt)>();
        var peerActual = Channel.CreateUnbounded<(GatewayToNodeMessage Message, Guid? Attempt)>();

        Task<IAsyncDisposable> SubscribeAsync(ConnectionId connection, ChannelWriter<(GatewayToNodeMessage, Guid?)> writer) =>
            readTransfers
                ? receiver.SubscribeTransferAsync(connection,
                    (message, receivedAttempt, token) => writer.WriteAsync((message, receivedAttempt), token).AsTask(), ct)
                : receiver.SubscribeObservedConnectionAsync(connection,
                    (message, token) => writer.WriteAsync((message, null), token).AsTask(), ct);

        Task<bool> PublishFirstAsync(ConnectionId connection, GatewayToNodeMessage message, Guid receivedAttempt) =>
            readTransfers
                ? sender.PublishTransferAsync(connection, message, receivedAttempt, ct)
                : sender.PublishToConnectionAsync(connection, message, ct);

        // Establish the sender and peer before registering the target. Nothing on the receiver
        // connection should flush the target SUB between its registration and the first publish.
        await senderConnection.PingAsync(ct);
        var peerInbox = Assert.IsAssignableFrom<IObservedSubscription>(await SubscribeAsync(peer, peerActual.Writer));
        try
        {
            var inbox = Assert.IsAssignableFrom<IObservedSubscription>(await SubscribeAsync(target, actual.Writer));
            try
            {
                Assert.True(await PublishFirstAsync(target, first, attempt));
                Assert.True(await PublishFirstAsync(peer, peerFirst, peerAttempt));
                Assert.True(await sender.PublishToConnectionAsync(target, marker, ct));
                Assert.True(await sender.PublishToConnectionAsync(peer, peerMarker, ct));

                // Both markers follow the initial replies on their respective subjects. Any
                // duplicate or misrouted initial reply before the marker changes this sequence.
                Assert.Equal((first, readTransfers ? attempt : (Guid?)null), await actual.Reader.ReadAsync(ct));
                Assert.Equal((marker, (Guid?)null), await actual.Reader.ReadAsync(ct));
                Assert.Equal((peerFirst, readTransfers ? peerAttempt : (Guid?)null), await peerActual.Reader.ReadAsync(ct));
                Assert.Equal((peerMarker, (Guid?)null), await peerActual.Reader.ReadAsync(ct));
                Assert.False(actual.Reader.TryPeek(out _));
                Assert.False(peerActual.Reader.TryPeek(out _));
            }
            finally
            {
                await inbox.DisposeObservedAsync();
            }
        }
        finally
        {
            await peerInbox.DisposeObservedAsync();
        }
    }

    [SkippableFact]
    public Task TransferFramesShareTheOrderedConnectionInbox() => WithBrokerAsync(async url =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var ct = deadline.Token;
        var opts = TransferTestOptions(url);
        await using var senderConnection = new NatsConnection(opts);
        await using var receiverConnection = new NatsConnection(opts with { Name = "transfer-it-receiver" });
        var sender = TransferBackplane(senderConnection);
        var receiver = TransferBackplane(receiverConnection);
        var target = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var session = SessionId.New();
        var legacyFrame = Frame(session, 0x10);
        var first = Frame(session, 0x20);
        first.Frame.SequenceNumber = 41;
        var second = Frame(session, 0x21);
        second.Frame.SequenceNumber = 42;
        var end = TransferTestEnd(session);
        var firstAttempt = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var secondAttempt = Guid.NewGuid();

        var actual = Channel.CreateUnbounded<(GatewayToNodeMessage Message, Guid? Attempt)>();
        var ordinary = Channel.CreateUnbounded<GatewayToNodeMessage>();
        await using var ordinaryInbox = await receiver.SubscribeConnectionAsync(target,
            (message, token) => ordinary.Writer.WriteAsync(message, token).AsTask(), ct);
        await using var wire = await receiverConnection.SubscribeCoreAsync<byte[]>(NatsSubjects.Conn(target),
            cancellationToken: ct);
        var transferInbox = Assert.IsAssignableFrom<IObservedSubscription>(await receiver.SubscribeTransferAsync(target,
            (message, attempt, token) => actual.Writer.WriteAsync((message, attempt), token).AsTask(), setup.Token));
        try
        {
            setup.Cancel();
            Assert.True(await sender.PublishToConnectionAsync(target, legacyFrame, ct));
            Assert.True(await sender.PublishTransferAsync(target, first, firstAttempt, ct));
            Assert.True(await sender.PublishTransferAsync(target, second, secondAttempt, ct));
            Assert.True(await sender.PublishToConnectionAsync(target, end, ct));

            Assert.Equal((legacyFrame, (Guid?)null), await actual.Reader.ReadAsync(ct));
            Assert.Equal((first, (Guid?)firstAttempt), await actual.Reader.ReadAsync(ct));
            Assert.Equal((second, (Guid?)secondAttempt), await actual.Reader.ReadAsync(ct));
            Assert.Equal((end, (Guid?)null), await actual.Reader.ReadAsync(ct));

            Assert.Equal(legacyFrame, await ordinary.Reader.ReadAsync(ct));
            Assert.Equal(end, await ordinary.Reader.ReadAsync(ct));

            Assert.Equal(legacyFrame.ToByteArray(), (await wire.Msgs.ReadAsync(ct)).Data);
            var tagged = Assert.IsType<byte[]>((await wire.Msgs.ReadAsync(ct)).Data);
            Assert.Equal(Convert.FromHexString("000100112233445566778899AABBCCDDEEFF"), tagged[..18]);
            Assert.Equal(first, GatewayToNodeMessage.Parser.ParseFrom(tagged.AsSpan(18)));
            Assert.Throws<InvalidProtocolBufferException>(() => GatewayToNodeMessage.Parser.ParseFrom(tagged));
            Assert.Equal(second, GatewayToNodeMessage.Parser.ParseFrom((await wire.Msgs.ReadAsync(ct)).Data!.AsSpan(18)));
            Assert.Equal(end.ToByteArray(), (await wire.Msgs.ReadAsync(ct)).Data);
        }
        finally
        {
            await transferInbox.DisposeObservedAsync();
        }
    });

    [SkippableFact]
    public Task TransferInboxSkipsIneligibleEnvelopesAndKeepsReading() => WithBrokerAsync(async url =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var opts = TransferTestOptions(url);
        await using var senderConnection = new NatsConnection(opts);
        await using var receiverConnection = new NatsConnection(opts with { Name = "transfer-it-receiver" });
        var sender = TransferBackplane(senderConnection);
        var receiver = TransferBackplane(receiverConnection);
        var target = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var session = SessionId.New();
        var frame = Frame(session, 0x30);
        var end = TransferTestEnd(session);
        var attempt = Guid.NewGuid();
        var actual = Channel.CreateUnbounded<(GatewayToNodeMessage Message, Guid? Attempt)>();
        var inbox = Assert.IsAssignableFrom<IObservedSubscription>(await receiver.SubscribeTransferAsync(target,
            (message, receivedAttempt, token) => actual.Writer.WriteAsync((message, receivedAttempt), token).AsTask(), ct));
        try
        {
            Assert.False(await sender.PublishTransferAsync(target, frame, Guid.Empty, ct));
            Assert.False(await sender.PublishTransferAsync(target, end, attempt, ct));

            byte[][] ineligible =
            [
                [],
                [0x00],
                TransferTestEnvelope(2, attempt, frame.ToByteArray()),
                TransferTestEnvelope(1, Guid.Empty, frame.ToByteArray()),
                TransferTestEnvelope(1, attempt, []),
                TransferTestEnvelope(1, attempt, end.ToByteArray()),
                TransferTestEnvelope(1, attempt, [0xA0, 0x06, 0x01]), // An unknown protobuf field.
                TransferTestEnvelope(1, attempt, [0x32, 0x03, 0x00]), // An incomplete Frame payload.
            ];
            foreach (var data in ineligible)
                await senderConnection.PublishAsync(NatsSubjects.Conn(target), data, cancellationToken: ct);

            Assert.True(await sender.PublishTransferAsync(target, frame, attempt, ct));
            Assert.True(await sender.PublishToConnectionAsync(target, end, ct));
            Assert.Equal((frame, (Guid?)attempt), await actual.Reader.ReadAsync(ct));
            Assert.Equal((end, (Guid?)null), await actual.Reader.ReadAsync(ct));
        }
        finally
        {
            await inbox.DisposeObservedAsync();
        }
    });

    private static NatsOpts TransferTestOptions(string url) => NatsUrl.ToOpts(url, "transfer-it-sender") with
    {
        RetryOnInitialConnect = false,
        MaxReconnectRetry = 0,
    };

    private static NatsRelayBackplane TransferBackplane(NatsConnection connection) =>
        new(connection, NullLogger<NatsRelayBackplane>.Instance);

    private static GatewayToNodeMessage TransferTestEnd(SessionId session) => new()
    {
        CloseSession = new CloseSession { SessionId = session.Value, Reason = "synthetic_end" },
    };

    private static byte[] TransferTestEnvelope(byte version, Guid attempt, byte[] body) =>
        [0x00, version, .. attempt.ToByteArray(bigEndian: true), .. body];
}
