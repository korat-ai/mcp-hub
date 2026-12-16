using System.Globalization;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Testcontainers.Nats;

namespace Korat.Auth.Tests;

public sealed partial class NatsRecipientIntegrationTests
{
    private const string LocalPortVariable = "KORAT_TEST_NATS_PORT";

    [SkippableFact]
    public Task ReplacedSpaceStream_ReceivesOnlyItsBoundSessionOverNats() =>
        WithBrokerAsync(VerifyRecipientsAsync);

    internal static async Task WithBrokerAsync(Func<string, Task> verify)
    {
        var isCi = Environment.GetEnvironmentVariable("CI") is not null ||
                   Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is not null;
        if (!isCi && Environment.GetEnvironmentVariable(LocalPortVariable) is { } localPort)
        {
            if (!localPort.All(char.IsAsciiDigit) ||
                !ushort.TryParse(localPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            {
                throw new InvalidOperationException($"{LocalPortVariable} must be a decimal port from 1 to 65535.");
            }

            await verify(FormattableString.Invariant($"nats://127.0.0.1:{port}"));
            return;
        }

        NatsContainer nats;
        try
        {
            nats = new NatsBuilder("nats:2.9").Build();
        }
        catch (ArgumentException ex) when (!isCi && ex.Message.Contains("Docker", StringComparison.Ordinal))
        {
            throw new SkipException($"Docker unavailable. Set {LocalPortVariable} for an isolated local NATS broker.");
        }

        await using (nats)
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await nats.StartAsync(startup.Token);
            await verify(nats.GetConnectionString());
        }
    }

    private static async Task VerifyRecipientsAsync(string natsUrl)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var opts = NatsUrl.ToOpts(natsUrl, "recipient-it-sender") with
        {
            RetryOnInitialConnect = false,
            MaxReconnectRetry = 0,
        };
        await using var senderConnection = new NatsConnection(opts);
        await using var receiverConnection = new NatsConnection(opts with { Name = "recipient-it-receiver" });
        await using var sender = NewTable(senderConnection);
        await using var receiver = NewTable(receiverConnection);

        var reusedConnection = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var peerConnection = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var oldSession = SessionId.New();
        var newSession = SessionId.New();
        var peerSession = SessionId.New();
        var originalWriter = new RecordingWriter();
        var replacementWriter = new RecordingWriter();
        var peerWriter = new RecordingWriter();

        var original = await RegisterAsync(receiver, reusedConnection, originalWriter, oldSession, ct);
        var peer = await RegisterAsync(receiver, peerConnection, peerWriter, peerSession, ct);
        await receiverConnection.PingAsync(ct);

        var originalFrame = Frame(oldSession, 0x01);
        var initialPeerFrame = Frame(peerSession, 0x02);
        Assert.True(await sender.SendToConnectionAsync(reusedConnection, originalFrame, ct));
        Assert.True(await sender.SendToConnectionAsync(peerConnection, initialPeerFrame, ct));
        Assert.Equal(originalFrame, await originalWriter.ReadAsync(ct));
        Assert.Equal(initialPeerFrame, await peerWriter.ReadAsync(ct));

        var replacement = await RegisterAsync(receiver, reusedConnection, replacementWriter, newSession, ct);
        await original.Cleanup.WaitAsync(ct);
        await receiverConnection.PingAsync(ct);
        Assert.False(original.IsActive);
        Assert.True(replacement.IsActive);
        Assert.True(peer.IsActive);

        Assert.True(await sender.SendToConnectionAsync(reusedConnection, Frame(oldSession, 0x03), ct));
        Assert.True(await sender.SendToConnectionAsync(reusedConnection, new GatewayToNodeMessage
        {
            PayloadLimitExceeded = new PayloadLimitExceeded
            {
                SessionId = oldSession.Value,
                LimitName = "session_hard_limit",
                LimitBytes = 1024,
            },
        }, ct));
        Assert.True(await sender.SendToConnectionAsync(reusedConnection, new GatewayToNodeMessage
        {
            CloseSession = new CloseSession { SessionId = oldSession.Value, Reason = "session_hard_limit" },
        }, ct));

        // The same NATS connection and subject put this frame after all three old envelopes.
        // The receiver's subscription handles its envelopes in order.
        var replacementFrame = Frame(newSession, 0x04);
        var finalPeerFrame = Frame(peerSession, 0x05);
        Assert.True(await sender.SendToConnectionAsync(reusedConnection, replacementFrame, ct));
        Assert.True(await sender.SendToConnectionAsync(peerConnection, finalPeerFrame, ct));
        var replacementMessages = await replacementWriter.ReadThroughAsync(replacementFrame, ct);
        Assert.Equal(finalPeerFrame, await peerWriter.ReadAsync(ct));

        replacement.Close();
        peer.Close();
        await Task.WhenAll(replacement.Cleanup, peer.Cleanup).WaitAsync(ct);
        Assert.Equal(new[] { replacementFrame }, replacementMessages);
        Assert.False(originalWriter.HasPendingMessages);
        Assert.False(replacementWriter.HasPendingMessages);
        Assert.False(peerWriter.HasPendingMessages);
    }

    internal static async Task<SessionRoutingTable.AgentStreamRegistration> RegisterAsync(
        SessionRoutingTable table, ConnectionId connectionId, RecordingWriter writer, SessionId sessionId,
        CancellationToken ct)
    {
        var registration = table.BeginSpaceStreamRegistration(connectionId, writer, ct);
        await registration.Registered.WaitAsync(ct);
        Assert.True(registration.TryBindBackend(sessionId.Value));
        return registration;
    }

    internal static GatewayToNodeMessage Frame(SessionId sessionId, byte marker) => new()
    {
        Frame = new RelayFrame
        {
            SessionId = sessionId.Value,
            Direction = "server_to_client",
            Ciphertext = ByteString.CopyFrom(new[] { marker }),
        },
    };

    internal static SessionRoutingTable NewTable(NatsConnection connection, MemberTransferStore? transfers = null) => new(
        new NatsRelayBackplane(connection, NullLogger<NatsRelayBackplane>.Instance),
        new UnusedResolver(), new McpToolCallInspector(new NoopSink(), NullLogger<McpToolCallInspector>.Instance),
        _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
        NullLogger<SessionRoutingTable>.Instance, transfers);

    private sealed class UnusedResolver : ISessionRouteResolver
    {
        public Task<SessionRouteInfo?> ResolveAsync(SessionId sessionId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class NoopSink : IMcpToolCallSink
    {
        public void Record(in ToolCallEvent toolCall) { }
    }

    internal sealed class RecordingWriter : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        private readonly Channel<GatewayToNodeMessage> _messages = Channel.CreateUnbounded<GatewayToNodeMessage>();

        public WriteOptions? WriteOptions { get; set; }
        public bool HasPendingMessages => _messages.Reader.TryPeek(out _);

        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, CancellationToken.None);

        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken) =>
            _messages.Writer.WriteAsync(message, cancellationToken).AsTask();

        public ValueTask<GatewayToNodeMessage> ReadAsync(CancellationToken ct) => _messages.Reader.ReadAsync(ct);

        public async Task<IReadOnlyList<GatewayToNodeMessage>> ReadThroughAsync(GatewayToNodeMessage last, CancellationToken ct)
        {
            var result = new List<GatewayToNodeMessage>();
            GatewayToNodeMessage message;
            do
            {
                message = await ReadAsync(ct);
                result.Add(message);
            }
            while (!last.Equals(message));

            return result;
        }
    }
}
