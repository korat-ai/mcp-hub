using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;
using Payload = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cloud.IntegrationTests.Gateways;

/// <summary>
/// An app that signs in at the relay gateway with its own OAuth token. It is less trusted than a
/// person's CLI: the hub decides who it is, and it may only use servers it has permission for.
/// </summary>
public sealed class AppStreamTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AnApp_IsWhoItsTokenSays_AndNeedsItsOwnPermission()
    {
        var user = await SeedAsync();
        var publisherNode = NodeId.New().Value;
        using var publisher = await ConnectAsync(await fixture.IssueCliTokenAsync(user.UserId), "publisher", publisherNode);
        await SyncAsync(publisher, publisherNode, "files");
        var (token, consumer) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);

        // It claims the publisher's node, and the identity of somebody else in its request.
        using var app = await ConnectAsync(token, "agent", publisherNode);
        Assert.Equal(consumer.Value, app.ResponseStream.Current.Hello.ConsumerId);
        Assert.Equal(user.SpaceId, app.ResponseStream.Current.Hello.ResolvedSpaceId);
        var pending = await RequestAsync(app, "files");
        Assert.Equal(Payload.AccessPending, pending.PayloadCase);

        using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);
        var requests = JsonDocument.Parse(await owner.GetStringAsync("/api/access-requests")).RootElement;
        Assert.Contains(consumer.Value, requests.GetRawText());
        Assert.DoesNotContain("somebody-else", requests.GetRawText());
        (await owner.PostAsync($"/api/access-requests/{pending.AccessPending.AccessRequestId}/approve", null))
            .EnsureSuccessStatusCode();

        var opened = await RequestAsync(app, "files");
        Assert.Equal(Payload.SessionOpened, opened.PayloadCase);
        Assert.True(opened.SessionOpened.PeerSupportsE2E);
        var session = opened.SessionOpened.SessionId;

        // The key exchange carries the same identity to the publisher, and frames flow both ways.
        await app.RequestStream.WriteAsync(new() { E2EKeyOffer = new() { SessionId = session, AgentClientId = "somebody-else" } });
        var offer = await ReadAsync(publisher);
        Assert.Equal(consumer.Value, offer.E2EKeyOffer.AgentClientId);
        await app.RequestStream.WriteAsync(new() { Frame = Frame(session, "from the app") });
        Assert.Equal("from the app", (await ReadAsync(publisher)).Frame.Ciphertext.ToStringUtf8());
        await publisher.RequestStream.WriteAsync(new() { Frame = Frame(session, "from the server") });
        Assert.Equal("from the server", (await ReadAsync(app)).Frame.Ciphertext.ToStringUtf8());

        // The hub's own MCP endpoint binds the same identity to the same place, so one permission
        // serves both.
        Assert.Equal(SessionAdmission.AggregatorSentinelNodeId,
            (await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value).GetAsync()).NodeId);
    }

    [Fact]
    public async Task AnApp_CannotPublishServers_NorReachAnUnknownOne()
    {
        var user = await SeedAsync();
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);

        Assert.Equal(Payload.AccessDenied, (await HelloAsync(fixture.Factory, token, "publisher")).Answer);
        Assert.Equal(Payload.AccessDenied, (await HelloAsync(fixture.Factory, token, "")).Answer);

        using var app = await ConnectAsync(token, "agent");
        await app.RequestStream.WriteAsync(new() { PublishMcpServer = new() { DisplayName = "mine", Command = "sh" } });
        Assert.Equal(Payload.AccessDenied, (await ReadAsync(app)).PayloadCase);
        Assert.Equal(Payload.AccessDenied, (await RequestAsync(app, "missing")).PayloadCase);
    }

    [Fact]
    public async Task AskingAgainAboutADeniedRequest_IsRefused_AndMakesNoNewOne()
    {
        var user = await SeedAsync();
        var publisherNode = NodeId.New().Value;
        using var publisher = await ConnectAsync(await fixture.IssueCliTokenAsync(user.UserId), "publisher", publisherNode);
        await SyncAsync(publisher, publisherNode, "files");
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);
        using var app = await ConnectAsync(token, "agent");
        using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);

        var waitingFor = (await RequestAsync(app, "files")).AccessPending.AccessRequestId;
        // While the owner has not decided, it stays the same request.
        Assert.Equal(waitingFor, (await RequestAsync(app, "files", waitingFor)).AccessPending.AccessRequestId);
        (await owner.PostAsync($"/api/access-requests/{waitingFor}/deny", null)).EnsureSuccessStatusCode();

        Assert.Equal(Payload.AccessDenied, (await RequestAsync(app, "files", waitingFor)).PayloadCase);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            Assert.Equal(waitingFor, (await db.AccessRequests.SingleAsync(r => r.SpaceId == user.SpaceId)).Id);
        }

        // The id of a request that is not its own changes nothing.
        Assert.Equal(Payload.AccessPending, (await RequestAsync(app, "files", "unknown")).PayloadCase);
    }

    [Fact]
    public async Task AnEncryptedOnlyServer_IsForAppsAtTheGateway_AndNotForTheHubsOwnEndpoint()
    {
        var user = await SeedAsync();
        var publisherNode = NodeId.New().Value;
        using var publisher = await ConnectAsync(await fixture.IssueCliTokenAsync(user.UserId), "publisher", publisherNode);
        await SyncAsync(publisher, publisherNode, "files", encryptedOnly: true);
        var (token, consumer) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);
        using var app = await ConnectAsync(token, "agent");
        using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);
        var pending = await RequestAsync(app, "files");
        (await owner.PostAsync($"/api/access-requests/{pending.AccessPending.AccessRequestId}/approve", null))
            .EnsureSuccessStatusCode();

        // The permission is the same for both ways in, but one of them ends in the hub.
        Assert.Equal(Payload.SessionOpened, (await RequestAsync(app, "files")).PayloadCase);
        Assert.Empty(await DiscoverAsync());
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var server = (await fixture.ClusterClient.GetGrain<ISpaceGrain>(user.SpaceId).ListMcpServersAsync()).Single();
            var atTheHub = new ConsumerPrincipal(consumer, new(user.SpaceId), ConnectionId.New(),
                SessionAdmission.AggregatorSentinelNodeId, null, ConsumerBindPolicy.ServerMinted);
            var denied = Assert.IsType<AdmissionResult.Denied>(await scope.ServiceProvider
                .GetRequiredService<ISessionAdmission>().AdmitAsync(server.Id, atTheHub, default));
            Assert.Contains("korat connect", denied.Reason);
        }
        Assert.True(await EncryptedOnlyAsync());

        // Publishing it again without the setting brings it back, with the same permission.
        await SyncAsync(publisher, publisherNode, "files");
        Assert.True(Assert.Single(await DiscoverAsync()).Granted);
        Assert.False(await EncryptedOnlyAsync());

        async Task<IReadOnlyList<Korat.Cloud.Mcp.Space.BackendServer>> DiscoverAsync()
        {
            using var scope = fixture.Factory.Services.CreateScope();
            return await Korat.Cloud.Mcp.Space.SpaceServerDiscovery.DiscoverAsync(fixture.ClusterClient,
                scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>(),
                new(user.SpaceId), consumer, default);
        }

        async Task<bool> EncryptedOnlyAsync() =>
            JsonDocument.Parse(await owner.GetStringAsync("/api/space")).RootElement
                .GetProperty("mcpServers")[0].GetProperty("encryptedOnly").GetBoolean();
    }

    [Fact]
    public async Task TheOwner_SeesWhichSessionsThePublisherEncrypts()
    {
        var user = await SeedAsync();
        var publisherNode = NodeId.New().Value;
        using var publisher = await ConnectAsync(await fixture.IssueCliTokenAsync(user.UserId), "publisher", publisherNode);
        await SyncAsync(publisher, publisherNode, "files");
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);
        using var app = await ConnectAsync(token, "agent");
        using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);
        var pending = await RequestAsync(app, "files");
        (await owner.PostAsync($"/api/access-requests/{pending.AccessPending.AccessRequestId}/approve", null))
            .EnsureSuccessStatusCode();
        var plain = (await RequestAsync(app, "files")).SessionOpened.SessionId;
        var encrypted = (await RequestAsync(app, "files")).SessionOpened.SessionId;

        // An app cannot claim it: only the publisher's signed answer counts.
        await app.RequestStream.WriteAsync(new() { E2EKeyAnswer = Answer(plain) });
        await publisher.RequestStream.WriteAsync(new() { E2EKeyAnswer = Answer(encrypted) });
        Assert.Equal(encrypted, (await ReadAsync(app)).E2EKeyAnswer.SessionId);
        Assert.Equal((false, true), (await EncryptedAsync(plain), await EncryptedAsync(encrypted)));

        // It stays in the history after the session ends.
        await app.RequestStream.WriteAsync(new() { CloseSession = new() { SessionId = encrypted } });
        Assert.Equal(encrypted, (await ReadAsync(publisher)).CloseSession.SessionId);
        for (var left = 50; (await SessionAsync(encrypted)).GetProperty("endedAt").ValueKind == JsonValueKind.Null; left--)
        {
            Assert.True(left > 0, "The session never ended.");
            await Task.Delay(100);
        }
        Assert.True(await EncryptedAsync(encrypted));

        static E2eKeyAnswer Answer(string session) =>
            new() { SessionId = session, IdentitySignature = ByteString.CopyFromUtf8("signature") };

        async Task<JsonElement> SessionAsync(string session) =>
            JsonDocument.Parse(await owner.GetStringAsync("/api/sessions")).RootElement.EnumerateArray()
                .Single(s => s.GetProperty("id").GetRawText().Contains(session));

        async Task<bool> EncryptedAsync(string session) => (await SessionAsync(session)).GetProperty("encrypted").GetBoolean();
    }

    [Fact]
    public async Task ATokenForAnotherAddress_IsRefused()
    {
        var user = await SeedAsync();
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId);

        Assert.Equal(Payload.AccessDenied, (await HelloAsync(fixture.Factory, token, "agent")).Answer);
    }

    [Fact]
    public async Task RevokingTheApp_EndsItsStreamAndItsSession_AndNothingElse()
    {
        var user = await SeedAsync();
        var publisherNode = NodeId.New().Value;
        using var publisher = await ConnectAsync(await fixture.IssueCliTokenAsync(user.UserId), "publisher", publisherNode);
        await SyncAsync(publisher, publisherNode, "files");
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);
        using var app = await ConnectAsync(token, "agent");
        using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);
        var pending = await RequestAsync(app, "files");
        (await owner.PostAsync($"/api/access-requests/{pending.AccessPending.AccessRequestId}/approve", null))
            .EnsureSuccessStatusCode();
        var session = (await RequestAsync(app, "files")).SessionOpened.SessionId;

        var consent = JsonDocument.Parse(await owner.GetStringAsync("/api/oauth/consents")).RootElement[0].GetProperty("id");
        Assert.Equal(HttpStatusCode.NoContent,
            (await owner.PostAsync($"/api/oauth/consents/{consent.GetString()}/revoke", null)).StatusCode);

        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(app));
        Assert.Equal(session, (await ReadAsync(publisher)).CloseSession.SessionId);
        Assert.Equal(Payload.AccessDenied, (await HelloAsync(fixture.Factory, token, "agent")).Answer);
    }

    [Theory]
    [InlineData("consent revoked on another instance")]
    [InlineData("account suspended")]
    public async Task AccessLostWithoutThisInstanceBeingTold_EndsTheStreamAtTheNextRecheck(string how)
    {
        await using var factory = fixture.Factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions
                .AddInMemoryCollection(c, new Dictionary<string, string?>
                {
                    ["Korat:Cloud:CredentialRecheckSeconds"] = "0.2",
                })));
        var user = await SeedAsync();
        var (token, _) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, user.UserId, user.SpaceId, sharedAddress: true);
        var (answer, app) = await HelloAsync(factory, token, "agent");
        using var _ = app;
        Assert.Equal(Payload.Hello, answer);
        await Task.Delay(500);
        await app.RequestStream.WriteAsync(new() { Heartbeat = new() });
        Assert.Equal(Payload.HeartbeatAck, (await ReadAsync(app)).PayloadCase);

        if (how == "account suspended")
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            var row = await db.Users.SingleAsync(u => u.Id == user.UserId);
            db.Entry(row).CurrentValues.SetValues(row with { Status = UserStatus.Suspended });
            await db.SaveChangesAsync();
        }
        else
        {
            using var owner = await fixture.CreateAuthenticatedClientAsync(user.UserId);
            var consent = JsonDocument.Parse(await owner.GetStringAsync("/api/oauth/consents")).RootElement[0].GetProperty("id");
            (await owner.PostAsync($"/api/oauth/consents/{consent.GetString()}/revoke", null)).EnsureSuccessStatusCode();
        }

        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(app));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private Task<KoratIntegrationFixture.SeededUser> SeedAsync() =>
        fixture.SeedUserAsync($"app-stream-{Guid.NewGuid():N}@example.com", "App Stream");

    private static RelayFrame Frame(string session, string text) =>
        new() { SessionId = session, SequenceNumber = 1, Ciphertext = ByteString.CopyFromUtf8(text) };

    private static async Task<(Payload Answer, Call Call)> HelloAsync(
        WebApplicationFactory<Program> factory, string token, string kind, string? node = null)
    {
        var call = GrpcTestClient.Create(factory).Connect(GrpcTestClient.BearerCallOptions(token));
        var hello = new NodeHello { NodeId = node ?? NodeId.New().Value, DisplayName = kind, NodeKind = kind };
        hello.Capabilities.Add("e2e-v1");
        await call.RequestStream.WriteAsync(new() { Hello = hello });
        return ((await ReadAsync(call)).PayloadCase, call);
    }

    private async Task<Call> ConnectAsync(string token, string kind, string? node = null)
    {
        var (answer, call) = await HelloAsync(fixture.Factory, token, kind, node);
        Assert.Equal(Payload.Hello, answer);
        return call;
    }

    private static async Task SyncAsync(Call publisher, string node, string server, bool encryptedOnly = false)
    {
        var sync = new SyncMcpServers { NodeId = node };
        sync.Servers.Add(new ServerDesc { DisplayName = server, Transport = "stdio", Command = "echo", EncryptedOnly = encryptedOnly });
        await publisher.RequestStream.WriteAsync(new() { SyncMcpServers = sync });
        Assert.Equal(server, (await ReadAsync(publisher)).PublishMcpServerAck.DisplayName);
    }

    private static async Task<GatewayToNodeMessage> RequestAsync(Call app, string server, string waitingFor = "")
    {
        await app.RequestStream.WriteAsync(new()
        {
            RequestSession = new()
            {
                RequestId = Guid.NewGuid().ToString("N"), AgentClientId = "somebody-else",
                ServerName = server, AccessRequestId = waitingFor,
            }
        });
        return await ReadAsync(app);
    }

    private static async Task<GatewayToNodeMessage> ReadAsync(Call call)
    {
        Assert.True(await call.ResponseStream.MoveNext(default).WaitAsync(Limit));
        return call.ResponseStream.Current;
    }

    private static async Task<StatusCode> EndAsync(Call call) =>
        (await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await call.ResponseStream.MoveNext(default).WaitAsync(Limit)) { }
        })).StatusCode;
}
