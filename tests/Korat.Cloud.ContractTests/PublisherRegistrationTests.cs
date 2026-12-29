using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Korat.Cloud.ContractTests;

public sealed class PublisherRegistrationTests : IAsyncLifetime
{
    private readonly InProcessTestCluster _cluster = BuildCluster();

    public async Task InitializeAsync() => await _cluster.DeployAsync();

    public async Task DisposeAsync() => await _cluster.DisposeAsync();

    [Fact]
    public async Task PublisherTakeoverAndLegacyReconnectShareNodeState()
    {
        var nodeId = NodeId.New();
        var spaceId = SpaceId.New();
        var firstGateway = GatewayId.New();
        var secondGateway = GatewayId.New();
        var legacyGateway = GatewayId.New();
        var firstConnection = ConnectionId.New();
        var secondConnection = ConnectionId.New();
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var publisher = _cluster.Client.GetGrain<IPublisherRegistrationGrain>(nodeId.Value);
        var otherPublisher = _cluster.Client.GetGrain<IPublisherRegistrationGrain>(NodeId.New().Value);

        Assert.Equal(node.GetGrainId(), publisher.GetGrainId());
        Assert.NotEqual(node.GetGrainId(), otherPublisher.GetGrainId());
        Assert.False(await publisher.IsCurrentAsync(default));

        await publisher.ConnectPublisherAsync(firstConnection, spaceId, "Publisher", firstGateway,
            null, null, null, null, null);
        Assert.True(await publisher.IsCurrentAsync(firstConnection));
        Assert.False(await otherPublisher.IsCurrentAsync(firstConnection));
        Assert.Equal(firstGateway, (await node.GetAsync()).CurrentGatewayId);

        await publisher.ConnectPublisherAsync(secondConnection, spaceId, "Publisher", secondGateway,
            null, null, null, null, null);
        Assert.False(await publisher.IsCurrentAsync(firstConnection));
        Assert.True(await publisher.IsCurrentAsync(secondConnection));
        var afterTakeover = await node.GetAsync();
        Assert.Equal(secondGateway, afterTakeover.CurrentGatewayId);
        Assert.Equal(NodeStatus.Online, afterTakeover.Status);

        Assert.False(await publisher.HeartbeatIfCurrentAsync(firstConnection, firstGateway));
        Assert.False(await publisher.DisconnectIfCurrentAsync(firstConnection));
        var afterStaleEvents = await node.GetAsync();
        Assert.Equal(secondGateway, afterStaleEvents.CurrentGatewayId);
        Assert.Equal(NodeStatus.Online, afterStaleEvents.Status);
        Assert.Equal(afterTakeover.LastSeenAt, afterStaleEvents.LastSeenAt);
        Assert.True(await publisher.IsCurrentAsync(secondConnection));
        Assert.True(await publisher.HeartbeatIfCurrentAsync(secondConnection, secondGateway));

        await node.ConnectAsync(spaceId, "Legacy publisher", legacyGateway);
        Assert.False(await publisher.IsCurrentAsync(secondConnection));
        Assert.False(await publisher.HeartbeatIfCurrentAsync(secondConnection, secondGateway));
        Assert.False(await publisher.DisconnectIfCurrentAsync(secondConnection));
        var afterLegacyReconnect = await node.GetAsync();
        Assert.Equal(legacyGateway, afterLegacyReconnect.CurrentGatewayId);
        Assert.Equal(NodeStatus.Online, afterLegacyReconnect.Status);
    }

    [Fact]
    public async Task ALatePublisherDisconnectLeavesTheNewerConnectionOnline()
    {
        var nodeId = NodeId.New();
        var (first, second) = (ConnectionId.New(), ConnectionId.New());
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var publisher = _cluster.Client.GetGrain<IPublisherRegistrationGrain>(nodeId.Value);
        await ConnectAsync(publisher, first);
        await ConnectAsync(publisher, second);

        Assert.False(await publisher.DisconnectUnlessReplacedAsync(first));
        Assert.Equal(NodeStatus.Online, (await node.GetAsync()).Status);
        Assert.True(await publisher.IsCurrentAsync(second));

        Assert.True(await publisher.DisconnectUnlessReplacedAsync(second));
        Assert.Equal(NodeStatus.Offline, (await node.GetAsync()).Status);

        // After a restart of the grain nobody knows the connection, and yet the node must not stay online.
        await ConnectAsync(publisher, first);
        await _cluster.Client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);
        Assert.False(await publisher.IsCurrentAsync(first));
        Assert.Equal(NodeStatus.Online, (await node.GetAsync()).Status);
        Assert.True(await publisher.DisconnectUnlessReplacedAsync(first));
        Assert.Equal(NodeStatus.Offline, (await node.GetAsync()).Status);
    }

    [Fact]
    public async Task ADisconnectDoesNotCreateANodeThatIsNotThere()
    {
        var nodeId = NodeId.New();

        Assert.True(await _cluster.Client.GetGrain<IPublisherRegistrationGrain>(nodeId.Value)
            .DisconnectUnlessReplacedAsync(ConnectionId.New()));

        Assert.Null(await Repository.GetNodeAsync(nodeId));
    }

    /// <summary>The hubs tell by this time which of two connections is the newer one.</summary>
    [Fact]
    public async Task EveryPublisherConnectionHasALaterTime_EvenWhenTheClockGoesBack()
    {
        var nodeId = NodeId.New();
        var ahead = DateTimeOffset.UtcNow.AddHours(1); // the last machine's clock
        await Repository.UpsertNodeAsync(new Node
        {
            Id = nodeId, SpaceId = SpaceId.New(), DisplayName = "Publisher", CreatedAt = ahead, UpdatedAt = ahead,
        });
        var publisher = _cluster.Client.GetGrain<IPublisherRegistrationGrain>(nodeId.Value);

        var last = ahead;
        for (var i = 0; i < 20; i++)
        {
            var node = await ConnectAsync(publisher, ConnectionId.New());
            Assert.True(node.UpdatedAt > last, $"{node.UpdatedAt:O} is not after {last:O}.");
            Assert.True(node.LastSeenAt < ahead); // that is the real time
            last = node.UpdatedAt;
        }
    }

    private IMetadataRepository Repository => _cluster.Silos[0].ServiceProvider.GetRequiredService<IMetadataRepository>();

    private static Task<Node> ConnectAsync(IPublisherRegistrationGrain publisher, ConnectionId connection) =>
        publisher.ConnectPublisherAsync(connection, SpaceId.New(), "Publisher", GatewayId.New(), null, null, null, null, null);

    [Fact]
    public async Task LegacySessionIsVisibleToPublisherOnlyWhileActiveAndCannotClaimFrames()
    {
        var sessionId = SessionId.New();
        var publisherNode = NodeId.New();
        var connection = new ConnectionId(ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N"));
        var epoch = Guid.NewGuid();
        var session = _cluster.Client.GetGrain<ISessionGrain>(sessionId.Value);
        var publisher = _cluster.Client.GetGrain<IPublisherSessionGrain>(sessionId.Value);
        var otherPublisher = _cluster.Client.GetGrain<IPublisherSessionGrain>(SessionId.New().Value);

        Assert.Equal(session.GetGrainId(), publisher.GetGrainId());
        Assert.NotEqual(session.GetGrainId(), otherPublisher.GetGrainId());
        Assert.Null(await publisher.IsMemberPublisherAsync(connection, publisherNode));
        Assert.False(await publisher.HasPublisherClaimAsync(connection, publisherNode, epoch));

        var opened = await session.OpenAsync(GrantId.New(), ConsumerId.New(), McpServerId.New(),
            new NodeId(WellKnownNodeIds.AggregatorSentinelNodeId), publisherNode, GatewayId.New(), SpaceId.New(),
            connection);
        Assert.Equal(sessionId, opened.Id);
        Assert.Equal(SessionStatus.Active, opened.Status);
        Assert.Equal<bool?>(false, await publisher.IsMemberPublisherAsync(connection, publisherNode));
        Assert.Null(await publisher.IsMemberPublisherAsync(ConnectionId.New(), publisherNode));
        Assert.Null(await publisher.IsMemberPublisherAsync(connection, NodeId.New()));
        Assert.Null(await otherPublisher.IsMemberPublisherAsync(connection, publisherNode));
        Assert.False(await publisher.ClaimPublisherFrameAsync(connection, publisherNode, epoch, 1));
        Assert.False(await publisher.HasPublisherClaimAsync(connection, publisherNode, epoch));

        await session.CloseAsync(SessionCloseReason.Completed);
        Assert.Equal(SessionStatus.Closed, (await session.GetAsync()).Status);
        Assert.Null(await publisher.IsMemberPublisherAsync(connection, publisherNode));
        Assert.False(await publisher.ClaimPublisherFrameAsync(connection, publisherNode, epoch, 1));
        Assert.False(await publisher.HasPublisherClaimAsync(connection, publisherNode, epoch));
    }

    private static InProcessTestCluster BuildCluster()
    {
        var database = Guid.NewGuid().ToString("N");
        var builder = new InProcessTestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
        {
            services.AddDbContextFactory<KoratDbContext>(options => options.UseInMemoryDatabase(database));
            services.AddSingleton<IMetadataRepository, EfMetadataRepository>();
        }));
        return builder.Build();
    }
}
