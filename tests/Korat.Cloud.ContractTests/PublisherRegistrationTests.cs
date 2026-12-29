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

        var firstSeenAt = (await publisher.ConnectPublisherAsync(firstConnection, spaceId, "Publisher", firstGateway,
            null, null, null, null, null)).LastSeenAt!.Value;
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

        Assert.Equal(PublisherPlace.Waiting,
            (await publisher.HeartbeatPublisherAsync(firstConnection, firstGateway, firstSeenAt, resume: false)).Place);
        Assert.False(await publisher.DisconnectIfCurrentAsync(firstConnection, firstSeenAt));
        var afterStaleEvents = await node.GetAsync();
        Assert.Equal(secondGateway, afterStaleEvents.CurrentGatewayId);
        Assert.Equal(NodeStatus.Online, afterStaleEvents.Status);
        Assert.Equal(afterTakeover.LastSeenAt, afterStaleEvents.LastSeenAt);
        Assert.True(await publisher.IsCurrentAsync(secondConnection));
        // Its connection is known, so it does not need a time.
        var (place, secondSeenAt) = await publisher.HeartbeatPublisherAsync(secondConnection, secondGateway, default, resume: false);
        Assert.Equal(PublisherPlace.Current, place);

        await node.ConnectAsync(spaceId, "Legacy publisher", legacyGateway);
        Assert.False(await publisher.IsCurrentAsync(secondConnection));
        Assert.Equal(PublisherPlace.Waiting,
            (await publisher.HeartbeatPublisherAsync(secondConnection, secondGateway, secondSeenAt, resume: true)).Place);
        Assert.False(await publisher.DisconnectIfCurrentAsync(secondConnection, secondSeenAt));
        var afterLegacyReconnect = await node.GetAsync();
        Assert.Equal(legacyGateway, afterLegacyReconnect.CurrentGatewayId);
        Assert.Equal(NodeStatus.Online, afterLegacyReconnect.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALatePublisherDisconnectLeavesTheNewerConnectionOnline(bool grainRestarts)
    {
        var nodeId = NodeId.New();
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var first = await Connection.OpenAsync(_cluster, nodeId);
        Assert.Equal(PublisherPlace.Current, await first.HeartbeatAsync());
        var second = await Connection.OpenAsync(_cluster, nodeId);
        Assert.True(await first.WasReplacedAsync());
        Assert.False(await second.WasReplacedAsync());
        if (grainRestarts) await RestartGrainsAsync();

        Assert.NotEqual(false, await first.WasReplacedAsync());
        Assert.False(await first.DisconnectAsync());
        Assert.Equal(NodeStatus.Online, (await node.GetAsync()).Status);

        // The newer one is recognised after the restart, also by its heartbeat.
        Assert.False(await second.WasReplacedAsync());
        Assert.Equal(PublisherPlace.Current, await second.HeartbeatAsync());
        Assert.True(await first.WasReplacedAsync());
        Assert.True(await second.IsCurrentAsync());
        if (grainRestarts) await RestartGrainsAsync();
        Assert.False(await first.DisconnectAsync());
        Assert.True(await second.DisconnectAsync());
        Assert.Equal(NodeStatus.Offline, (await node.GetAsync()).Status);
    }

    /// <summary>
    /// `korat up` runs beside the service. As long as the later connection lives, the earlier one waits. It
    /// changes nothing meanwhile, also when the grain has restarted and does not know which one is in use.
    /// Then either of them can be the first to be heard.
    /// </summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task AnEarlierConnectionWaitsWhileALaterOneLives(bool grainRestarts, bool laterOneIsHeardFirst, bool resume)
    {
        var nodeId = NodeId.New();
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var service = await Connection.OpenAsync(_cluster, nodeId, resume);
        var up = await Connection.OpenAsync(_cluster, nodeId, resume);
        if (grainRestarts) await RestartGrainsAsync();
        var before = await node.GetAsync();

        if (!laterOneIsHeardFirst) await AssertWaitsAsync(before);
        // Where the publisher checks are on, a restart costs the last connection its place.
        var place = await up.HeartbeatAsync();
        Assert.Equal(grainRestarts && !resume ? PublisherPlace.ConnectAgain : PublisherPlace.Current, place);
        if (place == PublisherPlace.ConnectAgain)
        {
            Assert.False(await up.IsCurrentAsync());
            up = await Connection.OpenAsync(_cluster, nodeId, resume);
        }
        Assert.True(await up.IsCurrentAsync());
        await AssertWaitsAsync(await node.GetAsync());
        Assert.Equal(PublisherPlace.Current, await up.HeartbeatAsync());

        async Task AssertWaitsAsync(Node unchanged)
        {
            Assert.Equal(PublisherPlace.Waiting, await service.HeartbeatAsync());
            Assert.False(await service.IsCurrentAsync());
            Assert.NotEqual(false, await service.WasReplacedAsync());
            var after = await node.GetAsync();
            Assert.Equal((unchanged.Status, unchanged.LastSeenAt, unchanged.CurrentGatewayId, unchanged.UpdatedAt),
                (after.Status, after.LastSeenAt, after.CurrentGatewayId, after.UpdatedAt));
        }
    }

    /// <summary>The later connection has ended, and the grain may have restarted before that or after it.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task WhenTheLaterConnectionHasLeft_TheEarlierOneConnectsAgain(bool restartsBefore, bool restartsAfter, bool resume)
    {
        var nodeId = NodeId.New();
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var service = await Connection.OpenAsync(_cluster, nodeId, resume);
        var up = await Connection.OpenAsync(_cluster, nodeId, resume);
        Assert.Equal(PublisherPlace.Waiting, await service.HeartbeatAsync());
        if (restartsBefore) await RestartGrainsAsync();
        Assert.True(await up.DisconnectAsync());
        if (restartsAfter) await RestartGrainsAsync();

        // Its heartbeat alone brings nothing back.
        Assert.Equal(PublisherPlace.ConnectAgain, await service.HeartbeatAsync());
        Assert.False(await service.IsCurrentAsync());
        Assert.Equal(NodeStatus.Offline, (await node.GetAsync()).Status);
        Assert.False(await service.DisconnectAsync());

        service = await Connection.OpenAsync(_cluster, nodeId, resume);
        Assert.Equal(PublisherPlace.Current, await service.HeartbeatAsync());
        Assert.Equal(NodeStatus.Online, (await node.GetAsync()).Status);
    }

    /// <summary>
    /// The later connection is gone together with its Hub, and nobody has said so. The earlier one waits
    /// until the node counts as offline, and no longer.
    /// </summary>
    [Theory]
    [InlineData(5, PublisherPlace.Waiting)]
    [InlineData(-1, PublisherPlace.ConnectAgain)]
    public async Task WhenTheLaterConnectionIsSilent_TheEarlierOneWaitsUntilTheNodeCountsAsOffline(int secondsLeft, PublisherPlace expected)
    {
        var nodeId = NodeId.New();
        var service = await Connection.OpenAsync(_cluster, nodeId);
        await Connection.OpenAsync(_cluster, nodeId);
        await RestartGrainsAsync();
        var stored = (await Repository.GetNodeAsync(nodeId))!;
        stored.LastSeenAt = DateTimeOffset.UtcNow - NodePresenceRules.StaleThreshold + TimeSpan.FromSeconds(secondsLeft);
        await Repository.UpsertNodeAsync(stored);

        Assert.Equal(expected, await service.HeartbeatAsync());
    }

    /// <summary>The owner's note and a push token change the node, too. That is no other connection.</summary>
    [Fact]
    public async Task AChangeOfTheNodeByItsOwnerDoesNotHideItsConnection()
    {
        var nodeId = NodeId.New();
        var node = _cluster.Client.GetGrain<INodeGrain>(nodeId.Value);
        var publisher = await Connection.OpenAsync(_cluster, nodeId);
        await node.SetNoteAsync("in the kitchen");
        await node.RegisterPushTokenAsync("token", "apns");
        await RestartGrainsAsync();

        Assert.False(await publisher.WasReplacedAsync());
        Assert.Equal(PublisherPlace.Current, await publisher.HeartbeatAsync());
    }

    [Fact]
    public async Task ALateDisconnectDoesNotBringBackANodeThatWasRemoved()
    {
        var nodeId = NodeId.New();
        var publisher = await Connection.OpenAsync(_cluster, nodeId);
        await _cluster.Client.GetGrain<INodeGrain>(nodeId.Value).RemoveAsync();

        await publisher.HeartbeatAsync();
        await publisher.DisconnectAsync();

        Assert.Null(await Repository.GetNodeAsync(nodeId));
    }

    /// <summary>A publisher's connection as the hub keeps it: with the time that the grain told it last.</summary>
    private sealed class Connection(IPublisherRegistrationGrain grain, bool resume)
    {
        private readonly ConnectionId _id = ConnectionId.New();
        private DateTimeOffset _seenAt;

        public static async Task<Connection> OpenAsync(InProcessTestCluster cluster, NodeId node, bool resume = true)
        {
            var opened = new Connection(cluster.Client.GetGrain<IPublisherRegistrationGrain>(node.Value), resume);
            opened._seenAt = (await ConnectAsync(opened.Grain, opened._id)).LastSeenAt!.Value;
            return opened;
        }

        private IPublisherRegistrationGrain Grain { get; } = grain;

        public async Task<PublisherPlace> HeartbeatAsync()
        {
            var (place, seenAt) = await Grain.HeartbeatPublisherAsync(_id, GatewayId.New(), _seenAt, resume);
            if (place == PublisherPlace.Current) _seenAt = seenAt;
            return place;
        }

        public Task<bool> IsCurrentAsync() => Grain.IsCurrentAsync(_id);
        public Task<bool?> WasReplacedAsync() => Grain.WasReplacedAsync(_id, _seenAt);
        public Task<bool> DisconnectAsync() => Grain.DisconnectIfCurrentAsync(_id, _seenAt);
    }

    private Task RestartGrainsAsync() => _cluster.Client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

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

    /// <summary>PostgreSQL drops the rest, and after a restart the grain would not recognise the time.</summary>
    [Fact]
    public async Task TheTimeOfAPublisherConnectionHasNoMoreThanMicroseconds()
    {
        var publisher = _cluster.Client.GetGrain<IPublisherRegistrationGrain>(NodeId.New().Value);
        for (var i = 0; i < 20; i++)
        {
            var node = await ConnectAsync(publisher, ConnectionId.New());
            Assert.Equal(0, node.UpdatedAt.Ticks % TimeSpan.TicksPerMicrosecond);
            Assert.Equal(0, node.LastSeenAt!.Value.Ticks % TimeSpan.TicksPerMicrosecond);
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
