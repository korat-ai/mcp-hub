using Korat.Cli.Commands;
using Korat.Cli.Gateway;
using Korat.Cli.Mcp;
using Korat.Cli.Service;
using Korat.Relay.V1;
using Kind = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>How a runtime's server list reaches the hub, against a real gRPC gateway.</summary>
public sealed class NodeServiceHostSyncTests
{
    private const string Taken = "The name 'files' is already used by another runtime.";

    [Fact]
    public async Task A_name_conflict_costs_only_the_conflicting_server()
    {
        await using var runtime = await Runtime.StartAsync(message => message.PayloadCase == Kind.SyncMcpServers
            ? message.SyncMcpServers.Servers.Select(server =>
                server.DisplayName == "files" ? FakeHub.Deny(Taken) : FakeHub.Ack(server.DisplayName))
            : null);

        // Every server has an answer, so this finishes long before the 30-second ack timeout.
        await runtime.SyncAsync(Server("files"), Server("notes"), Server("mail")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["mail", "notes"], runtime.Host.PublishedByName.Keys.Order());
        Assert.Equal(["id-mail", "id-notes"], runtime.Host.RoutingMap.Keys.Order());
    }

    [Fact]
    public async Task An_older_hub_that_rejects_the_whole_sync_still_gets_the_other_servers()
    {
        await using var runtime = await Runtime.StartAsync(message => message.PayloadCase switch
        {
            Kind.SyncMcpServers => [FakeHub.Deny("Duplicate server name.")],
            Kind.PublishMcpServer when message.PublishMcpServer.DisplayName == "files" =>
                [FakeHub.Deny(Taken, message.PublishMcpServer.RequestId)],
            _ => null,
        });

        await runtime.SyncAsync(Server("files"), Server("notes"), Server("mail")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["mail", "notes"], runtime.Host.PublishedByName.Keys.Order());
    }

    [Fact]
    public async Task Frames_that_arrive_during_a_denied_sync_are_kept()
    {
        GatewayToNodeMessage Frame(string session) => new() { Frame = new() { SessionId = session } };
        await using var runtime = await Runtime.StartAsync(message => message.PayloadCase switch
        {
            Kind.SyncMcpServers => [Frame("a"), FakeHub.Deny("Duplicate server name.")],
            Kind.PublishMcpServer =>
                [Frame("b"), FakeHub.Ack(message.PublishMcpServer.DisplayName, message.PublishMcpServer.RequestId)],
            _ => null,
        });

        var buffered = await runtime.SyncAsync(Server("files"), Server("notes")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["a", "b", "b"], buffered.Select(message => message.Frame.SessionId));
    }

    private static LocalMcpServer Server(string name, string command = "cat") =>
        new() { DisplayName = name, LaunchCommand = command };

    private sealed class Runtime(FakeHub hub, NodeGatewayConnection gateway, SessionBridge bridge)
        : IAsyncDisposable
    {
        public NodeServiceHost Host { get; } = new(gateway, bridge, "node-1");

        public static async Task<Runtime> StartAsync(
            Func<NodeToGatewayMessage, IEnumerable<GatewayToNodeMessage>?> answer)
        {
            var hub = await FakeHub.StartAsync();
            hub.Answer = answer;
            var gateway = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "runtime", default, hub.Credentials());
            var bridge = new SessionBridge(gateway, new Dictionary<string, McpServerSpec>());
            return new Runtime(hub, gateway, bridge);
        }

        public Task<IReadOnlyList<GatewayToNodeMessage>> SyncAsync(params LocalMcpServer[] servers) =>
            Host.SyncAllAsync(servers, gateway.IncomingMessages, default);

        public async ValueTask DisposeAsync()
        {
            await bridge.DisposeAsync();
            await gateway.DisposeAsync();
            await hub.DisposeAsync();
        }
    }
}
