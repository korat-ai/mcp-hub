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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Core.Internal;
using Orleans.Runtime;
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
    public async Task DisableWhoseSessionCloseFails_SaysSo_AndRepeatingItFinishes()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        string[] sessions = [await OpenSessionAsync(agent, r), await OpenSessionAsync(agent, r)];

        SaveFailureInjector.FailNextSaves(sessions[0]);
        using var first = await SwitchAsync(http, r, "disable");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var problem = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("teardown_incomplete", problem.GetProperty("code").GetString());
        // The server is disabled all the same, and the unconfirmed session carries nothing more.
        Assert.Equal(McpServerStatus.Disabled, (await r.Space.ListMcpServersAsync()).Single().Status);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(sessions[1]));
        await agent.RequestStream.WriteAsync(FrameMessage(sessions[0], 1, 10));
        foreach (var _ in sessions)
            Assert.Equal(nameof(SessionCloseReason.ServerDisabled), (await NextAsync(publisher))?.CloseSession?.Reason);
        Assert.Null(await NextAsync(publisher, 500));

        using var second = await SwitchAsync(http, r, "disable");

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(sessions[0]));

        // The server was switched off once, and the report says how that went.
        using var third = await SwitchAsync(http, r, "disable");
        Assert.Equal(HttpStatusCode.NoContent, third.StatusCode);
        var report = Assert.Single(await ReportsAsync(r, "mcp_server.disable"));
        Assert.Equal(1, report.GetProperty("terminatedSessions").GetInt32());
        Assert.Equal(1, report.GetProperty("unconfirmedSessions").GetInt32());
    }

    [Fact]
    public async Task DisablingOneServer_LeavesTheOtherSessionsOfTheAppAlone()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var neighbour = (await r.Space.PublishMcpServerAsync(r.Publisher, "neighbour", "echo", "y"))!;
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, neighbour.Id, r.Agent);
        await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
        var closed = await OpenSessionAsync(agent, r);
        var open = await OpenSessionAsync(agent, r with { Server = neighbour });

        Assert.Equal(HttpStatusCode.NoContent, (await SwitchAsync(http, r, "disable")).StatusCode);

        Assert.Equal(closed, (await NextAsync(publisher))?.CloseSession?.SessionId);
        await agent.RequestStream.WriteAsync(FrameMessage(open, 1, 10));
        Assert.Equal(open, (await NextAsync(publisher))?.Frame?.SessionId);
        Assert.Equal(SessionStatus.Active, await StoredSessionStatusAsync(open));
        Assert.All(await r.Space.ListGrantsAsync(), grant => Assert.Equal(GrantStatus.Active, grant.Status));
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

    [Theory]
    [InlineData(true)] // the runtime declares the same definition again
    [InlineData(false)] // or has already moved on to another one
    public async Task RedefinitionThatFailsToSuspend_IsFinishedAndReportedFromItsStart(bool same)
    {
        var r = await SeedAsync();
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        var session = await OpenSessionAsync(agent, r);

        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, r.Server.DisplayName, "bash", "new"));

        await DeclareAsync(publisher, same ? "bash" : "zsh", "new");

        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
        Assert.Equal(SessionStatus.Closed, await StoredSessionStatusAsync(session));
        var current = (await r.Space.ListMcpServersAsync()).Single();
        var report = Assert.Single(await RedefinitionReportsAsync(r));
        Assert.Equal("echo", report.GetProperty("previousCommand").GetString());
        Assert.Equal("x", report.GetProperty("previousArguments").GetString());
        Assert.Equal(r.Grant.ApprovedDefinitionDigest, report.GetProperty("previousDigest").GetString());
        Assert.Equal(same ? "bash" : "zsh", report.GetProperty("newCommand").GetString());
        Assert.Equal(McpServerDefinition.Digest(current), report.GetProperty("newDigest").GetString());
        AssertSessions(report, requested: 1, terminated: 1, unconfirmed: 0);
    }

    [Fact]
    public async Task RedefinitionWithoutHistory_IsReportedAsUnknown_NotAsUnchanged()
    {
        var r = await SeedAsync();
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, r.Server.DisplayName, "bash", "new"));
        // A record written before the history was kept.
        await fixture.ClusterClient.GetGrain<IMcpServerGrain>(r.Server.Id.Value)
            .AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            var record = await db.McpServers.SingleAsync(s => s.Id == r.Server.Id.Value);
            (record.PreviousLaunchCommand, record.PreviousLaunchArguments) = (null, null);
            await db.SaveChangesAsync();
        }

        await DeclareAsync(publisher, "bash", "new");

        var report = Assert.Single(await RedefinitionReportsAsync(r));
        foreach (var unknown in new[] { "previousCommand", "previousArguments", "previousDigest" })
            Assert.Equal(JsonValueKind.Null, report.GetProperty(unknown).ValueKind);
        Assert.Equal("bash", report.GetProperty("newCommand").GetString());
    }

    [Fact]
    public async Task ApprovalForTheNewDefinition_SurvivesTheRetry()
    {
        var r = await SeedAsync();
        SaveFailureInjector.FailNextSaves(r.Grant.Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, r.Server.DisplayName, "bash", "new"));
        var other = ConsumerId.New();
        var node = NodeId.New();
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(other.Value).RegisterAsync(r.SpaceId, node, "agent");
        var request = await r.Space.CreateAccessRequestAsync(other, r.Server.Id, node);
        var approved = await r.Space.ApproveAccessRequestAsync(request.Id, r.User);

        await r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, r.Server.DisplayName, "bash", "new");

        var grants = await r.Space.ListGrantsAsync();
        Assert.Equal(GrantStatus.Revoked, grants.Single(g => g.Id == r.Grant.Id).Status);
        Assert.Equal(GrantStatus.Active, grants.Single(g => g.Id == approved.Id).Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Redefinition_ReportsOnlyConfirmedSessionsAsClosed(int unconfirmed)
    {
        var r = await SeedAsync();
        using var publisher = await ConnectAsync(r.Publisher, r.Token, "publisher");
        using var agent = await ConnectAsync(r.Agent, r.Token, "agent");
        string[] sessions = [await OpenSessionAsync(agent, r), await OpenSessionAsync(agent, r)];
        foreach (var session in sessions.Take(unconfirmed))
            SaveFailureInjector.FailNextSaves(session);

        await DeclareAsync(publisher, "bash", "new");

        // The permission is gone either way.
        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
        AssertSessions(Assert.Single(await RedefinitionReportsAsync(r)),
            requested: 2, terminated: 2 - unconfirmed, unconfirmed);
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

    /// <summary>Declares the server through the gateway, which also writes the audit event.</summary>
    private async Task DeclareAsync(Call publisher, string command, string argument)
    {
        await publisher.RequestStream.WriteAsync(new NodeToGatewayMessage
        {
            PublishMcpServer = new PublishMcpServer
            {
                RequestId = "declare", DisplayName = "fs", Command = command, Args = { argument }
            }
        });
        while (await NextAsync(publisher, 15000) is { } message)
            if (message.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.PublishMcpServerAck)
                return;
        Assert.Fail("The declaration was not acknowledged.");
    }

    private Task<JsonElement[]> RedefinitionReportsAsync(Rig r) => ReportsAsync(r, "mcp_server.redefine");

    private async Task<JsonElement[]> ReportsAsync(Rig r, string action)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var details = await scope.ServiceProvider.GetRequiredService<KoratDbContext>().AuditEvents
            .Where(e => e.TargetId == r.Server.Id.Value && e.Action == action)
            .OrderBy(e => e.Seq)
            .Select(e => e.DetailsJson!).ToArrayAsync();
        return [.. details.Select(json => JsonDocument.Parse(json).RootElement)];
    }

    private static void AssertSessions(JsonElement report, int requested, int terminated, int unconfirmed)
    {
        Assert.Equal(requested, report.GetProperty("requestedSessions").GetInt32());
        Assert.Equal(terminated, report.GetProperty("terminatedSessions").GetInt32());
        Assert.Equal(unconfirmed, report.GetProperty("unconfirmedSessions").GetInt32());
    }

    private static Task<HttpResponseMessage> RevokeAsync(HttpClient http, Rig r) =>
        http.PostAsync($"/api/grants/{r.Grant.Id.Value}/revoke", null);

    private static Task<HttpResponseMessage> SwitchAsync(HttpClient http, Rig r, string action) =>
        http.PostAsync($"/api/mcp-servers/{r.Server.Id.Value}/{action}", null);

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
