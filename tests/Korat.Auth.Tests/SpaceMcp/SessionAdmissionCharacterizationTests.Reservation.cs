using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;

namespace Korat.Auth.Tests.SpaceMcp;

public partial class SessionAdmissionCharacterizationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_ReservationCompletesBeforePublisherWakeOrOpen(bool httpCloud)
    {
        var f = new MemberFixture(apnsConfigured: true, httpCloud: httpCloud);
        SetPublisherOffline(f);
        var barrier = new AdmissionBarrier();
        f.Policy.BeforeReservationCommitAsync = barrier.PauseAsync;
        f.Harness.NodeDir.OnRead = () => Assert.Single(f.Policy.Reservations);
        f.Harness.NodeDir.BeforeWakeAsync = () =>
        {
            Assert.Single(f.Policy.Reservations);
            return Task.CompletedTask;
        };
        f.Harness.GrainClient.AfterSessionOpenAsync = session =>
        {
            Assert.Equal(session.Id, Assert.Single(f.Policy.Reservations).SessionId);
            return Task.CompletedTask;
        };

        var admission = f.AdmitAsync();
        try
        {
            await barrier.WaitAsync();
            Assert.False(admission.IsCompleted);
            Assert.Empty(f.Policy.Reservations);
            AssertNoPublisherOrSession(f);
        }
        finally { barrier.Release(); }

        var opened = Assert.IsType<AdmissionResult.Opened>(await admission);
        Assert.Equal(new BackendReservation(f.Pin, f.Principal.ConsumerId, f.Principal.MemberHandle!, opened.SessionId,
            f.Server.PublisherNodeId, f.Server.Transport, McpServerDefinition.Digest(f.Server)),
            Assert.Single(f.Policy.Reservations));
        Assert.Equal(1, f.Policy.ReservationCalls);
        Assert.Equal(httpCloud ? 0 : 1, f.Harness.NodeDir.WakeCalls);
        Assert.Equal(httpCloud, f.Harness.NodeDir.ReadCalls == 0);
    }

    [Theory]
    [InlineData("denied", false)]
    [InlineData("write-error", false)]
    [InlineData("write-canceled", false)]
    [InlineData("unconfirmed-commit", true)]
    [InlineData("caller-canceled-during-commit", true)]
    public async Task Member_WithoutConfirmedReservationDoesNotContactPublisherOrOpen(string outcome, bool recorded)
    {
        var f = new MemberFixture(apnsConfigured: true);
        SetPublisherOffline(f);
        using var cancellation = new CancellationTokenSource();
        switch (outcome)
        {
            case "denied":
                f.Policy.RejectReservation = true;
                break;
            case "write-error":
                f.Policy.ReservationFailure = new InvalidOperationException("synthetic write failure");
                break;
            case "write-canceled":
                f.Policy.ReservationFailure = new OperationCanceledException("synthetic reservation cancellation");
                break;
            case "unconfirmed-commit":
                f.Policy.AfterReservationCommitAsync = () => throw new InvalidOperationException("synthetic lost commit response");
                break;
            case "caller-canceled-during-commit":
                f.Policy.AfterReservationCommitAsync = () =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                };
                break;
        }

        var admission = f.AdmitAsync(cancellation.Token);
        if (outcome == "caller-canceled-during-commit")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission);
        else
            AssertMemberDenied(await admission);

        Assert.Equal(1, f.Policy.ReservationCalls);
        Assert.Equal(cancellation.Token, f.Policy.ReservationToken);
        Assert.Equal(recorded ? 1 : 0, f.Policy.Reservations.Count);
        AssertNoPublisherOrSession(f);
        Assert.Empty(f.Harness.GrainClient.Spaces);
        Assert.Equal(0, f.Harness.Repo.GetActiveGrantCallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_WithdrawalAfterReservationDeniesWakeAndOpen(bool httpCloud)
    {
        var f = new MemberFixture(apnsConfigured: true, httpCloud: httpCloud);
        SetPublisherOffline(f);
        var barrier = new AdmissionBarrier();
        f.Policy.AfterReservationCommitAsync = barrier.PauseAsync;

        var admission = f.AdmitAsync();
        try
        {
            await barrier.WaitAsync();
            Assert.Single(f.Policy.Reservations);
            AssertNoPublisherOrSession(f);
            f.Policy.Target = null;
        }
        finally { barrier.Release(); }

        AssertMemberDenied(await admission);
        Assert.Equal(0, f.Harness.NodeDir.WakeCalls);
        Assert.Empty(f.Harness.GrainClient.Gateways);
        Assert.Empty(f.Harness.GrainClient.Sessions);
        Assert.Null(f.Harness.RoutingTable.GetParticipants(Assert.Single(f.Policy.Reservations).SessionId));
    }

    [Fact]
    public async Task Member_CancellationDuringWakeLeavesOnlyTheReservation()
    {
        var f = new MemberFixture(apnsConfigured: true);
        SetPublisherOffline(f);
        var barrier = new AdmissionBarrier();
        f.Harness.NodeDir.BeforeWakeAsync = barrier.PauseAsync;
        using var cancellation = new CancellationTokenSource();

        var admission = f.AdmitAsync(cancellation.Token);
        try
        {
            await barrier.WaitAsync();
            Assert.Single(f.Policy.Reservations);
            cancellation.Cancel();
        }
        finally { barrier.Release(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission);
        Assert.Equal(1, f.Harness.NodeDir.ReadCalls);
        Assert.Equal(1, f.Harness.NodeDir.WakeCalls);
        Assert.Empty(f.Harness.GrainClient.Sessions);
        Assert.Null(f.Harness.RoutingTable.GetParticipants(Assert.Single(f.Policy.Reservations).SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_LaterOpenReservesItsOwnSessionId(bool sameHandle)
    {
        var f = new MemberFixture(httpCloud: true);
        var first = Assert.IsType<AdmissionResult.Opened>(await f.AdmitAsync());
        var secondHandle = sameHandle ? f.Principal.MemberHandle! : Convert.ToHexString(Guid.NewGuid().ToByteArray());
        var secondPrincipal = f.Principal with
        {
            MemberHandle = secondHandle,
            AgentConnectionId = SpaceMcpConsumerIdentity.SyntheticConnectionId(secondHandle),
        };
        var second = Assert.IsType<AdmissionResult.Opened>(
            await f.Harness.Admission.AdmitAsync(f.Server.Id, secondPrincipal, CancellationToken.None));

        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Equal(2, f.Policy.ReservationCalls);
        Assert.Collection(f.Policy.Reservations,
            reservation => Assert.Equal((first.SessionId, f.Principal.MemberHandle!), (reservation.SessionId, reservation.Handle)),
            reservation => Assert.Equal((second.SessionId, secondHandle), (reservation.SessionId, reservation.Handle)));
        Assert.Equal(f.Principal.AgentConnectionId, f.Harness.GrainClient.Sessions[first.SessionId.Value].Opened!.AgentConnectionId);
        Assert.Equal(secondPrincipal.AgentConnectionId, f.Harness.GrainClient.Sessions[second.SessionId.Value].Opened!.AgentConnectionId);
    }

    private static void SetPublisherOffline(MemberFixture fixture)
    {
        if (McpServerTransports.IsHttpCloud(fixture.Server.Transport))
            return;

        var node = fixture.Harness.NodeDir.GetOrAdd(fixture.Server.PublisherNodeId.Value);
        node.Status = NodeStatus.Offline;
        node.PushToken = fixture.Server.PublisherNodeId.Value;
    }

    private static void AssertNoPublisherOrSession(MemberFixture fixture)
    {
        Assert.Equal(0, fixture.Harness.NodeDir.ReadCalls);
        Assert.Equal(0, fixture.Harness.NodeDir.WakeCalls);
        Assert.Empty(fixture.Harness.GrainClient.Gateways);
        Assert.Empty(fixture.Harness.GrainClient.Sessions);
    }
}
