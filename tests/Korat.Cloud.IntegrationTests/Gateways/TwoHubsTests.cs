using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Cloud.IntegrationTests.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Protocol;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;
using Payload = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cloud.IntegrationTests.Gateways;

/// <summary>
/// The publisher is connected to one hub and the app to another one, and only a NATS server lies
/// between them. An owner's encrypted session goes on while the publisher renews its sign-in, and it
/// ends with the sign-in otherwise. Every test has a NATS server of its own, and none is skipped
/// when it does not start.
/// </summary>
public sealed class TwoHubsTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>, IAsyncLifetime
{
    private const string PublisherHub = "hub-of-the-publisher", AppHub = "hub-of-the-app";

    // On a busy machine it takes 4 seconds to open a session and to get the first answer.
    private static readonly TimeSpan SignInLasts = TimeSpan.FromSeconds(12);

    private readonly SignInRenewalTests.Provider _provider = new();
    private readonly List<NatsConnection> _connections = [];
    private readonly ConcurrentQueue<(string Subject, GatewayToNodeMessage Message)> _overNats = new();
    private TestNats _nats = null!;
    private WebApplicationFactory<Program> _publisherHub = null!, _appHub = null!;
    private HeldRemoval? _heldRemoval;
    private HeldCall? _heldCall;
    private (string Hub, string Method)? _failedCall;
    private volatile bool _losesAnnouncements;

    public async Task InitializeAsync()
    {
        try { await StartAsync(); }
        catch
        {
            await DisposeAsync(); // xunit does not do it after a failed start
            throw;
        }
    }

    private async Task StartAsync()
    {
        _nats = await TestNats.StartAsync();
        _publisherHub = CreateHub(PublisherHub);
        _appHub = CreateHub(AppHub);
        // Now, so that the start does not take from the time of a sign-in.
        _ = (_publisherHub.Server, _appHub.Server);
        // Sees everything that one hub hands to the other.
        var witness = Connect("witness");
        var everything = await witness.SubscribeCoreAsync<byte[]>("korat.relay.>");
        await witness.PingAsync();
        _ = Task.Run(async () =>
        {
            await foreach (var message in everything.Msgs.ReadAllAsync())
                _overNats.Enqueue((message.Subject, GatewayToNodeMessage.Parser.ParseFrom(message.Data)));
        });
    }

    public async Task DisposeAsync()
    {
        _appHub?.Dispose();
        _publisherHub?.Dispose();
        foreach (var connection in _connections) await connection.DisposeAsync();
        if (_nats is not null) await _nats.DisposeAsync();
    }

    [Fact]
    public async Task AnEncryptedSessionGoesOn_WhileThePublisherRenewsItsSignIn()
    {
        var firstExpires = DateTimeOffset.UtcNow + SignInLasts;
        using var session = await OpenAsync(firstExpires);
        await session.CallAsync("before");

        _provider.Issue("second", "me");
        await session.Publisher.RequestStream.WriteAsync(new() { RenewSignIn = new() { AccessToken = "second", RequestId = "renewal" } });
        var renewed = (await NextAsync(session.Publisher)).SignInRenewed;
        Assert.True(renewed.Accepted);
        Assert.Equal("renewal", renewed.RequestId);
        await Task.Delay(firstExpires.AddSeconds(1) - DateTimeOffset.UtcNow);

        await session.CallAsync("after");

        await AssertWentOverNatsAsync(session);
    }

    [Fact]
    public async Task WithoutARenewal_TheSessionEndsWithTheSignIn()
    {
        var expires = DateTimeOffset.UtcNow + SignInLasts;
        using var session = await OpenAsync(expires);
        await session.CallAsync("before");
        await AssertWentOverNatsAsync(session);

        await AssertClosesAsync(session.App, session.Id);
        Assert.InRange(DateTimeOffset.UtcNow, expires.AddMilliseconds(-100), expires.AddSeconds(5));
        var end = await Assert.ThrowsAsync<RpcException>(() => NextAsync(session.Publisher));
        Assert.Equal(StatusCode.Unauthenticated, end.StatusCode);
        // The hub of the app has heard it from the hub of the publisher.
        var close = await SeenAsync(1, seen => seen.Subject == session.ToApp && seen.Message.PayloadCase == Payload.CloseSession);
        Assert.Equal(session.Id, close[0].Message.CloseSession.SessionId);
    }

    /// <summary>
    /// The computer with the server loses its network without a word and connects anew, to the same
    /// hub or to that of the app. Its hub still holds the earlier stream and would go on writing to
    /// it. The app has to hear that its session is over, and a new one has to work.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub, true)]
    [InlineData(PublisherHub, false)]
    [InlineData(AppHub, true)]
    [InlineData(AppHub, false)]
    public async Task WhenThePublisherConnectsAnew_TheAppHearsThatItsSessionIsOver(string hub, bool answeredBefore)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var silent = people.Publisher;
        string id;
        if (answeredBefore)
        {
            var session = await OpenAsync(people);
            await session.CallAsync("before");
            id = session.Id;
        }
        else
        {
            id = await RequestSessionAsync(people);
            await OfferKeyAsync(people, id); // the first message of the session, and nobody answers it
        }

        using var publisher = await ConnectAsync(hub == AppHub ? _appHub : _publisherHub, hub, "first", "publisher", people.PublisherNode);

        await AssertClosesAsync(people.App, id);
        await AssertClosesAsync(publisher, id); // it does not know the session and ignores that
        using var next = await OpenAsync(people with { Publisher = publisher });
        await next.CallAsync("after");

        // Its hub notices the end of the earlier stream long after.
        silent.Dispose();
        await Task.Delay(500);
        await next.CallAsync("later");
        Assert.Equal(NodeStatus.Online, await PublisherStatusAsync(people));
    }

    /// <summary>
    /// The earlier stream has ended, and its hub takes long to clean up. The app hears of the end before
    /// that. Meanwhile the publisher connects anew and an app uses it. The cleanup belongs to the earlier
    /// stream only, also when the node's grain has restarted and does not remember which connection is
    /// the current one.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub, false, false)]
    [InlineData(PublisherHub, true, false)]
    [InlineData(AppHub, false, false)]
    [InlineData(AppHub, true, false)]
    [InlineData(PublisherHub, false, true)]
    [InlineData(PublisherHub, true, true)]
    [InlineData(AppHub, false, true)]
    [InlineData(AppHub, true, true)]
    public async Task WhileAHubCleansUpAfterAPublisher_ANewStreamKeepsItsSessionsAndStaysOnline(string hub, bool publisherChecks,
        bool grainRestarts)
    {
        using var publisherHub = CreateHub(PublisherHub, publisherChecks);
        using var appHub = CreateHub(AppHub, publisherChecks);
        var newHub = hub == AppHub ? appHub : publisherHub;
        foreach (var started in new[] { publisherHub, appHub })
            Assert.Equal(publisherChecks, started.Services.GetRequiredService<IMetadataRepository>()
                is IMemberPublisherAuthority { PublisherChecksEnabled: true });
        // This app is at the hub that cleans up, so that one knows the new session, too.
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1), publisherHub, publisherHub, PublisherHub);
        using var before = await OpenAsync(people);
        await before.CallAsync("before");
        var held = _heldRemoval = new(NatsSubjects.Frame(people.PublisherNode));

        people.Publisher.Dispose();
        await held.Begun.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await AssertClosesAsync(people.App, before.Id);
        using var publisher = await ConnectAsync(newHub, hub, "first", "publisher", people.PublisherNode);
        await HeartbeatAsync(publisher, people.PublisherNode); // so its stream is registered
        using var next = await OpenAsync(people with { Publisher = publisher });
        await next.CallAsync("during the cleanup");
        if (grainRestarts)
        {
            await RestartAsync(fixture.ClusterClient.GetGrain<INodeGrain>(people.PublisherNode.Value));
            Assert.Equal(NodeStatus.Online, await PublisherStatusAsync(people));
        }
        held.MayEnd.SetResult();

        await Task.Delay(500);
        await next.CallAsync("after the cleanup");
        Assert.Equal(NodeStatus.Online, await PublisherStatusAsync(people));

        // When this one leaves, too, everything ends.
        publisher.Dispose();
        await AssertClosesAsync(people.App, next.Id);
        await WentOfflineAsync(people);
    }

    /// <summary>
    /// NATS delivers at most once. The hub of the earlier stream has missed that the publisher connected
    /// to another hub, so it goes on. The next heartbeat of the publisher tells it.
    /// </summary>
    [Fact]
    public async Task WhenAHubMissesTheNewConnection_TheNextHeartbeatEndsTheEarlierSessions()
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var silent = people.Publisher;
        using var before = await OpenAsync(people);
        await before.CallAsync("before");
        _losesAnnouncements = true;
        using var publisher = await ConnectAsync(_appHub, AppHub, "first", "publisher", people.PublisherNode);
        await HeartbeatAsync(publisher, people.PublisherNode); // so its stream is registered
        _losesAnnouncements = false;

        await HeartbeatAsync(publisher, people.PublisherNode);

        await AssertClosesAsync(people.App, before.Id);
        await AssertClosesAsync(publisher, before.Id);
        using var next = await OpenAsync(people with { Publisher = publisher });
        await next.CallAsync("after");
    }

    /// <summary>
    /// `korat up` runs beside the service of the same computer. The later one of them serves the apps. The
    /// service stays connected and changes nothing meanwhile. When `korat up` has ended, the hub asks the
    /// service to connect again, and then the service serves the apps.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub, false)]
    [InlineData(PublisherHub, true)]
    [InlineData(AppHub, false)]
    [InlineData(AppHub, true)]
    public async Task TheServiceWaitsWhileKoratUpServes_AndServesAgainAfterIt(string hub, bool publisherChecks)
    {
        using var publisherHub = CreateHub(PublisherHub, publisherChecks);
        using var appHub = CreateHub(AppHub, publisherChecks);
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1), publisherHub, appHub, AppHub);
        using var service = people.Publisher;
        using var before = await OpenAsync(people);
        await before.CallAsync("before");

        using var up = await ConnectAsync(hub == AppHub ? appHub : publisherHub, hub, "first", "publisher", people.PublisherNode);
        await AssertClosesAsync(people.App, before.Id);
        await AssertClosesAsync(service, before.Id); // so it stops the server of that session
        await AssertClosesAsync(up, before.Id); // it does not know the session and ignores that
        using var during = await OpenAsync(people with { Publisher = up });
        await during.CallAsync("during");

        var served = await PublisherAsync(people);
        await HeartbeatAsync(service, people.PublisherNode);
        await service.RequestStream.WriteAsync(new() { PublishMcpServer = new() { RequestId = "more", DisplayName = "more", Command = "echo" } });
        var denied = (await NextAsync(service)).AccessDenied;
        Assert.Equal("more", denied.RequestId);
        await service.RequestStream.WriteAsync(new() { SyncMcpServers = new() });
        denied = (await NextAsync(service)).AccessDenied;
        Assert.Equal("", denied.RequestId);
        await service.RequestStream.WriteAsync(new() { UnpublishMcpServer = new() { McpServerId = people.Server.Value } });
        await HeartbeatAsync(service, people.PublisherNode); // so the hub has handled that

        var still = await PublisherAsync(people);
        Assert.Equal((NodeStatus.Online, served.LastSeenAt, served.CurrentGatewayId, served.UpdatedAt),
            (still.Status, still.LastSeenAt, still.CurrentGatewayId, still.UpdatedAt));
        var servers = await fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value).ListMcpServersAsync();
        Assert.Equal(people.Server, Assert.Single(servers).Id);
        await during.CallAsync("still");

        up.Dispose();
        await AssertClosesAsync(people.App, during.Id);
        await WentOfflineAsync(people);
        await AssertEndsAsync(service, people);
        Assert.Equal(NodeStatus.Offline, await PublisherStatusAsync(people));

        using var back = await ConnectAsync(publisherHub, PublisherHub, "first", "publisher", people.PublisherNode);
        await HeartbeatAsync(back, people.PublisherNode); // so its stream is registered
        using var after = await OpenAsync(people with { Publisher = back });
        await after.CallAsync("after");
    }

    /// <summary>
    /// The service and `korat up` connect at almost the same time. The hub of the service is slow, and tells
    /// the space of that connection only when `korat up` already serves. This must not make it the current
    /// one again, also when the node's grain has restarted and the service is the first to be heard.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub)]
    [InlineData(AppHub)]
    public async Task AConnectionThatIsRecordedLateDoesNotTakeThePlaceOfALaterOne(string hub)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        people.Publisher.Dispose();
        await WentOfflineAsync(people);
        var held = _heldCall = new(PublisherHub, nameof(ISpaceGrain.RegisterNodeAsync));
        var connecting = ConnectAsync(_publisherHub, PublisherHub, "first", "publisher", people.PublisherNode);
        await held.Begun.Task.WaitAsync(TimeSpan.FromSeconds(20));
        using var up = await ConnectAsync(hub == AppHub ? _appHub : _publisherHub, hub, "first", "publisher", people.PublisherNode);
        await HeartbeatAsync(up, people.PublisherNode); // so its stream is registered
        held.MayGoOn.SetResult();
        using var service = await connecting;
        using var session = await OpenAsync(people with { Publisher = up });
        await session.CallAsync("before");
        await RestartAsync(fixture.ClusterClient.GetGrain<INodeGrain>(people.PublisherNode.Value));

        await HeartbeatAsync(service, people.PublisherNode);
        await HeartbeatAsync(up, people.PublisherNode);
        await session.CallAsync("after");
        Assert.Equal(new GatewayId(hub), (await PublisherAsync(people)).CurrentGatewayId);

        up.Dispose();
        await AssertClosesAsync(people.App, session.Id);
        await WentOfflineAsync(people);
        await AssertEndsAsync(service, people);
        using var back = await ConnectAsync(_publisherHub, PublisherHub, "first", "publisher", people.PublisherNode);
        await HeartbeatAsync(back, people.PublisherNode);
        using var next = await OpenAsync(people with { Publisher = back });
        await next.CallAsync("served by the service");
    }

    /// <summary>
    /// The service declares its servers. Its hub is slow, and meanwhile `korat up` connects and declares
    /// other ones. Those stay, whatever the service has sent.
    /// </summary>
    [Theory]
    [InlineData(nameof(ISpaceGrain.SyncMcpServersWithOutcomeAsync))]
    [InlineData(nameof(ISpaceGrain.PublishMcpServerWithOutcomeAsync))]
    [InlineData(nameof(ISpaceGrain.UnpublishMcpServerAsync))]
    public async Task ALateDeclarationDoesNotChangeTheServersOfALaterConnection(string call)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var service = people.Publisher;
        await DeclareAsync(service, "files", "of the service");
        var held = _heldCall = new(PublisherHub, call);
        await service.RequestStream.WriteAsync(call switch
        {
            nameof(ISpaceGrain.SyncMcpServersWithOutcomeAsync) => new() { SyncMcpServers = Declaration("of the service", "another one") },
            nameof(ISpaceGrain.PublishMcpServerWithOutcomeAsync) =>
                new() { PublishMcpServer = new() { RequestId = "late", DisplayName = "another one", Command = "echo" } },
            _ => new() { UnpublishMcpServer = new() { McpServerId = people.Server.Value } },
        });
        await held.Begun.Task.WaitAsync(TimeSpan.FromSeconds(20));

        using var up = await ConnectAsync(_appHub, AppHub, "first", "publisher", people.PublisherNode);
        await DeclareAsync(up, "files", "of korat up");
        held.MayGoOn.SetResult();

        if (call != nameof(ISpaceGrain.UnpublishMcpServerAsync))
        {
            var denied = (await NextAsync(service)).AccessDenied;
            Assert.Equal(call == nameof(ISpaceGrain.PublishMcpServerWithOutcomeAsync) ? "late" : "", denied.RequestId);
            Assert.Contains("Another korat program", denied.Reason);
        }
        await HeartbeatAsync(service, people.PublisherNode); // so the hub has handled it
        var servers = await fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value).ListMcpServersAsync();
        Assert.Equal([("files", true), ("of korat up", true), ("of the service", false)],
            servers.Select(server => (server.DisplayName, server.IsAsserted)).OrderBy(server => server.DisplayName, StringComparer.Ordinal));
        Assert.Contains(people.Server, servers.Select(server => server.Id));
    }

    private static async Task DeclareAsync(Call publisher, params string[] names)
    {
        await publisher.RequestStream.WriteAsync(new() { SyncMcpServers = Declaration(names) });
        foreach (var name in names) Assert.Equal(name, (await NextAsync(publisher)).PublishMcpServerAck.DisplayName);
    }

    private static SyncMcpServers Declaration(params string[] names) => new()
    {
        Servers = { names.Select(name => new ServerDesc { DisplayName = name, Command = "echo", Args = { "x" } }) },
    };

    /// <summary>Its hub ends the stream at the next heartbeat, and korat connects again after that.</summary>
    private static async Task AssertEndsAsync(Call publisher, Both people)
    {
        await publisher.RequestStream.WriteAsync(new() { Heartbeat = new() { NodeId = people.PublisherNode.Value } });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.False(await publisher.ResponseStream.MoveNext(limit.Token));
    }

    private async Task<Node> PublisherAsync(Both people)
    {
        var nodes = await fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value).ListNodesAsync();
        return Assert.Single(nodes, node => node.Id == people.PublisherNode);
    }

    private async Task<NodeStatus> PublisherStatusAsync(Both people) => (await PublisherAsync(people)).Status;

    private async Task WentOfflineAsync(Both people)
    {
        for (var waited = Stopwatch.StartNew(); await PublisherStatusAsync(people) != NodeStatus.Offline; await Task.Delay(50))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "The node stayed online.");
    }

    /// <summary>The app is at another hub and has sent the first message of its session. Nobody has answered it.</summary>
    [Fact]
    public async Task WhenThePublisherLeaves_TheAppHearsItEvenBeforeTheFirstAnswer()
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        var id = await RequestSessionAsync(people);
        await OfferKeyAsync(people, id);
        Assert.Equal(id, (await NextAsync(people.Publisher)).E2EKeyOffer.SessionId);

        people.Publisher.Dispose();

        await AssertClosesAsync(people.App, id);
        people.App.Dispose();
    }

    /// <summary>
    /// The grain of a session has restarted meanwhile. It closes the session in the database and tells
    /// nobody. The app has to hear it all the same when the publisher leaves.
    /// </summary>
    [Fact]
    public async Task WhenTheSessionsOwnGrainHasRestarted_TheAppStillHearsThatThePublisherLeft()
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var session = await OpenAsync(people);
        await session.CallAsync("before");
        var grain = fixture.ClusterClient.GetGrain<ISessionGrain>(session.Id);
        await RestartAsync(grain);
        Assert.Equal(SessionCloseReason.ServiceRestart, (await grain.GetAsync()).CloseReason);

        people.Publisher.Dispose();

        await AssertClosesAsync(people.App, session.Id);
    }

    /// <summary>
    /// The owner disables the server at either hub. The app hears it, and why. After the server is enabled
    /// again, the permission from before is enough.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub)]
    [InlineData(AppHub)]
    public async Task WhenTheOwnerDisablesTheServer_AConnectedAppHearsWhy_AndItsPermissionStays(string hub)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var session = await OpenAsync(people);
        await session.CallAsync("before");
        using var owner = await OwnerAsync(people, hub);

        await SwitchAsync(owner, people, "disable");

        foreach (var peer in new[] { people.App, people.Publisher })
        {
            await AssertClosesAsync(peer, session.Id);
            Assert.Equal(nameof(SessionCloseReason.ServerDisabled), peer.ResponseStream.Current.CloseSession.Reason);
        }
        await SendAsync(people.App, session.Id); // nobody gets it: the next message is the answer below
        await HeartbeatAsync(people.Publisher, people.PublisherNode);
        Assert.Equal(KoratError.Message(KoratErrorCode.ServerDisabled), await RefusalAsync(people));

        await SwitchAsync(owner, people, "enable");

        using var next = await OpenAsync(people);
        await next.CallAsync("after");
    }

    /// <summary>
    /// The grain of a session has restarted, or the reaper has given the session up. It is closed in the
    /// database and nobody was told. The check of the hubs is three hours late, so both still carry the
    /// session. It has to end all the same, and the app's other session has to go on.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub, "disable", SessionCloseReason.ServiceRestart)]
    [InlineData(AppHub, "disable", SessionCloseReason.ServiceRestart)]
    [InlineData(PublisherHub, "revoke", SessionCloseReason.ServiceRestart)]
    [InlineData(AppHub, "revoke", SessionCloseReason.ServiceRestart)]
    [InlineData(PublisherHub, "disable", SessionCloseReason.Abandoned)]
    [InlineData(AppHub, "revoke", SessionCloseReason.Abandoned)]
    public async Task ASessionThatWasClosedSilently_EndsWithTheServerOrThePermission(string hub, string action, SessionCloseReason closed)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value);
        var grant = Assert.Single(await space.ListGrantsAsync());
        var other = (await space.PublishMcpServerAsync(people.PublisherNode, "other", "echo", "x"))!;
        var request = await space.CreateAccessRequestAsync(people.Consumer, other.Id, NodeId.New());
        await space.ApproveAccessRequestAsync(request.Id, people.Owner);
        using var session = await OpenAsync(people);
        using var neighbour = await OpenAsync(people with { Server = other.Id });
        var grain = fixture.ClusterClient.GetGrain<ISessionGrain>(session.Id);
        if (closed is SessionCloseReason.ServiceRestart) await RestartAsync(grain);
        else await grain.CloseAsync(closed);
        Assert.Equal(closed, (await grain.GetAsync()).CloseReason);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            (await db.Sessions.FindAsync(session.Id))!.EndedAt = DateTimeOffset.UtcNow.AddHours(-3);
            await db.SaveChangesAsync();
        }
        await session.CallAsync("still carried");
        using var owner = await OwnerAsync(people, hub);

        OtherHub.Entry = () => OtherHub.Running(since: TimeSpan.FromDays(1));
        try
        {
            if (action == "disable") await SwitchAsync(owner, people, action);
            else (await owner.PostAsync($"/api/grants/{grant.Id.Value}/revoke", null)).EnsureSuccessStatusCode();
        }
        finally { OtherHub.Entry = null; }

        foreach (var peer in new[] { people.App, people.Publisher })
            await AssertClosesAsync(peer, session.Id);
        await SendAsync(people.App, session.Id); // nobody gets it: the next message is the answer below
        await HeartbeatAsync(people.Publisher, people.PublisherNode);
        await neighbour.CallAsync("after");
    }

    /// <summary>
    /// The app asks for a session just before the owner disables the server, and its hub is slow. The owner's
    /// hub does not see that session yet. It must not be open afterwards.
    /// </summary>
    [Theory]
    [InlineData(PublisherHub)]
    [InlineData(AppHub)]
    public async Task ASessionThatOpensWhileTheServerIsDisabled_DoesNotStayOpen(string hub)
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var publisher = people.Publisher;
        using var app = people.App;
        using var owner = await OwnerAsync(people, hub);
        var held = _heldCall = new(AppHub, nameof(ISessionGrain.OpenAsync));
        var refusal = RefusalAsync(people);
        await held.Begun.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await SwitchAsync(owner, people, "disable");
        held.MayGoOn.SetResult();

        Assert.Equal(KoratError.Message(KoratErrorCode.ServerDisabled), await refusal);
        var stored = Assert.Single(await fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value).ListSessionsAsync());
        Assert.Equal((SessionStatus.Closed, SessionCloseReason.ServerDisabled), (stored.Status, stored.CloseReason));
    }

    /// <summary>The hub disables the server but does not learn which sessions are open. Repeating it finishes.</summary>
    [Fact]
    public async Task WhenTheOpenSessionsCannotBeRead_TheOwnerHearsIt_AndRepeatingItFinishes()
    {
        var people = await ConnectBothAsync(DateTimeOffset.UtcNow.AddHours(1));
        using var session = await OpenAsync(people);
        using var owner = await OwnerAsync(people, AppHub);
        _failedCall = (AppHub, nameof(ISpaceGrain.ListSessionsAsync));

        using var first = await owner.PostAsync($"/api/mcp-servers/{people.Server.Value}/disable", null);

        Assert.Null(_failedCall);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal("teardown_incomplete", (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(people.Space.Value);
        Assert.Equal(McpServerStatus.Disabled, Assert.Single(await space.ListMcpServersAsync()).Status);
        Assert.Equal(SessionStatus.Active, Assert.Single(await space.ListSessionsAsync()).Status);

        await SwitchAsync(owner, people, "disable");

        Assert.Equal((SessionStatus.Closed, SessionCloseReason.ServerDisabled),
            Assert.Single((await space.ListSessionsAsync()).Select(s => (s.Status, s.CloseReason!.Value))));
        await AssertClosesAsync(people.App, session.Id);
        using var scope = fixture.Factory.Services.CreateScope();
        var report = scope.ServiceProvider.GetRequiredService<KoratDbContext>().AuditEvents
            .Single(e => e.TargetId == people.Server.Value && e.Action == "mcp_server.disable");
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(report.DetailsJson!).RootElement.GetProperty("unconfirmedSessions").ValueKind);
    }

    private Task<HttpClient> OwnerAsync(Both people, string hub) =>
        fixture.CreateAuthenticatedClientAsync(people.Owner, hub == AppHub ? _appHub : _publisherHub);

    private static async Task SwitchAsync(HttpClient owner, Both people, string action)
    {
        using var answer = await owner.PostAsync($"/api/mcp-servers/{people.Server.Value}/{action}", null);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
    }

    private static async Task<string> RefusalAsync(Both people)
    {
        await people.App.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "refused", AgentClientId = people.Consumer.Value, McpServerId = people.Server.Value },
        });
        var answer = await NextAsync(people.App);
        Assert.Equal(Payload.AccessDenied, answer.PayloadCase);
        return answer.AccessDenied.Reason;
    }

    private static Task SendAsync(Call app, string session) => app.RequestStream.WriteAsync(new()
    {
        Frame = new()
        {
            SessionId = session, SequenceNumber = 100, Direction = "client_to_server", Enc = 1,
            Ciphertext = ByteString.CopyFromUtf8("too late"),
        },
    });

    private static async Task RestartAsync(IAddressable grain) =>
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

    private static async Task HeartbeatAsync(Call publisher, NodeId node)
    {
        await publisher.RequestStream.WriteAsync(new() { Heartbeat = new() { NodeId = node.Value } });
        Assert.Equal(Payload.HeartbeatAck, (await NextAsync(publisher)).PayloadCase);
    }

    private static async Task AssertClosesAsync(Call peer, string session)
    {
        var message = await NextAsync(peer);
        Assert.Equal(Payload.CloseSession, message.PayloadCase);
        Assert.Equal(session, message.CloseSession.SessionId);
    }

    /// <summary>Every frame that arrived is one that NATS carried, and none of them can be read there.</summary>
    private async Task AssertWentOverNatsAsync(Session session)
    {
        var frames = await SeenAsync(session.Arrived.Count, seen => seen.Message.PayloadCase == Payload.Frame);
        Assert.Equal(session.Arrived.Select(frame => frame.Ciphertext), frames.Select(seen => seen.Message.Frame.Ciphertext));
        Assert.Equal(frames.Select((_, i) => i % 2 == 0 ? session.ToPublisher : session.ToApp), frames.Select(seen => seen.Subject));
        Assert.All(frames, seen =>
        {
            session.AssertIsEncryptedFrame(seen.Message);
            Assert.DoesNotContain("known answer", seen.Message.Frame.Ciphertext.ToStringUtf8());
        });
    }

    /// <summary>What NATS has carried. The witness may get it a moment later than the hubs.</summary>
    private async Task<(string Subject, GatewayToNodeMessage Message)[]> SeenAsync(
        int count, Func<(string Subject, GatewayToNodeMessage Message), bool> which)
    {
        for (var waited = Stopwatch.StartNew(); ; await Task.Delay(50))
        {
            var seen = _overNats.Where(which).ToArray();
            if (seen.Length < count && waited.Elapsed < TimeSpan.FromSeconds(10)) continue;
            Assert.Equal(count, seen.Length);
            return seen;
        }
    }

    // ── the two hubs ──────────────────────────────────────────────────────────

    private NatsConnection Connect(string name)
    {
        var connection = new NatsConnection(NatsUrl.ToOpts(_nats.Url, name));
        _connections.Add(connection);
        return connection;
    }

    /// <summary>The first removal of this inbox has done its work, but its call does not return yet.</summary>
    private sealed record HeldRemoval(string Subject)
    {
        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MayEnd { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The next such call of this hub to a space or a session has begun, but it does not arrive yet.</summary>
    private sealed record HeldCall(string Hub, string Method)
    {
        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MayGoOn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The cluster as a hub sees it, except that <see cref="_heldCall"/> may hold a call and <see cref="_failedCall"/> fail it.</summary>
    public class HubsCluster : DispatchProxy
    {
        private object _target = null!;
        private Action<string> _calls = null!;

        public static T Of<T>(T target, Action<string> calls) where T : class
        {
            var proxy = Create<T, HubsCluster>();
            ((HubsCluster)(object)proxy)._target = target;
            ((HubsCluster)(object)proxy)._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (_target is ISpaceGrain or ISessionGrain) _calls(method!.Name);
            var result = method!.Invoke(_target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
            return result switch
            {
                ISpaceGrain space => Of(space, _calls),
                ISessionGrain session when method.ReturnType == typeof(ISessionGrain) => Of(session, _calls),
                _ => result,
            };
        }
    }

    private void HoldCall(string hub, string method)
    {
        if (_failedCall == (hub, method))
        {
            _failedCall = null;
            throw new TimeoutException("synthetic");
        }
        if (_heldCall is not { } held || (held.Hub, held.Method) != (hub, method)) return;
        _heldCall = null;
        held.Begun.SetResult();
        held.MayGoOn.Task.Wait(TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// NATS as it is, except that <see cref="_heldRemoval"/> may hold the end of an inbox and that
    /// announcements may get lost.
    /// </summary>
    private sealed class Backplane(NatsRelayBackplane nats, TwoHubsTests test) : IRelayBackplane, IMemberBackplane, IPublisherAnnouncements
    {
        public async Task<IAsyncDisposable> SubscribeNodeAsync(NodeId nodeId,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage, CancellationToken cancellationToken) =>
            new Inbox(NatsSubjects.Frame(nodeId), await nats.SubscribeNodeAsync(nodeId, onMessage, cancellationToken), test);

        public Task<IAsyncDisposable> SubscribeConnectionAsync(ConnectionId connectionId,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage, CancellationToken cancellationToken) =>
            nats.SubscribeConnectionAsync(connectionId, onMessage, cancellationToken);

        public Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message, CancellationToken cancellationToken) =>
            nats.PublishToNodeAsync(target, message, cancellationToken);

        public Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken cancellationToken) =>
            nats.PublishToConnectionAsync(target, message, cancellationToken);

        public Task<IAsyncDisposable> SubscribeMemberAsync(NodeId publisher, Func<MemberForward, CancellationToken, Task> receive,
            CancellationToken ct) => ((IMemberBackplane)nats).SubscribeMemberAsync(publisher, receive, ct);

        public Task<bool> AnnouncePublisherAsync(NodeId publisher, PublisherOrder stream, CancellationToken ct) =>
            test._losesAnnouncements ? Task.FromResult(true) : ((IPublisherAnnouncements)nats).AnnouncePublisherAsync(publisher, stream, ct);

        public Task<bool> AskForSessionAsync(NodeId publisher, SessionId session, CancellationToken ct) =>
            ((IPublisherAnnouncements)nats).AskForSessionAsync(publisher, session, ct);

        private sealed class Inbox(string subject, IAsyncDisposable inbox, TwoHubsTests test) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await inbox.DisposeAsync();
                if (test._heldRemoval is not { } held || held.Subject != subject) return;
                test._heldRemoval = null;
                held.Begun.SetResult();
                await held.MayEnd.Task;
            }
        }
    }

    /// <summary>Turns the publisher checks on. No employee is in these tests.</summary>
    private sealed class NoEmployees : IMemberSessionAuthority
    {
        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private WebApplicationFactory<Program> CreateHub(string name, bool publisherChecks = false) =>
        fixture.Factory.WithWebHostBuilder(host => host.UseSetting("Korat:Cloud:GatewayId", name).ConfigureTestServices(services =>
        {
            services.AddSingleton<ISsoTokenValidator>(_provider);
            services.RemoveAll<IRelayBackplane>();
            services.AddSingleton<IRelayBackplane>(hub => new Backplane(
                new NatsRelayBackplane(Connect(name), hub.GetRequiredService<ILogger<NatsRelayBackplane>>()), this));
            services.AddSingleton(HubsCluster.Of(fixture.ClusterClient, method => HoldCall(name, method)));
            if (publisherChecks) services.AddSingleton<IMemberSessionAuthority, NoEmployees>();
        }));

    // ── a session as an owner's own runtime and app open it ───────────────────

    private async Task<Session> OpenAsync(DateTimeOffset signInExpires) => await OpenAsync(await ConnectBothAsync(signInExpires));

    private async Task<Session> OpenAsync(Both both)
    {
        var id = await RequestSessionAsync(both);
        var (publisherCipher, appCipher) = await ExchangeKeysAsync(id, both);
        return new(id, both.Publisher, publisherCipher, NatsSubjects.Frame(both.PublisherNode), both.App, appCipher, both.ToApp);
    }

    /// <summary>A publisher and an app that may use its server.</summary>
    private Task<Both> ConnectBothAsync(DateTimeOffset signInExpires) =>
        ConnectBothAsync(signInExpires, _publisherHub, _appHub, AppHub);

    private async Task<Both> ConnectBothAsync(DateTimeOffset signInExpires,
        WebApplicationFactory<Program> publisherHub, WebApplicationFactory<Program> appHub, string appHubName)
    {
        var subject = _provider.Subject("me");
        var user = await fixture.SeedUserAsync($"{subject}@example.com", "Two hubs");
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            db.ExternalLogins.Add(new ExternalLogin
            {
                Id = Guid.NewGuid(), UserId = user.UserId, Provider = LoginProvider.KoratSso, ProviderUserId = subject,
                EmailAtLink = $"{subject}@example.com", EmailVerified = true, LinkedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        _provider.Issue("first", "me", signInExpires);
        var (publisherNode, appNode, consumer) = (NodeId.New(), NodeId.New(), ConsumerId.New());
        var publisher = await ConnectAsync(publisherHub, PublisherHub, "first", "publisher", publisherNode);
        await HeartbeatAsync(publisher, publisherNode); // so its stream is registered
        var app = await ConnectAsync(appHub, appHubName, await fixture.IssueCliTokenAsync(user.UserId), "agent", appNode);
        var toApp = NatsSubjects.Conn(new ConnectionId(app.ResponseStream.Current.Hello.ConnectionId));

        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(user.SpaceId);
        var server = (await space.PublishMcpServerAsync(publisherNode, "files", "echo", "x"))!;
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value)
            .RegisterAsync(new SpaceId(user.SpaceId), appNode, "app");
        var request = await space.CreateAccessRequestAsync(consumer, server.Id, appNode);
        await space.ApproveAccessRequestAsync(request.Id, user.UserId);
        return new(publisher, publisherNode, app, toApp, consumer, server.Id, new SpaceId(user.SpaceId), user.UserId);
    }

    private sealed record Both(Call Publisher, NodeId PublisherNode, Call App, string ToApp, ConsumerId Consumer, McpServerId Server,
        SpaceId Space, UserId Owner);

    private static async Task<string> RequestSessionAsync(Both both)
    {
        await both.App.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "r", AgentClientId = both.Consumer.Value, McpServerId = both.Server.Value },
        });
        return (await NextAsync(both.App)).SessionOpened.SessionId;
    }

    private static async Task<(E2eHandshake Key, byte[] Salt)> OfferKeyAsync(Both both, string session)
    {
        var salt = E2eHandshake.GenerateSalt();
        var appKey = E2eHandshake.CreateEphemeral();
        await both.App.RequestStream.WriteAsync(new()
        {
            E2EKeyOffer = new()
            {
                SessionId = session, Version = 1, Curve = "p256",
                PubKey = ByteString.CopyFrom(appKey.ExportSpki()), Salt = ByteString.CopyFrom(salt),
            },
        });
        return (appKey, salt);
    }

    private static async Task<(E2eSessionCipher Publisher, E2eSessionCipher App)> ExchangeKeysAsync(string session, Both both)
    {
        var (publisher, publisherNode, app) = (both.Publisher, both.PublisherNode, both.App);
        var (key, salt) = await OfferKeyAsync(both, session);
        using var appKey = key;
        var offer = (await NextAsync(publisher)).E2EKeyOffer;
        using var publisherKey = E2eHandshake.CreateEphemeral();
        var transcript = E2eHandshake.BuildTranscriptHash(session, offer.AgentClientId, publisherNode.Value,
            offer.Salt.ToByteArray(), offer.PubKey.ToByteArray(), publisherKey.ExportSpki());
        using var publisherSecrets = publisherKey.Derive(offer.PubKey.ToByteArray(), offer.Salt.ToByteArray(), transcript);
        await publisher.RequestStream.WriteAsync(new()
        {
            E2EKeyAnswer = new()
            {
                SessionId = session, Version = 1, Curve = "p256",
                PubKey = ByteString.CopyFrom(publisherKey.ExportSpki()),
                ConfirmTag = ByteString.CopyFrom(E2eHandshake.ComputeConfirm(
                    publisherSecrets.KConf, E2eHandshake.PublisherConfirmLabel, transcript)),
            },
        });

        var answer = (await NextAsync(app)).E2EKeyAnswer;
        using var appSecrets = appKey.Derive(answer.PubKey.ToByteArray(), salt, transcript);
        E2eHandshake.VerifyConfirm(appSecrets.KConf, E2eHandshake.PublisherConfirmLabel, transcript, answer.ConfirmTag.ToByteArray());
        await app.RequestStream.WriteAsync(new()
        {
            E2EKeyConfirm = new()
            {
                SessionId = session,
                ConfirmTag = ByteString.CopyFrom(E2eHandshake.ComputeConfirm(
                    appSecrets.KConf, E2eHandshake.AgentConfirmLabel, transcript)),
            },
        });
        var confirm = (await NextAsync(publisher)).E2EKeyConfirm;
        E2eHandshake.VerifyConfirm(publisherSecrets.KConf, E2eHandshake.AgentConfirmLabel, transcript, confirm.ConfirmTag.ToByteArray());
        return (new((byte[])publisherSecrets.KPayload.Clone(), session), new((byte[])appSecrets.KPayload.Clone(), session));
    }

    private static async Task<Call> ConnectAsync(WebApplicationFactory<Program> hub, string name, string token, string kind, NodeId node)
    {
        var call = GrpcTestClient.Create(hub).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new()
        {
            Hello = new() { NodeId = node.Value, DisplayName = kind, NodeKind = kind, Capabilities = { "e2e-v1" } },
        });
        Assert.Equal(name, (await NextAsync(call)).Hello.GatewayId);
        return call;
    }

    private static async Task<GatewayToNodeMessage> NextAsync(Call call)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(await call.ResponseStream.MoveNext(timeout.Token), "the hub ended the stream");
        return call.ResponseStream.Current;
    }

    /// <param name="ToPublisher">Where the hub of the app publishes for the publisher.</param>
    /// <param name="ToApp">Where the hub of the publisher publishes for the app.</param>
    private sealed record Session(string Id, Call Publisher, E2eSessionCipher PublisherCipher, string ToPublisher,
        Call App, E2eSessionCipher AppCipher, string ToApp) : IDisposable
    {
        /// <summary>The frames in the order in which they arrived at either end.</summary>
        public List<RelayFrame> Arrived { get; } = [];

        /// <summary>A frame of this session. korat, too, decides by these fields what to do with it.</summary>
        public void AssertIsEncryptedFrame(GatewayToNodeMessage message)
        {
            Assert.Equal(Payload.Frame, message.PayloadCase);
            Assert.Equal(Id, message.Frame.SessionId);
            Assert.Equal(1u, message.Frame.Enc);
        }

        /// <summary>The app asks, and the publisher gives the known answer.</summary>
        public async Task CallAsync(string text)
        {
            Assert.Equal($"question {text}", await SendAsync(App, AppCipher, Publisher, PublisherCipher,
                $"question {text}", E2eSessionCipher.DirClientToServer, E2eSessionCipher.DirectionClientToServer));
            Assert.Equal($"known answer {text}", await SendAsync(Publisher, PublisherCipher, App, AppCipher,
                $"known answer {text}", E2eSessionCipher.DirServerToClient, E2eSessionCipher.DirectionServerToClient));
        }

        private async Task<string> SendAsync(Call from, E2eSessionCipher seal, Call to, E2eSessionCipher open,
            string text, byte direction, string directionName)
        {
            var clear = Encoding.UTF8.GetBytes(text);
            var meta = FrameMetadataFactory.FromPlaintext(clear, directionName, (ulong)clear.Length);
            var cipherText = seal.Seal(clear, direction, meta.ToByteArray(), out var number);
            await from.RequestStream.WriteAsync(new()
            {
                Frame = new()
                {
                    SessionId = Id, SequenceNumber = number, Direction = directionName, Enc = 1,
                    Ciphertext = ByteString.CopyFrom(cipherText), Meta = meta,
                },
            });
            var message = await NextAsync(to);
            AssertIsEncryptedFrame(message);
            Arrived.Add(message.Frame);
            return Encoding.UTF8.GetString(open.Open(message.Frame.Ciphertext.Span, direction,
                message.Frame.SequenceNumber, message.Frame.Meta.ToByteArray()));
        }

        public void Dispose()
        {
            Publisher.Dispose();
            App.Dispose();
            PublisherCipher.Dispose();
            AppCipher.Dispose();
        }
    }
}
