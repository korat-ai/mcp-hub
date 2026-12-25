using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.Extensions.DependencyInjection;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;
using McpServer = Korat.Domain.Entities.McpServer;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Taking access away must survive a failure half-way: what the console shows is what the database
/// holds, a retry finishes the job, and no session outlives its permission.
/// </summary>
public sealed class AccessRevocationResilienceTests(KoratIntegrationFixture fixture)
    : IClassFixture<KoratIntegrationFixture>
{
    [Fact]
    public async Task RevokeThatFailsToSave_IsNotShownAsRevoked_AndTheRetryClosesTheLiveSession()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(async () => (await RevokeAsync(http, r)).EnsureSuccessStatusCode());

        Assert.Equal(GrantStatus.Active, (await r.Space.ListGrantsAsync()).Single().Status);

        Assert.Equal(HttpStatusCode.NoContent, (await RevokeAsync(http, r)).StatusCode);

        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(session));
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r));

        // The old session no longer carries anything.
        await agent.RequestStream.WriteAsync(FrameMessage(session, 1, 10));
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, (await NextAsync(publisher))?.PayloadCase);
        Assert.Null(await NextAsync(publisher, 500));
    }

    [Fact]
    public async Task RevokeWhoseSessionCloseFails_SaysSo_AndRepeatingItFinishes()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        SaveFailureInjector.FailNextSaves(session);
        using var first = await RevokeAsync(http, r);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var problem = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("teardown_incomplete", problem.GetProperty("code").GetString());
        // Unconfirmed in the database, but already cut off from the relay.
        await agent.RequestStream.WriteAsync(FrameMessage(session, 1, 10));
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, (await NextAsync(publisher))?.PayloadCase);
        Assert.Null(await NextAsync(publisher, 500));

        using var second = await RevokeAsync(http, r);

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(session));
    }

    [Fact]
    public async Task DeleteThatFailsHalfWay_IsFinishedByTheRetry()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            (await http.DeleteAsync($"/api/mcp-servers/{r.Server.Id.Value}")).EnsureSuccessStatusCode());
        Assert.Contains(await r.Space.ListMcpServersAsync(), s => s.Id == r.Server.Id);

        Assert.Equal(HttpStatusCode.NoContent,
            (await http.DeleteAsync($"/api/mcp-servers/{r.Server.Id.Value}")).StatusCode);

        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(session));
        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
    }

    [Fact]
    public async Task ApproveThatFailsToSave_LeavesTheRequestPending()
    {
        var r = await SeedAsync(approve: false);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");

        SaveFailureInjector.FailNextSaves(r.Request.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(() => r.Space.ApproveAccessRequestAsync(r.Request.Id, r.User));

        Assert.Equal(AccessRequestStatus.Pending, (await r.Space.ListAccessRequestsAsync()).Single().Status);
        Assert.Empty(await r.Space.ListGrantsAsync());

        await r.Space.ApproveAccessRequestAsync(r.Request.Id, r.User);
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r));
    }

    [Fact]
    public async Task RedefinitionThatFailsToSuspend_IsFinishedByTheNextDeclaration()
    {
        var r = await SeedAsync();
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, r.Server.DisplayName, "bash", "-c new"));

        var retry = await r.Space.PublishMcpServerWithOutcomeAsync(
            r.Publisher, r.Server.DisplayName, "bash", "-c new");

        Assert.NotNull(retry.Redefinition);
        Assert.Contains(new SessionId(session), retry.Redefinition!.SessionsToTerminate);
        Assert.Equal("echo", retry.Redefinition.PreviousCommand);
        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
    }

    [Fact]
    public async Task SessionOverItsPayloadLimit_IsClosedForGood()
    {
        var r = await SeedAsync();
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        // Fill the session up to its hard limit without sending 256 MB through the test server.
        var routing = fixture.Factory.Services.GetRequiredService<Korat.Cloud.Gateways.SessionRoutingTable>();
        routing.RecordPayloadForTest(new SessionId(session), Korat.Domain.Entities.PayloadLimitPolicy.DefaultSessionHardLimitBytes);
        await agent.RequestStream.WriteAsync(FrameMessage(session, 1, 10));

        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.PayloadLimitExceeded, (await NextAsync(agent))?.PayloadCase);
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, (await NextAsync(agent))?.PayloadCase);
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, (await NextAsync(publisher))?.PayloadCase);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(session));

        // A sender that ignores the notice must not get a fresh allowance.
        await agent.RequestStream.WriteAsync(FrameMessage(session, 2, 10));
        Assert.Null(await NextAsync(publisher, 500));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private sealed record Rig(ISpaceGrain Space, SpaceId SpaceId, UserId User, string Token, NodeId Publisher,
        NodeId Agent, ConsumerId Consumer, McpServer Server, Korat.Domain.Entities.AccessRequest Request, Grant Grant);

    private async Task<Rig> SeedAsync(bool approve = true)
    {
        var u = await fixture.SeedUserAsync($"revocation-{Guid.NewGuid():N}@example.com", "Revocation");
        var token = await fixture.IssueCliTokenAsync(u.UserId);
        var spaceId = new SpaceId(u.SpaceId);
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(u.SpaceId);
        var publisher = NodeId.New();
        var agent = NodeId.New();
        var consumer = ConsumerId.New();
        var server = (await space.PublishMcpServerAsync(publisher, "fs", "echo", "x"))!;
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value).RegisterAsync(spaceId, agent, "agent");
        var request = await space.CreateAccessRequestAsync(consumer, server.Id, agent);
        var grant = approve ? await space.ApproveAccessRequestAsync(request.Id, u.UserId) : null!;
        return new(space, spaceId, u.UserId, token, publisher, agent, consumer, server, request, grant);
    }

    private async Task<AdmissionResult> AdmitAsync(Rig r)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISessionAdmission>().AdmitAsync(r.Server.Id,
            new ConsumerPrincipal(r.Consumer, r.SpaceId, ConnectionId.New(), RequestingNodeId: r.Agent,
                AgentId: null, BindPolicy: ConsumerBindPolicy.NodeTofu), CancellationToken.None);
    }

    private static Task<HttpResponseMessage> RevokeAsync(HttpClient http, Rig r) =>
        http.PostAsync($"/api/grants/{r.Grant.Id.Value}/revoke", null);

    private async Task<SessionStatus> StoredSessionStatusAsync(string session)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>();
        return (await repo.GetSessionAsync(new SessionId(session)))!.Status;
    }

    private async Task<Call> ConnectAsync(NodeId node, string token, string kind)
    {
        var call = GrpcTestClient.Create(fixture.Factory).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new NodeToGatewayMessage
        {
            Hello = new NodeHello { NodeId = node.Value, DisplayName = kind, NodeKind = kind }
        });
        Assert.NotNull(await NextAsync(call));
        return call;
    }

    private async Task<string> OpenSessionAsync(Call agent, Rig r)
    {
        await agent.RequestStream.WriteAsync(new NodeToGatewayMessage
        {
            RequestSession = new RequestSession
            {
                RequestId = "r", AgentClientId = r.Consumer.Value, McpServerId = r.Server.Id.Value
            }
        });
        var reply = await NextAsync(agent, 15000);
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.SessionOpened, reply?.PayloadCase);
        return reply!.SessionOpened.SessionId;
    }

    // One pending read per stream: cancelling a read would end the whole call.
    private readonly Dictionary<Call, Task<bool>> _reads = [];

    private async Task<GatewayToNodeMessage?> NextAsync(Call call, int milliseconds = 5000)
    {
        if (!_reads.TryGetValue(call, out var read))
            _reads[call] = read = call.ResponseStream.MoveNext(CancellationToken.None);
        if (await Task.WhenAny(read, Task.Delay(milliseconds)) != read)
            return null;
        _reads.Remove(call);
        return await read ? call.ResponseStream.Current : null;
    }

    private static NodeToGatewayMessage FrameMessage(string session, ulong sequence, int size) => new()
    {
        Frame = new RelayFrame
        {
            SessionId = session, SequenceNumber = sequence, Direction = "client_to_server",
            Ciphertext = ByteString.CopyFrom(new byte[size])
        }
    };
}
