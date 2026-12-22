using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Entities;

namespace Korat.Auth.Tests.SpaceMcp;

public partial class SessionAdmissionCharacterizationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Personal_ReportsTheExactOpenedGrant(bool expected, bool httpCloud)
    {
        var f = new PersonalFixture(httpCloud: httpCloud);

        var result = Assert.IsType<AdmissionResult.Opened>(await f.AdmitAsync(expected));

        Assert.Equal(f.Grant.Id, result.AdmittedGrantId);
        var session = f.Harness.GrainClient.Sessions[result.SessionId.Value].Opened!;
        Assert.Equal(result.AdmittedGrantId, session.GrantId);
        Assert.Equal(f.Server.SpaceId, session.SpaceId);
        Assert.Equal(f.Server.Id, session.McpServerId);
        Assert.Equal(f.Principal.ConsumerId, session.ConsumerId);
        Assert.Equal(f.Principal.AgentConnectionId, session.AgentConnectionId);
        Assert.Equal(SessionStatus.Active, session.Status);
        Assert.NotNull(f.Harness.RoutingTable.GetParticipants(session.Id));
        Assert.False(result.PeerSupportsE2e);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other-id")]
    [InlineData("space")]
    [InlineData("consumer")]
    [InlineData("service")]
    [InlineData("revoked")]
    [InlineData("marked-revoked")]
    [InlineData("unknown-definition")]
    public async Task Personal_ExpectedGrantMustMatchWithoutCreatingARequest(string change)
    {
        var f = new PersonalFixture();
        var otherService = NewServer(f.Server.SpaceId, f.Server.PublisherNodeId);
        f.Harness.Repo.Grant = change switch
        {
            "missing" => null,
            "other-id" => f.NewApproval(),
            "space" => NewGrant(SpaceId.New(), f.Principal.ConsumerId, f.Server, id: f.Grant.Id),
            "consumer" => NewGrant(f.Server.SpaceId, ConsumerId.New(), f.Server, id: f.Grant.Id),
            "service" => NewGrant(f.Server.SpaceId, f.Principal.ConsumerId, otherService, id: f.Grant.Id),
            _ => f.Grant,
        };
        switch (change)
        {
            case "revoked": f.Grant.Status = GrantStatus.Revoked; break;
            case "marked-revoked": f.Grant.RevokedAt = DateTimeOffset.UtcNow; break;
            case "unknown-definition": f.Grant.ApprovedDefinitionDigest = ""; break;
        }

        AssertMemberDenied(await f.AdmitAsync(expected: true));

        Assert.Empty(f.Harness.GrainClient.AgentClients);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Gateways);
        Assert.Empty(f.Harness.GrainClient.Sessions);
        Assert.Equal(0, f.Harness.NodeDir.ReadCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_UnpinnedRequestsStillCreatePendingAccess(bool unknownDefinition)
    {
        var f = new PersonalFixture();
        if (unknownDefinition)
            f.Grant.ApprovedDefinitionDigest = string.Empty;
        else
            f.Harness.Repo.Grant = null;

        Assert.IsType<AdmissionResult.Pending>(await f.AdmitAsync(expected: false));

        Assert.Equal(1, Assert.Single(f.Harness.GrainClient.Spaces).Value.CreateAccessRequestCalls);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Fact]
    public async Task Personal_UnpinnedCurrentDefinitionWithForeignGrantCannotOpen()
    {
        var f = new PersonalFixture();
        f.Harness.Repo.Grant = NewGrant(SpaceId.New(), f.Principal.ConsumerId, f.Server);

        AssertMemberDenied(await f.AdmitAsync(expected: false));

        Assert.Empty(f.Harness.GrainClient.AgentClients);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_ReplacementDuringConsumerLookupDoesNotBindOrOpen(bool expected)
    {
        var f = new PersonalFixture();
        var barrier = new AdmissionBarrier();
        var grain = new FakeAgentClientGrain(f.Principal.ConsumerId.Value) { BeforeGetAsync = barrier.PauseAsync };
        f.Harness.GrainClient.AgentClients[f.Principal.ConsumerId.Value] = grain;

        var task = f.AdmitAsync(expected);
        try
        {
            await barrier.WaitAsync();
            f.Harness.Repo.Grant = f.NewApproval();
        }
        finally { barrier.Release(); }

        AssertMemberDenied(await task);
        Assert.True(string.IsNullOrEmpty(grain.State.NodeId.Value));
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Gateways);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Fact]
    public async Task Personal_BoundConsumerFromAnotherSpaceCannotOpen()
    {
        var f = new PersonalFixture();
        var otherSpace = SpaceId.New();
        var grain = new FakeAgentClientGrain(f.Principal.ConsumerId.Value);
        await grain.RegisterAsync(otherSpace, SessionAdmission.AggregatorSentinelNodeId, "synthetic-consumer");
        f.Harness.GrainClient.AgentClients[f.Principal.ConsumerId.Value] = grain;

        AssertMemberDenied(await f.AdmitAsync(expected: true));

        Assert.Equal(otherSpace, grain.State.SpaceId);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Gateways);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_ReplacementDuringWakeDoesNotOpen(bool expected)
    {
        var f = new PersonalFixture(apnsConfigured: true);
        var node = f.Harness.NodeDir.GetOrAdd(f.Server.PublisherNodeId.Value);
        node.Status = NodeStatus.Offline;
        node.PushToken = f.Server.PublisherNodeId.Value;
        var barrier = new AdmissionBarrier();
        f.Harness.NodeDir.BeforeWakeAsync = barrier.PauseAsync;

        var task = f.AdmitAsync(expected);
        try
        {
            await barrier.WaitAsync();
            f.Harness.Repo.Grant = f.NewApproval();
        }
        finally { barrier.Release(); }

        AssertMemberDenied(await task);
        Assert.Equal(1, f.Harness.NodeDir.WakeCalls);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Gateways);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_ReplacementDuringGatewayAssignmentDoesNotOpen(bool expected)
    {
        var f = new PersonalFixture(httpCloud: true);
        var barrier = new AdmissionBarrier();
        f.Harness.GrainClient.Gateways["admission-test-gateway"] = new FakeGatewayGrain { BeforeAssignAsync = barrier.PauseAsync };

        var task = f.AdmitAsync(expected);
        try
        {
            await barrier.WaitAsync();
            f.Harness.Repo.Grant = f.NewApproval();
        }
        finally { barrier.Release(); }

        AssertMemberDenied(await task);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Empty(f.Harness.GrainClient.Sessions);
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("withdrawal")]
    [InlineData("definition")]
    [InlineData("disabled")]
    [InlineData("unasserted")]
    [InlineData("publisher")]
    [InlineData("lookup-failure")]
    [InlineData("caller-cancellation")]
    [InlineData("lost-open-response")]
    public async Task Personal_PostOpenChangeClosesOnlyTheUnreturnedSession(string interruption)
    {
        var f = new PersonalFixture(httpCloud: true);
        var otherServer = NewServer(f.Server.SpaceId, NodeId.New());
        var otherGrant = NewGrant(otherServer.SpaceId, f.Principal.ConsumerId, otherServer);
        f.Harness.Repo.Server = otherServer;
        f.Harness.Repo.Grant = otherGrant;
        var independent = Assert.IsType<AdmissionResult.Opened>(await f.Harness.Admission.AdmitAsync(otherServer.Id,
            f.Principal with { ExpectedGrantId = otherGrant.Id, AgentConnectionId = ConnectionId.New() }, CancellationToken.None));
        f.Harness.Repo.Server = f.Server;
        f.Harness.Repo.Grant = f.Grant;

        var barrier = new AdmissionBarrier();
        using var cancellation = new CancellationTokenSource();
        f.Harness.GrainClient.AfterSessionOpenAsync = async _ =>
        {
            await barrier.PauseAsync();
            if (interruption == "lost-open-response") throw new InvalidOperationException("synthetic lost response");
        };

        var task = f.AdmitAsync(expected: true, ct: cancellation.Token);
        FakeSessionGrain attempt;
        try
        {
            await barrier.WaitAsync();
            attempt = Assert.Single(f.Harness.GrainClient.Sessions.Values, s => s.Opened!.GrantId == f.Grant.Id);
            Assert.Null(f.Harness.RoutingTable.GetParticipants(attempt.Opened!.Id));
            switch (interruption)
            {
                case "replacement": f.Harness.Repo.Grant = f.NewApproval(); break;
                case "withdrawal": f.Harness.Repo.Grant = null; break;
                case "definition":
                    f.Server.RemoteUrl = "https://changed.invalid/mcp";
                    f.Grant.ApprovedDefinitionDigest = McpServerDefinition.Digest(f.Server);
                    break;
                case "disabled": f.Server.Status = McpServerStatus.Disabled; break;
                case "unasserted": f.Server.IsAsserted = false; break;
                case "publisher":
                    var changed = NewServer(f.Server.SpaceId, NodeId.New(), id: f.Server.Id);
                    changed.Transport = f.Server.Transport;
                    changed.RemoteUrl = f.Server.RemoteUrl;
                    changed.AuthMode = f.Server.AuthMode;
                    Assert.Equal(f.Grant.ApprovedDefinitionDigest, McpServerDefinition.Digest(changed));
                    f.Harness.Repo.Server = changed;
                    break;
                case "lookup-failure": f.Harness.Repo.ActiveGrantFailure = new InvalidOperationException("synthetic lookup failure"); break;
                case "caller-cancellation": cancellation.Cancel(); break;
            }
        }
        finally { barrier.Release(); }

        switch (interruption)
        {
            case "caller-cancellation": await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); break;
            case "lost-open-response": await Assert.ThrowsAsync<InvalidOperationException>(() => task); break;
            default: AssertMemberDenied(await task); break;
        }

        Assert.Equal(1, attempt.CloseCalls);
        Assert.Equal(SessionStatus.Closed, attempt.Opened!.Status);
        Assert.Equal(SessionCloseReason.Revoked, attempt.Opened.CloseReason);
        Assert.Null(f.Harness.RoutingTable.GetParticipants(attempt.Opened.Id));
        var otherSession = f.Harness.GrainClient.Sessions[independent.SessionId.Value];
        Assert.Equal(SessionStatus.Active, otherSession.Opened!.Status);
        Assert.Equal(0, otherSession.CloseCalls);
        Assert.NotNull(f.Harness.RoutingTable.GetParticipants(independent.SessionId));
        Assert.Empty(f.Harness.GrainClient.Spaces);
    }

    private sealed class PersonalFixture
    {
        public PersonalFixture(bool apnsConfigured = false, bool httpCloud = false)
        {
            Server = NewServer(SpaceId.New(), httpCloud ? new NodeId(string.Empty) : NodeId.New());
            if (httpCloud)
            {
                Server.Transport = McpServerTransports.HttpCloud;
                Server.AuthMode = McpServerAuthModes.None;
                Server.RemoteUrl = "https://synthetic.invalid/mcp";
            }
            var consumer = new ConsumerId("cagg_" + Guid.NewGuid().ToString("N")[..20]);
            Principal = new ConsumerPrincipal(consumer, Server.SpaceId, ConnectionId.New(), SessionAdmission.AggregatorSentinelNodeId,
                null, ConsumerBindPolicy.ServerMinted);
            Grant = NewApproval();
            Harness = new Harness(apnsConfigured);
            Harness.Repo.Server = Server;
            Harness.Repo.Grant = Grant;
        }

        public McpServer Server { get; }
        public ConsumerPrincipal Principal { get; }
        public Grant Grant { get; }
        public Harness Harness { get; }

        public Grant NewApproval() => NewGrant(Server.SpaceId, Principal.ConsumerId, Server);

        public Task<AdmissionResult> AdmitAsync(bool expected, CancellationToken ct = default) =>
            Harness.Admission.AdmitAsync(Server.Id,
                Principal with { ExpectedGrantId = expected ? Grant.Id : null }, ct);
    }
}
