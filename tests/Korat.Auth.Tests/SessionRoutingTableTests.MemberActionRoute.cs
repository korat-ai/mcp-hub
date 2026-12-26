using System.Security.Cryptography;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.GrainInterfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("old-receiver")]
    [InlineData("cancelled")]
    [InlineData("missing-route")]
    [InlineData("missing-contract")]
    [InlineData("missing-evidence")]
    [InlineData("invalid-generation")]
    [InlineData("invalid-admission")]
    [InlineData("malformed-frame")]
    [InlineData("frame-digest")]
    [InlineData("request-id")]
    [InlineData("name")]
    [InlineData("expired")]
    [InlineData("server")]
    [InlineData("session")]
    [InlineData("reconnected")]
    [InlineData("sender")]
    [InlineData("publisher")]
    [InlineData("encrypted")]
    [InlineData("direction")]
    public async Task MemberActionRouteRequiresItsOwnContractAndReceiver(string scenario)
    {
        var backplane = new FakeBackplane();
        using var cancellation = new CancellationTokenSource();
        var proxy = new PersonalApprovalHttpProxy
        {
            CancelDuringDispatch = scenario == "cancelled" ? cancellation : null
        };
        var lookups = new List<string>();
        await using var table = new SessionRoutingTable(backplane, new FakeResolver(), NoopInspector(),
            _ => new FakeSessionGrain(), key => { lookups.Add(key); return proxy; },
            NullLogger<SessionRoutingTable>.Instance);
        var sentinel = new NodeId(WellKnownNodeIds.AggregatorSentinelNodeId);
        var connection = ConnectionId.New();
        if (scenario != "missing-route")
            table.OpenSession(RelaySession, sentinel, Publisher, Server, Space, connection,
                isHttpCloud: scenario != "publisher");

        var frame = Frame();
        frame.Ciphertext = ByteString.CopyFromUtf8(scenario == "malformed-frame" ? "{" :
            """{"jsonrpc":"2.0","id":32,"method":"tools/call","params":{"name":"get_runbook"}}""");
        if (scenario == "encrypted") frame.Enc = 1;
        if (scenario == "direction") frame.Direction = "server_to_client";

        var evidence = new MemberToolDispatchStamp(
            scenario == "server" ? "other" : Server.Value,
            scenario == "session" ? "other" : RelaySession.Value,
            scenario == "reconnected" ? "old-connection" : connection.Value,
            "consumer", Guid.NewGuid(), "grant", scenario == "name" ? "another_action" : "get_runbook",
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        var digest = Convert.ToHexString(SHA256.HashData(frame.Ciphertext.Span));
        var dispatch = new MemberActionDispatch(scenario == "missing-evidence" ? null! : evidence,
            Guid.NewGuid(), scenario == "request-id" ? 33 : 32,
            scenario == "expired" ? DateTimeOffset.UtcNow.AddSeconds(-1) : DateTimeOffset.UtcNow.AddMinutes(1),
            scenario == "frame-digest" ? new string('A', 64) : digest,
            scenario == "invalid-admission" ? "" : new string('B', 64),
            Guid.NewGuid(), scenario == "invalid-generation" ? Guid.Empty : Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('C', 64));

        var pending = table.ForwardRestrictedMemberToolAsync(scenario == "sender" ? Publisher : sentinel,
            frame, scenario == "missing-contract" ? null! : dispatch, cancellation.Token);
        if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else
            Assert.Equal(scenario == "old-receiver" ? FrameForwardOutcome.DeliveryUnknown : FrameForwardOutcome.GrantUnavailable,
                await pending);

        Assert.Empty(proxy.Dispatches);
        Assert.Empty(proxy.MemberDispatches);
        Assert.Empty(backplane.Published);
        Assert.Empty(backplane.PublishedConn);
        if (scenario is "old-receiver" or "cancelled")
        {
            Assert.Equal(Server.Value, Assert.Single(lookups));
            var attempt = Assert.Single(proxy.RestrictedDispatches);
            Assert.Equal(dispatch, attempt.Dispatch);
            Assert.Equal(RelaySession, attempt.Session);
            Assert.Equal(connection, attempt.Connection);
            Assert.Equal(frame.Ciphertext.ToByteArray(), attempt.Bytes);
        }
        else
        {
            Assert.Empty(lookups);
            Assert.Empty(proxy.RestrictedDispatches);
        }
    }
}
