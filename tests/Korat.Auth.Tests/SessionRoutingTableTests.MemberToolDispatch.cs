using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.GrainInterfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("current")]
    [InlineData("incompatible")]
    [InlineData("cancelled")]
    [InlineData("missing")]
    [InlineData("server")]
    [InlineData("connection")]
    [InlineData("session")]
    [InlineData("sender")]
    [InlineData("agent")]
    [InlineData("publisher")]
    [InlineData("encrypted")]
    [InlineData("personal")]
    [InlineData("unauthorized")]
    public async Task MemberToolDispatchStaysOnTheSelectedHttpRoute(string scenario)
    {
        var backplane = new FakeBackplane();
        using var cancellation = new CancellationTokenSource();
        var proxy = new PersonalApprovalHttpProxy
        {
            Incompatible = scenario is "incompatible" or "cancelled",
            CancelDuringDispatch = scenario == "cancelled" ? cancellation : null
        };
        var lookups = new List<string>();
        await using var table = new SessionRoutingTable(backplane, new FakeResolver(), NoopInspector(),
            _ => new FakeSessionGrain(), key => { lookups.Add(key); return proxy; },
            NullLogger<SessionRoutingTable>.Instance);
        var sentinel = new NodeId(WellKnownNodeIds.AggregatorSentinelNodeId);
        var connection = ConnectionId.New();
        var agent = scenario == "agent" ? Agent : sentinel;
        if (scenario != "missing")
            table.OpenSession(RelaySession, agent, Publisher, Server, Space, connection, isHttpCloud: scenario != "publisher");
        var frame = Frame();
        frame.Ciphertext = ByteString.CopyFromUtf8(
            """{"jsonrpc":"2.0","id":32,"method":"tools/call","params":{"name":"get_runbook"}}""");
        if (scenario == "encrypted") frame.Enc = 1;
        var stamp = new MemberToolDispatchStamp(
            scenario == "server" ? "other" : Server.Value, scenario == "session" ? "other" : RelaySession.Value,
            scenario == "connection" ? "other" : connection.Value, "consumer", Guid.NewGuid(), "grant", "get_runbook",
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));

        var pending = table.ForwardFrameWithOutcomeAsync(scenario == "sender" ? Publisher : agent,
            frame, cancellation.Token, memberAuthorized: scenario != "unauthorized",
            authorizePersonal: scenario == "personal" ? _ => Task.FromResult(true) : null, memberTool: stamp);

        if (scenario == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Single(proxy.MemberDispatches);
            Assert.Empty(proxy.Dispatches);
            Assert.Empty(backplane.Published);
            return;
        }
        var outcome = await pending;
        Assert.Equal(scenario switch
        {
            "current" => FrameForwardOutcome.Delivered,
            "missing" => FrameForwardOutcome.PeerUnavailable,
            "incompatible" => FrameForwardOutcome.DeliveryUnknown,
            _ => FrameForwardOutcome.GrantUnavailable
        }, outcome);
        Assert.Empty(backplane.Published);
        Assert.Empty(proxy.Dispatches);
        if (scenario is "current" or "incompatible")
        {
            Assert.Equal(Server.Value, Assert.Single(lookups));
            var call = Assert.Single(proxy.MemberDispatches);
            Assert.Equal(stamp, call.Evidence);
            Assert.Equal(connection, call.Connection);
            Assert.Equal(RelaySession, call.Session);
            Assert.Equal(frame.Ciphertext.ToByteArray(), call.Bytes);
        }
        else
        {
            Assert.Empty(lookups);
            Assert.Empty(proxy.MemberDispatches);
        }
    }
}
