using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;
using Payload = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cloud.IntegrationTests.Gateways;

/// <summary>
/// What a hub says about the message limit of its NATS server, and which messages that server lets
/// through between two hubs. The hubs connect to it as the program does, by NATS_URL.
/// </summary>
public sealed class NatsMessageLimitTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    private const int DefaultBytes = 1024 * 1024, DocumentedBytes = 17 * 1024 * 1024;
    private const int LargestMessage = (int)Domain.Entities.PayloadLimitPolicy.DefaultPerMessageBytes;

    [Theory]
    [InlineData(null, DefaultBytes, false)]
    [InlineData("16842751", NatsMessageLimit.NeededBytes - 1, false)]
    [InlineData("16842752", NatsMessageLimit.NeededBytes, true)]
    [InlineData("17MB", DocumentedBytes, true)] // as in docs/dev/web-backend.md
    public async Task TheHubWarnsOnce_AndItsHealthShowsBothLimits(string? maxPayload, int serverBytes, bool enough)
    {
        await using var server = await TestNats.StartAsync(maxPayload);
        using var hub = CreateHub("hub", server.Url, out var warnings);
        var connected = NextConnection(hub);

        for (var i = 0; i < 2; i++) // the second look must not add a warning
        {
            var health = await HealthAsync(hub);
            var nats = health.GetProperty("components").GetProperty("nats");
            Assert.Equal(enough ? "healthy" : "degraded", health.GetProperty("status").GetString());
            Assert.Equal(enough ? "up" : "degraded", nats.GetProperty("status").GetString());
            Assert.Equal(serverBytes, nats.GetProperty("message_limit_bytes").GetInt32());
            Assert.Equal(NatsMessageLimit.NeededBytes, nats.GetProperty("needed_message_limit_bytes").GetInt32());
            Assert.Equal(enough, nats.GetProperty("message_limit_ok").GetBoolean());
            // Nothing else is there, such as the address of the server.
            Assert.Equal(["status", "latency_ms", "state", "error",
                "message_limit_bytes", "needed_message_limit_bytes", "message_limit_ok"],
                nats.EnumerateObject().Select(field => field.Name));
            Assert.Equal(JsonValueKind.Number, nats.GetProperty("latency_ms").ValueKind);
            Assert.Equal("Open", nats.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, nats.GetProperty("error").ValueKind);
            await connected.WaitAsync(TimeSpan.FromSeconds(20));
        }

        if (enough) Assert.Empty(warnings);
        else AssertNamesBothLimits(Assert.Single(warnings), serverBytes);
    }

    [Fact]
    public async Task AfterAReconnect_TheHubWarnsOnceMore()
    {
        await using var one = await TestNats.StartAsync();
        await using var other = await TestNats.StartAsync("2MB");
        using var hub = CreateHub("hub", $"{one.Url},{other.Url}", out var warnings);
        var connection = hub.Services.GetRequiredService<INatsConnection>();
        var connected = NextConnection(hub);
        await connection.PingAsync();
        await connected.WaitAsync(TimeSpan.FromSeconds(20));
        var firstBytes = connection.ServerInfo!.MaxPayload;
        AssertNamesBothLimits(Assert.Single(warnings), firstBytes);

        // The client chooses one of the two servers. Without it, only the other one is left.
        connected = NextConnection(hub);
        await (firstBytes == DefaultBytes ? one : other).DisposeAsync();
        await connected.WaitAsync(TimeSpan.FromSeconds(60));
        await connection.PingAsync();

        Assert.Equal(2, warnings.Count);
        AssertNamesBothLimits(warnings.Last(), DefaultBytes + 2 * DefaultBytes - firstBytes);
    }

    [Fact]
    public async Task WithTheDocumentedLimit_TheLargestMessagesArriveOverTwoHubs()
    {
        await using var server = await TestNats.StartAsync("17MB");
        using var publisherHub = CreateHub("hub-of-the-publisher", server.Url, out var publisherWarnings);
        using var appHub = CreateHub("hub-of-the-app", server.Url, out var appWarnings);
        using var session = await OpenAsync(publisherHub, appHub);

        // A hub takes a message of this size from a program, with all its fields.
        var question = session.Frame("client_to_server", frame => new NodeToGatewayMessage { Frame = frame }, LargestMessage);
        await session.App.RequestStream.WriteAsync(new() { Frame = question });
        Assert.True(question.Ciphertext == (await FrameAsync(session.Publisher)).Ciphertext, "another question arrived");
        var answer = session.Frame("server_to_client", frame => new NodeToGatewayMessage { Frame = frame }, LargestMessage);
        await session.Publisher.RequestStream.WriteAsync(new() { Frame = answer });
        Assert.True(answer.Ciphertext == (await FrameAsync(session.App)).Ciphertext, "another answer arrived");

        // The answer of an HTTP server may have as many bytes without the fields.
        var http = new byte[LargestMessage];
        Random.Shared.NextBytes(http);
        http[^1] = (byte)'\n'; // otherwise the hub adds one
        Assert.True(await publisherHub.Services.GetRequiredService<SessionRoutingTable>().PushHttpCloudResponseAsync(
            new(session.Id), session.AppConnection, http, CancellationToken.None, null));
        Assert.True((await FrameAsync(session.App)).Ciphertext.Span.SequenceEqual(http), "another HTTP answer arrived");

        Assert.Empty(publisherWarnings);
        Assert.Empty(appWarnings);
    }

    [Fact]
    public async Task WithTheDefaultLimit_AMessageUpToItArrives_AndTheNextLargerOneDoesNot()
    {
        await using var server = await TestNats.StartAsync();
        using var publisherHub = CreateHub("hub-of-the-publisher", server.Url, out var publisherWarnings);
        using var appHub = CreateHub("hub-of-the-app", server.Url, out var appWarnings);
        using var session = await OpenAsync(publisherHub, appHub);
        AssertNamesBothLimits(Assert.Single(publisherWarnings), DefaultBytes);
        AssertNamesBothLimits(Assert.Single(appWarnings), DefaultBytes);

        await session.Publisher.RequestStream.WriteAsync(new() { Frame = Answer(DefaultBytes) });
        Assert.Equal(DefaultBytes, new GatewayToNodeMessage { Frame = await FrameAsync(session.App) }.CalculateSize());

        await session.Publisher.RequestStream.WriteAsync(new() { Frame = Answer(DefaultBytes + 1) });
        var small = Answer(1000);
        await session.Publisher.RequestStream.WriteAsync(new() { Frame = small });
        Assert.Equal(small.Ciphertext, (await FrameAsync(session.App)).Ciphertext);

        // As the hub hands it to the other one.
        RelayFrame Answer(int size) => session.Frame("server_to_client", frame => new GatewayToNodeMessage { Frame = frame }, size);
    }

    private static void AssertNamesBothLimits(string warning, int serverBytes)
    {
        Assert.Contains($" {serverBytes} bytes", warning);
        Assert.Contains($" {NatsMessageLimit.NeededBytes}.", warning);
        Assert.DoesNotContain("nats://", warning);
    }

    // ── a hub ─────────────────────────────────────────────────────────────────

    private WebApplicationFactory<Program> CreateHub(string name, string natsUrl, out ConcurrentQueue<string> warnings)
    {
        var log = new LimitWarnings();
        warnings = log.Lines;
        return fixture.Factory.WithWebHostBuilder(host => host
            .UseSetting("NATS_URL", natsUrl)
            .UseSetting("Korat:Cloud:GatewayId", name)
            .ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(log)));
    }

    /// <summary>Ends when the hub has dealt with its next connection to NATS. Handlers run one after another.</summary>
    private static Task NextConnection(WebApplicationFactory<Program> hub)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Services.GetRequiredService<INatsConnection>().ConnectionOpened += (_, _) =>
        {
            connected.TrySetResult();
            return ValueTask.CompletedTask;
        };
        return connected.Task;
    }

    private async Task<JsonElement> HealthAsync(WebApplicationFactory<Program> hub)
    {
        var admin = await fixture.SeedUserAsync($"limit-{Guid.NewGuid():N}@example.com", "Admin");
        await fixture.MakeAdminAsync(admin.UserId);
        using var client = hub.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await fixture.IssueCliTokenAsync(admin.UserId));
        using var answer = JsonDocument.Parse(await client.GetStringAsync("/health/components"));
        return answer.RootElement.Clone();
    }

    private sealed class LimitWarnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception) is var line && line.Contains("max_payload"))
                Lines.Enqueue(line);
        }
    }

    // ── a session over two hubs ───────────────────────────────────────────────

    private sealed record Session(string Id, Call Publisher, Call App, ConnectionId AppConnection) : IDisposable
    {
        private ulong _number;

        /// <summary>A frame that makes the whole message <paramref name="size"/> bytes long.</summary>
        public RelayFrame Frame(string direction, Func<RelayFrame, IMessage> message, int size)
        {
            var frame = new RelayFrame { SessionId = Id, Direction = direction, SequenceNumber = ++_number };
            var length = size - 100;
            frame.Ciphertext = Bytes(length);
            frame.Ciphertext = Bytes(length + size - message(frame).CalculateSize());
            Assert.Equal(size, message(frame).CalculateSize());
            return frame;
        }

        private static ByteString Bytes(int length)
        {
            var bytes = new byte[length];
            Random.Shared.NextBytes(bytes);
            return ByteString.CopyFrom(bytes);
        }

        public void Dispose()
        {
            Publisher.Dispose();
            App.Dispose();
        }
    }

    private async Task<Session> OpenAsync(WebApplicationFactory<Program> publisherHub, WebApplicationFactory<Program> appHub)
    {
        var user = await fixture.SeedUserAsync($"limit-{Guid.NewGuid():N}@example.com", "Two hubs");
        var token = await fixture.IssueCliTokenAsync(user.UserId);
        var (publisherNode, appNode, consumer) = (NodeId.New(), NodeId.New(), ConsumerId.New());
        var publisher = await ConnectAsync(publisherHub, token, "publisher", publisherNode);
        var app = await ConnectAsync(appHub, token, "agent", appNode);
        var connection = new ConnectionId(app.ResponseStream.Current.Hello.ConnectionId);

        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(user.SpaceId);
        var server = (await space.PublishMcpServerAsync(publisherNode, "files", "echo", "x"))!;
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value)
            .RegisterAsync(new SpaceId(user.SpaceId), appNode, "app");
        var request = await space.CreateAccessRequestAsync(consumer, server.Id, appNode);
        await space.ApproveAccessRequestAsync(request.Id, user.UserId);
        await app.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "r", AgentClientId = consumer.Value, McpServerId = server.Id.Value },
        });
        return new((await NextAsync(app)).SessionOpened.SessionId, publisher, app, connection);
    }

    private static async Task<Call> ConnectAsync(WebApplicationFactory<Program> hub, string token, string kind, NodeId node)
    {
        var channel = GrpcChannel.ForAddress(hub.Server.BaseAddress, new()
        {
            HttpHandler = hub.Server.CreateHandler(),
            MaxReceiveMessageSize = NatsMessageLimit.NeededBytes, // as in the korat CLI
            MaxSendMessageSize = NatsMessageLimit.NeededBytes,
        });
        var call = new Relay.V1.NodeGatewayService.NodeGatewayServiceClient(channel).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new() { Hello = new() { NodeId = node.Value, DisplayName = kind, NodeKind = kind } });
        Assert.Equal(Payload.Hello, (await NextAsync(call)).PayloadCase);
        if (kind == "agent") return call;
        // So that its hub has subscribed for it.
        await call.RequestStream.WriteAsync(new() { Heartbeat = new() { NodeId = node.Value } });
        Assert.Equal(Payload.HeartbeatAck, (await NextAsync(call)).PayloadCase);
        return call;
    }

    private static async Task<RelayFrame> FrameAsync(Call call)
    {
        var message = await NextAsync(call);
        Assert.Equal(Payload.Frame, message.PayloadCase);
        return message.Frame;
    }

    private static async Task<GatewayToNodeMessage> NextAsync(Call call)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.True(await call.ResponseStream.MoveNext(timeout.Token), "the hub ended the stream");
        return call.ResponseStream.Current;
    }
}
