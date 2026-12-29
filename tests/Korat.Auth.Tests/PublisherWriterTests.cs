using System.Net;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cloud.Gateways;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Gateway = Korat.Relay.V1.NodeGatewayService;

namespace Korat.Auth.Tests;

public sealed class PublisherWriterTests
{
    [Fact]
    public async Task PeerThatStopsReading_FailsTheWriteAndEndsItsStream()
    {
        var stalled = 0;
        var writer = new PublisherWriter(new StuckWriter(), () => stalled++, TimeSpan.FromMilliseconds(50));

        var write = writer.WriteAsync(new GatewayToNodeMessage());

        await Assert.ThrowsAsync<TimeoutException>(() => write.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, stalled);
    }

    [Fact]
    public async Task FailedWrite_KeepsItsOwnErrorAndDoesNotCountAsStalled()
    {
        var stalled = 0;
        var writer = new PublisherWriter(new StuckWriter(new IOException("reset")), () => stalled++, TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(new GatewayToNodeMessage()));
        Assert.Equal(0, stalled);
    }

    // What a cancelled write does to the rest of the connection is up to gRPC, so these use a real one.

    [Fact]
    public async Task SenderThatLeavesDuringItsWrite_KeepsTheConnectionOfTheReceiver()
    {
        await using var connection = await Connection.OpenAsync();
        using var sender = new CancellationTokenSource();
        var large = Message("large", 1024 * 1024);

        // The receiver does not read yet, and the message is larger than what fits on the way.
        var write = connection.Writer.WriteAsync(large, sender.Token);
        Assert.False(write.IsCompleted);
        await sender.CancelAsync();
        var next = connection.Writer.WriteAsync(Message("next"), default);

        Assert.Equal(large, await connection.ReadAsync());
        Assert.Equal(Message("next"), await connection.ReadAsync());
        await write;
        await next;
    }

    [Fact]
    public async Task MessageCancelledBeforeItsTurn_IsNotSent()
    {
        await using var connection = await Connection.OpenAsync();
        using var sender = new CancellationTokenSource();
        var large = Message("large", 1024 * 1024);

        var write = connection.Writer.WriteAsync(large, default);
        var waiting = connection.Writer.WriteAsync(Message("cancelled"), sender.Token);
        Assert.False(write.IsCompleted);
        await sender.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var next = connection.Writer.WriteAsync(Message("next"), default);

        Assert.Equal(large, await connection.ReadAsync());
        Assert.Equal(Message("next"), await connection.ReadAsync());
        await write;
        await next;
    }

    [Fact]
    public async Task ReceiverThatStopsReading_IsDisconnectedAlsoWhenTheSenderHasLeft()
    {
        await using var connection = await Connection.OpenAsync(TimeSpan.FromSeconds(1));
        using var sender = new CancellationTokenSource();

        var write = connection.Writer.WriteAsync(Message("large", 1024 * 1024), sender.Token);
        await sender.CancelAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => write.WaitAsync(Deadline));
        await connection.Stalled.WaitAsync(Deadline);
        await connection.EndedByTheHubAsync();
    }

    [Fact]
    public async Task MessageBehindTheOneThatStalled_IsNotSent()
    {
        await using var connection = await Connection.OpenAsync(TimeSpan.FromSeconds(1));

        var write = connection.Writer.WriteAsync(Message("large", 1024 * 1024), default);
        var waiting = connection.Writer.WriteAsync(Message("next"), default);

        await Assert.ThrowsAsync<TimeoutException>(() => write.WaitAsync(Deadline));
        // The gateway takes this for the ordinary end of a stream.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline));
        await connection.EndedByTheHubAsync();
    }

    [Fact]
    public async Task ReceiverThatLosesItsAccessDuringAWrite_IsDisconnectedAtOnce()
    {
        using var access = new CancellationTokenSource();
        await using var connection = await Connection.OpenAsync(TimeSpan.FromMinutes(1), access.Token);

        var write = connection.Writer.WriteAsync(Message("large", 1024 * 1024), default);
        Assert.False(write.IsCompleted);
        await access.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Deadline));
        await connection.EndedByTheHubAsync();
    }

    [Fact]
    public async Task MessageAfterTheReceiverLostItsAccess_IsNotSentAndDoesNotCutTheCall()
    {
        using var access = new CancellationTokenSource();
        await using var connection = await Connection.OpenAsync(accessLost: access.Token);
        await access.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => connection.Writer.WriteAsync(Message("too late"), default).WaitAsync(Deadline));

        // The gateway still tells the receiver why its call ends.
        connection.EndWith(new Status(StatusCode.Unauthenticated, "its access is over"));
        var error = await Assert.ThrowsAsync<RpcException>(connection.ReadAsync);
        Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private static GatewayToNodeMessage Message(string session, int size = 0) => new()
    {
        Frame = new RelayFrame { SessionId = session, Ciphertext = ByteString.CopyFrom(new byte[size]) }
    };

    /// <summary>One gateway stream on a socket: the hub's writer at one end, a receiver at the other.</summary>
    private sealed class Connection : Gateway.NodeGatewayServiceBase, IAsyncDisposable
    {
        private readonly TaskCompletionSource<PublisherWriter> _opened = new();
        private readonly TaskCompletionSource _stalled = new();
        private readonly TaskCompletionSource _over = new();
        private TimeSpan? _stallLimit;
        private CancellationToken _accessLost;
        private WebApplication _app = null!;
        private GrpcChannel _channel = null!;
        private AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage> _call = null!;

        public PublisherWriter Writer { get; private set; } = null!;
        public Task Stalled => _stalled.Task;
        public void EndWith(Status status) => _over.TrySetException(new RpcException(status));

        public static async Task<Connection> OpenAsync(TimeSpan? stallLimit = null, CancellationToken accessLost = default)
        {
            var connection = new Connection { _stallLimit = stallLimit, _accessLost = accessLost };
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel =>
                kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
            builder.Services.AddGrpc();
            builder.Services.AddSingleton(connection);
            connection._app = builder.Build();
            connection._app.MapGrpcService<Connection>();
            await connection._app.StartAsync();
            connection._channel = GrpcChannel.ForAddress(connection._app.Urls.Single());
            connection._call = new Gateway.NodeGatewayServiceClient(connection._channel).Connect();
            connection.Writer = await connection._opened.Task.WaitAsync(Deadline);
            return connection;
        }

        public override async Task Connect(IAsyncStreamReader<NodeToGatewayMessage> requestStream,
            IServerStreamWriter<GatewayToNodeMessage> responseStream, ServerCallContext context)
        {
            _opened.SetResult(new PublisherWriter(responseStream, () => _stalled.TrySetResult(), _stallLimit, _accessLost));
            await _over.Task;
        }

        public async Task<GatewayToNodeMessage> ReadAsync()
        {
            // Without a token: cancelling here would end the call from this side.
            Assert.True(await _call.ResponseStream.MoveNext().WaitAsync(Deadline));
            return _call.ResponseStream.Current;
        }

        /// <summary>Reads to the end of the call. A call that stays open runs into the deadline.</summary>
        public Task EndedByTheHubAsync() => Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (true) await ReadAsync();
        });

        public async ValueTask DisposeAsync()
        {
            _call.Dispose();
            _over.TrySetResult();
            _channel.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class StuckWriter(Exception? failure = null) : IServerStreamWriter<GatewayToNodeMessage>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) =>
            failure is null ? new TaskCompletionSource().Task : Task.FromException(failure);
    }
}
