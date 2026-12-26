using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task PersonalApproval_HttpDispatchRequiresApproval(bool? approved)
    {
        var backplane = new FakeBackplane();
        var proxy = new PersonalApprovalHttpProxy();
        var lookups = new List<string>();
        await using var table = new SessionRoutingTable(backplane, new FakeResolver(), NoopInspector(),
            _ => new FakeSessionGrain(), key => { lookups.Add(key); return proxy; },
            NullLogger<SessionRoutingTable>.Instance);
        var connection = new ConnectionId("personal-client");
        table.OpenSession(RelaySession, Agent, Publisher, Server, Space, connection, isHttpCloud: true);
        var frame = Frame();
        frame.Ciphertext = ByteString.CopyFromUtf8("synthetic request");
        var checks = 0;

        var outcome = await table.ForwardFrameWithOutcomeAsync(Agent, frame, default,
            authorizePersonal: _ => { checks++; return PersonalDecision(approved); });

        Assert.Equal(1, checks);
        Assert.Equal(approved == true ? FrameForwardOutcome.Delivered : FrameForwardOutcome.GrantUnavailable, outcome);
        Assert.Empty(backplane.Published);
        if (approved == true)
        {
            Assert.Equal(Server.Value, Assert.Single(lookups));
            var sent = Assert.Single(proxy.Dispatches);
            Assert.Equal(frame.Ciphertext.ToByteArray(), sent.Bytes);
            Assert.Equal(connection, sent.Connection);
            Assert.Equal(RelaySession, sent.Session);
        }
        else
        {
            Assert.Empty(lookups);
            Assert.Empty(proxy.Dispatches);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task PersonalApproval_RemotePublishRequiresApproval(bool? approved)
    {
        var (table, backplane, _, _) = NewTable();
        await using var cleanup = table;
        table.OpenSession(RelaySession, Agent, Publisher, Server, Space);
        var frame = Frame();
        var checks = 0;

        var outcome = await table.ForwardFrameWithOutcomeAsync(Agent, frame, default,
            authorizePersonal: _ => { checks++; return PersonalDecision(approved); });

        Assert.Equal(1, checks);
        Assert.Equal(approved == true ? FrameForwardOutcome.Delivered : FrameForwardOutcome.GrantUnavailable, outcome);
        if (approved == true)
        {
            var sent = Assert.Single(backplane.Published);
            Assert.Equal(Publisher, sent.Target);
            Assert.Equal(frame, sent.Message.Frame);
            Assert.Equal(Server.Value, sent.Message.Frame.McpServerId);
        }
        else
        {
            Assert.Empty(backplane.Published);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task PersonalApproval_LocalDecisionKeepsOtherSessionsOnHealthyWriter(bool? approved)
    {
        var (table, backplane, _, _) = NewTable();
        await using var cleanup = table;
        var writer = new FakeStreamWriter();
        await table.RegisterStreamAsync(Publisher, writer, default);
        table.OpenSession(RelaySession, Agent, Publisher, Server, Space);
        var otherAgent = new NodeId("other-agent");
        var otherSession = new SessionId("other-session");
        table.OpenSession(otherSession, otherAgent, Publisher, Server, Space);
        var frame = Frame();
        var checks = 0;

        var outcome = await table.ForwardFrameWithOutcomeAsync(Agent, frame, default,
            authorizePersonal: _ => { checks++; return PersonalDecision(approved); });

        Assert.Equal(1, checks);
        Assert.Equal(approved == true ? FrameForwardOutcome.Delivered : FrameForwardOutcome.GrantUnavailable, outcome);
        if (approved == true)
            Assert.Equal(frame, Assert.Single(writer.Written).Frame);
        else
            Assert.Empty(writer.Written);
        Assert.Empty(backplane.Published);

        var other = Frame();
        other.SessionId = otherSession.Value;
        Assert.True(await table.ForwardFrameAsync(otherAgent, other, default));
        Assert.Equal(other, writer.Written.Last().Frame);
        Assert.Equal(approved == true ? 2 : 1, writer.Written.Count);
        Assert.Empty(backplane.Published);
        Assert.False(Assert.Single(backplane.AllSubscriptions).Disposed);
    }

    [Fact]
    public async Task PersonalApproval_ApprovedWriteFailureDoesNotPublishFallback()
    {
        var (table, backplane, _, _) = NewTable();
        await using var cleanup = table;
        var writeAttempts = 0;
        var writer = new FakeStreamWriter
        {
            BeforeWrite = () =>
            {
                writeAttempts++;
                return Task.FromException(new IOException("synthetic write failure"));
            }
        };
        await table.RegisterStreamAsync(Publisher, writer, default);
        table.OpenSession(RelaySession, Agent, Publisher, Server, Space);

        var outcome = await table.ForwardFrameWithOutcomeAsync(Agent, Frame(), default,
            authorizePersonal: _ => Task.FromResult(true));

        Assert.Equal(1, writeAttempts);
        Assert.Equal(FrameForwardOutcome.DeliveryUnknown, outcome);
        Assert.Empty(backplane.Published);
    }

    private static Task<bool> PersonalDecision(bool? approved) => approved.HasValue
        ? Task.FromResult(approved.Value)
        : Task.FromException<bool>(new InvalidOperationException("synthetic approval failure"));

    private sealed class PersonalApprovalHttpProxy : IHttpMcpProxyGrain
    {
        public List<(byte[] Bytes, ConnectionId Connection, SessionId Session)> Dispatches { get; } = [];
        public List<(byte[] Bytes, ConnectionId Connection, SessionId Session, MemberToolDispatchStamp Evidence)>
            MemberDispatches { get; } = [];
        public List<(byte[] Bytes, ConnectionId Connection, SessionId Session, MemberActionDispatch Dispatch)>
            RestrictedDispatches { get; } = [];
        public bool Incompatible { get; init; }
        public CancellationTokenSource? CancelDuringDispatch { get; init; }

        public Task DispatchMemberToolAsync(byte[] frameBytes, ConnectionId consumerConnectionId,
            SessionId consumerSessionId, MemberToolDispatchStamp evidence, CancellationToken cancellationToken)
        {
            MemberDispatches.Add((frameBytes, consumerConnectionId, consumerSessionId, evidence));
            CancelDuringDispatch?.Cancel();
            return Incompatible ? Task.FromException(new MissingMethodException()) : Task.CompletedTask;
        }

        public Task DispatchFrameAsync(byte[] frameBytes, ConnectionId consumerConnectionId,
            SessionId consumerSessionId, CancellationToken cancellationToken)
        {
            Dispatches.Add((frameBytes, consumerConnectionId, consumerSessionId));
            return Task.CompletedTask;
        }

        public Task DispatchRestrictedMemberToolAsync(byte[] frameBytes, ConnectionId consumerConnectionId,
            SessionId consumerSessionId, MemberActionDispatch dispatch, CancellationToken cancellationToken)
        {
            RestrictedDispatches.Add((frameBytes, consumerConnectionId, consumerSessionId, dispatch));
            CancelDuringDispatch?.Cancel();
            return Task.FromException(new MissingMethodException());
        }

        public Task CancelRestrictedMemberToolAsync(MemberActionDispatch dispatch, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MemberToolWorkerStamp?> ReadMemberToolStampAsync(string sessionId, string connectionId,
            Guid activationId, string grantId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CloseConsumerSessionAsync(SessionId consumerSessionId) => Task.CompletedTask;

        public Task EvictAsync() => throw new NotSupportedException();
    }
}
