using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Korat.Cli.Gateway;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

/// <summary>
/// The gateway stream against a real gRPC server on loopback. A test shortens only the limit that it is
/// about. On a busy machine the first call to a hub can take seconds, so another short limit would end
/// the connection first, for a different reason.
/// </summary>
public sealed class GatewayConnectionTests
{
    [Theory]
    [InlineData(5 * 1024 * 1024)]
    [InlineData(16 * 1024 * 1024)] // the largest payload the cloud relays
    public async Task A_large_frame_arrives_and_the_stream_stays_up(int size)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var runtime = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "runtime", default, hub.Credentials());
        var connection = await hub.NextConnectionAsync();

        await connection.SendAsync(new()
        {
            Frame = new()
            {
                SessionId = Guid.NewGuid().ToString("N"),
                McpServerId = Guid.NewGuid().ToString("N"),
                Direction = "client_to_server",
                Ciphertext = ByteString.CopyFrom(new byte[size]),
                Enc = 1,
                Meta = new FrameMetadata { Kind = "request", Category = "tool_call", ToolName = new string('t', 128) },
            }
        });

        var received = await runtime.IncomingMessages.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline);
        Assert.Equal(size, received.Frame.Ciphertext.Length);
        await runtime.SendHeartbeatAsync().WaitAsync(FakeHub.Deadline);
    }

    [Fact]
    public async Task A_heartbeat_without_an_answer_counts_as_a_lost_connection()
    {
        await using var hub = await FakeHub.StartAsync();
        hub.Answer = message => message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Heartbeat ? [] : null;
        await using var runtime = await NodeGatewayConnection.ConnectAsync(
            hub.Identity(), "runtime", default, hub.Credentials(), timeouts: GatewayTimeouts.Default with { Heartbeat = TimeSpan.FromSeconds(1) });

        await Assert.ThrowsAsync<GatewayDisconnectedException>(
            () => runtime.SendHeartbeatAsync().WaitAsync(FakeHub.Deadline));
    }

    [Fact]
    public async Task Stopping_during_a_heartbeat_is_not_reported_as_a_lost_connection()
    {
        await using var hub = await FakeHub.StartAsync();
        hub.Answer = message => message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Heartbeat ? [] : null;
        await using var runtime = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "runtime", default, hub.Credentials());
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runtime.SendHeartbeatAsync(stop.Token).WaitAsync(FakeHub.Deadline));
    }

    [Fact]
    public async Task A_gateway_that_never_says_hello_fails_the_attempt_and_releases_the_stream()
    {
        await using var hub = await FakeHub.StartAsync();
        hub.Answer = message => message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Hello ? [] : null;

        var reached = hub.NextConnectionAsync();
        do
        {
            var error = await Assert.ThrowsAsync<GatewayDisconnectedException>(() => NodeGatewayConnection.ConnectAsync(
                hub.Identity(), "runtime", default, hub.Credentials(), timeouts: GatewayTimeouts.Default with { Hello = TimeSpan.FromSeconds(1) })
                .WaitAsync(FakeHub.Deadline));
            Assert.Contains(hub.GrpcUrl, error.Message);
        }
        // Without its hello at the hub, an attempt says nothing about the release of the stream.
        while (!reached.IsCompleted);

        await (await reached).Ended;
    }

    [Fact]
    public async Task A_token_is_not_sent_to_a_hub_it_was_not_issued_for()
    {
        await using var hub = await FakeHub.StartAsync();
        await using var other = await FakeHub.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NodeGatewayConnection.ConnectAsync(hub.Identity(), "runtime", default, other.Credentials()));

        Assert.Contains(other.CloudUrl, error.Message);
        Assert.Contains($"korat login --cloud {hub.CloudUrl}", error.Message);
        Assert.Empty(hub.Authorizations);
    }

    [Fact]
    public async Task A_network_path_that_goes_silent_ends_the_connection()
    {
        await using var hub = await FakeHub.StartAsync();
        using var network = new Network(new Uri(hub.GrpcUrl).Port);
        var identity = hub.Identity();
        identity.CloudGrpcUrl = $"http://127.0.0.1:{network.Port}";
        await using var runtime = await NodeGatewayConnection.ConnectAsync(
            identity, "runtime", default, hub.Credentials(), timeouts: GatewayTimeouts.Default with
            {
                Heartbeat = TimeSpan.FromHours(1), PingDelay = TimeSpan.FromSeconds(1), PingTimeout = TimeSpan.FromSeconds(5),
            });
        await runtime.SendHeartbeatAsync().WaitAsync(FakeHub.Deadline);

        // As after a laptop slept: both ends still hold an open socket, and nothing gets through.
        network.GoSilent();

        await runtime.IncomingMessages.Completion.ContinueWith(_ => { }).WaitAsync(FakeHub.Deadline);
        Assert.True(runtime.Disconnected.IsCancellationRequested);
    }

    /// <summary>A loopback TCP relay that can stop delivering without closing anything.</summary>
    private sealed class Network : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private volatile bool _silent;

        public Network(int target)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var server = new TcpClient();
                    await server.ConnectAsync(IPAddress.Loopback, target, _stop.Token);
                    _ = PumpAsync(client, server);
                    _ = PumpAsync(server, client);
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public void GoSilent() => _silent = true;

        private async Task PumpAsync(TcpClient from, TcpClient to)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int read;
                while ((read = await from.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
                    if (!_silent)
                        await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                from.Dispose();
                to.Dispose();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
