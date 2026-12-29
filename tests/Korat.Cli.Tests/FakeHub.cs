using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Grpc.Core;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Korat.Cli.Tests;

/// <summary>
/// The hub's side of the wire, on real sockets: REST on one port, the gRPC gateway on another.
/// It answers like the cloud does unless a test overrides <see cref="Answer"/> or
/// <see cref="Rest"/>.
/// </summary>
internal sealed class FakeHub : IAsyncDisposable
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly WebApplication _app;
    private readonly Channel<HubConnection> _connections = Channel.CreateUnbounded<HubConnection>();

    private FakeHub(WebApplication app) => _app = app;

    public string CloudUrl { get; private set; } = string.Empty;
    public string GrpcUrl { get; private set; } = string.Empty;

    /// <summary>Replies to one message. <see langword="null"/> means the usual reply.</summary>
    public Func<NodeToGatewayMessage, IEnumerable<GatewayToNodeMessage>?> Answer { get; set; } = _ => null;

    /// <summary>Handles one REST request. The default is 404.</summary>
    public Func<HttpContext, Task>? Rest { get; set; }

    public static async Task<FakeHub> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
        });
        builder.Services.AddGrpc(grpc =>
        {
            grpc.MaxReceiveMessageSize = 16 * 1024 * 1024;
            grpc.MaxSendMessageSize = null;
        });
        FakeHub? hub = null;
        builder.Services.AddSingleton<Gateway>(_ => new Gateway(hub!));

        var app = builder.Build();
        app.MapGrpcService<Gateway>();
        app.MapFallback(context =>
        {
            if (hub!.Rest is { } rest) return rest(context);
            context.Response.StatusCode = 404;
            return Task.CompletedTask;
        });
        hub = new FakeHub(app);
        await app.StartAsync();
        var urls = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
        (hub.CloudUrl, hub.GrpcUrl) = (urls[0], urls[1]);
        return hub;
    }

    public LocalIdentity Identity(params LocalMcpServer[] servers) => new()
    {
        NodeId = "node-1",
        CloudUrl = CloudUrl,
        CloudGrpcUrl = GrpcUrl,
        McpServers = [.. servers],
    };

    public string Token { get; } = Guid.NewGuid().ToString("N");

    /// <summary>The Authorization header of every stream that was opened, accepted or not.</summary>
    public ConcurrentQueue<string?> Authorizations { get; } = new();

    public CliCredentials Credentials() =>
        new(Token, "openid", DateTimeOffset.UtcNow.AddHours(1), CloudUrl);

    /// <summary>Signs <paramref name="home"/> in to this hub, as <c>korat login</c> would.</summary>
    public Task SignInAsync(KoratHome home, params LocalMcpServer[] servers) =>
        SignInAsync(home.KoratDirectory, home.Config, servers);

    public async Task SignInAsync(string koratDirectory, LocalIdentityStore config, params LocalMcpServer[] servers)
    {
        await new CredentialStore(koratDirectory).SaveAsync(Credentials(), default);
        config.Save(Identity(servers));
    }

    /// <summary>For <see cref="Rest"/>: `korat login` at a hub without a sign-in provider. The person approves at once.</summary>
    public Task SignInHereAsync(HttpContext context)
    {
        object? answer = context.Request.Path.Value switch
        {
            "/api/auth/cli/sign-in" => new { method = "hub" },
            "/api/auth/cli/device-code" => new
            {
                device_code = "device", user_code = "ABCD1234", interval = 0, expires_in = 60,
                verification_uri = CloudUrl + "/app/cli/authorize",
            },
            "/api/auth/cli/token" => new { cli_token = Token, scope = "full", expires_in = 90 * 86400, max_expires_in = 365 * 86400 },
            "/api/auth/me" => new { email = "me@example.test" },
            _ => null,
        };
        if (answer is not null) return context.Response.WriteAsJsonAsync(answer);
        context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    /// <summary>The next runtime to complete its hello.</summary>
    public Task<HubConnection> NextConnectionAsync() =>
        _connections.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

    public async ValueTask DisposeAsync()
    {
        // Open streams would hold a graceful stop for its full timeout.
        using var now = new CancellationTokenSource();
        now.Cancel();
        try { await _app.StopAsync(now.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }

    private IEnumerable<GatewayToNodeMessage> Reply(NodeToGatewayMessage message) =>
        Answer(message) ?? message.PayloadCase switch
        {
            NodeToGatewayMessage.PayloadOneofCase.Hello =>
                [new() { Hello = new() { GatewayId = "gateway", ConnectionId = "connection", ResolvedSpaceId = "space" } }],
            NodeToGatewayMessage.PayloadOneofCase.Heartbeat =>
                [new() { HeartbeatAck = new() { NodeId = message.Heartbeat.NodeId } }],
            NodeToGatewayMessage.PayloadOneofCase.SyncMcpServers =>
                message.SyncMcpServers.Servers.Select(server => Ack(server.DisplayName)),
            NodeToGatewayMessage.PayloadOneofCase.PublishMcpServer =>
                [Ack(message.PublishMcpServer.DisplayName, message.PublishMcpServer.RequestId)],
            _ => [],
        };

    public static GatewayToNodeMessage Ack(string name, string requestId = "") => new()
    {
        PublishMcpServerAck = new() { RequestId = requestId, McpServerId = "id-" + name, DisplayName = name }
    };

    public static GatewayToNodeMessage Deny(string reason, string requestId = "") => new()
    {
        AccessDenied = new() { RequestId = requestId, Reason = reason }
    };

    private sealed class Gateway(FakeHub hub) : NodeGatewayService.NodeGatewayServiceBase
    {
        public override async Task Connect(IAsyncStreamReader<NodeToGatewayMessage> requests,
            IServerStreamWriter<GatewayToNodeMessage> responses, ServerCallContext context)
        {
            HubConnection? connection = null;
            hub.Authorizations.Enqueue(context.RequestHeaders.GetValue("authorization"));
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            var status = StatusCode.OK;
            try
            {
                while (await requests.MoveNext(ended.Token))
                {
                    var message = requests.Current;
                    var isHello = message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Hello;
                    if (isHello)
                        connection = new HubConnection(message.Hello, context.RequestHeaders.GetValue("authorization"), responses, code =>
                        {
                            status = code;
                            ended.Cancel();
                        });
                    foreach (var reply in hub.Reply(message))
                        await connection!.SendAsync(reply);
                    if (isHello)
                        hub._connections.Writer.TryWrite(connection!);
                    connection!.Received(message);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or RpcException)
            {
                // The runtime went away, or a test dropped it.
            }
            finally
            {
                connection?.Closed();
            }
            if (status != StatusCode.OK)
                throw new RpcException(new Status(status, "dropped"));
        }
    }
}

/// <summary>One runtime's stream, seen from the hub.</summary>
internal sealed class HubConnection(NodeHello hello, string? authorization,
    IServerStreamWriter<GatewayToNodeMessage> responses, Action<StatusCode> drop)
{
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<NodeToGatewayMessage.PayloadOneofCase, Channel<NodeToGatewayMessage>> _received = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NodeHello Hello { get; } = hello;
    public string? Authorization { get; } = authorization;
    /// <summary>What the runtime has announced last.</summary>
    public IReadOnlyList<ServerDesc> Servers { get; private set; } = [];
    public Task Ended => _ended.Task.WaitAsync(FakeHub.Deadline);
    public bool IsOpen => !_ended.Task.IsCompleted;

    /// <summary>Ends the stream from the hub's side. The default is what a hub restart looks like.</summary>
    public void Drop(StatusCode status = StatusCode.Unavailable) => drop(status);

    public async Task SendAsync(GatewayToNodeMessage message)
    {
        await _writing.WaitAsync();
        try { await responses.WriteAsync(message); }
        finally { _writing.Release(); }
    }

    public Task SendFrameAsync(string session, string server, string text) => SendAsync(new()
    {
        Frame = new()
        {
            SessionId = session,
            McpServerId = "id-" + server,
            Direction = "client_to_server",
            Ciphertext = Google.Protobuf.ByteString.CopyFromUtf8(text)
        }
    });

    /// <summary>The next message of one kind; other kinds wait for their own call.</summary>
    public async Task<NodeToGatewayMessage> NextAsync(NodeToGatewayMessage.PayloadOneofCase kind) =>
        await Of(kind).Reader.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline);

    /// <summary>Text from one session, read until it contains <paramref name="expected"/>.</summary>
    public async Task<string> ReadUntilAsync(string session, string expected)
    {
        var text = string.Empty;
        while (!text.Contains(expected, StringComparison.Ordinal))
        {
            var frame = (await NextAsync(NodeToGatewayMessage.PayloadOneofCase.Frame)).Frame;
            if (frame.SessionId == session) text += frame.Ciphertext.ToStringUtf8();
        }
        return text;
    }

    internal void Received(NodeToGatewayMessage message)
    {
        if (message.SyncMcpServers is { } sync) Servers = [.. sync.Servers];
        Of(message.PayloadCase).Writer.TryWrite(message);
    }

    internal void Closed() => _ended.TrySetResult();

    private Channel<NodeToGatewayMessage> Of(NodeToGatewayMessage.PayloadOneofCase kind) =>
        _received.GetOrAdd(kind, _ => Channel.CreateUnbounded<NodeToGatewayMessage>());
}
