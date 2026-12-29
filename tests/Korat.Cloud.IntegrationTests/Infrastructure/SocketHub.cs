using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Client = Korat.Relay.V1.NodeGatewayService.NodeGatewayServiceClient;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// The hub with its real server on a real socket. For tests of a node that does not read: how much
/// the hub can send ahead, and how the connection ends then, is up to HTTP/2.
/// </summary>
internal sealed class SocketHub : IDisposable
{
    private readonly WebApplicationFactory<Program> _hub;
    private readonly GrpcChannel _channel;

    public SocketHub(WebApplicationFactory<Program> hub)
    {
        _hub = hub.WithWebHostBuilder(web => web
            .UseSetting("urls", "http://127.0.0.1:0").UseSetting("Korat:Cloud:GrpcPort", "0"));
        _hub.UseKestrel();
        _hub.StartServer();
        // The address for the web comes first, the one for gRPC second.
        var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        _channel = GrpcChannel.ForAddress(addresses.Last());
        Client = new Client(_channel);
    }

    public Client Client { get; }
    public IServiceProvider Services => _hub.Services;

    /// <summary>Returns once a message to the node is stuck on its way, so that the next ones wait behind it.</summary>
    public async Task WaitUntilOthersWaitAsync(NodeId node)
    {
        var routes = Services.GetRequiredService<SessionRoutingTable>();
        for (var i = 0; i < 100; i++)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { Assert.True(await routes.SendToNodeAsync(node, new() { HeartbeatAck = new() }, limit.Token)); }
            catch (OperationCanceledException) { return; }
            await Task.Delay(50);
        }
        Assert.Fail("No message to the node got stuck.");
    }

    /// <summary>
    /// Reads what is left of the call. It must end with an error, and nothing here cancels it, so
    /// the error comes from the hub. A call that stays open runs into the deadline.
    /// </summary>
    public static Task EndedByTheHubAsync(AsyncDuplexStreamingCall<NodeToGatewayMessage, GatewayToNodeMessage> call) =>
        Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await call.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(20))) { }
        });

    public void Dispose()
    {
        _channel.Dispose();
        _hub.Dispose();
    }
}
