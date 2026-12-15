using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Korat.Relay.V1;
using Korat.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Gateway = Korat.Cloud.Gateways.NodeGatewayService;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Only the member inbox gets a subscription for the synthetic payload.
    // Record an opaque serialized message so the test can delay its arrival.
    private sealed class PublisherBus : IMemberBackplane, IRelayBackplane, IAsyncDisposable
    {
        public Func<MemberForward, CancellationToken, Task>? Receive;
        public GatewayToNodeMessage? Envelope;
        public List<(ConnectionId Target, GatewayToNodeMessage Message)> Outputs { get; } = [];

        public Task<IAsyncDisposable> SubscribeMemberAsync(NodeId publisher, Func<MemberForward, CancellationToken, Task> receive, CancellationToken ct)
        {
            Receive = receive;
            return Task.FromResult<IAsyncDisposable>(this);
        }

        public Task<IAsyncDisposable> SubscribeNodeAsync(NodeId id, Func<GatewayToNodeMessage, CancellationToken, Task> receive, CancellationToken ct)
            => Task.FromResult<IAsyncDisposable>(this);

        public Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage msg, CancellationToken ct)
        {
            Envelope = GatewayToNodeMessage.Parser.ParseFrom(msg.ToByteArray());
            return Task.FromResult(true);
        }

        public Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken ct)
        {
            Outputs.Add((target, GatewayToNodeMessage.Parser.ParseFrom(message.ToByteArray())));
            return Task.FromResult(true);
        }
        public Task<IAsyncDisposable> SubscribeConnectionAsync(ConnectionId id, Func<GatewayToNodeMessage, CancellationToken, Task> receive, CancellationToken ct)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public Task ServicePublisherWireRechecksTheRemoteReplyBeforePublishingIt()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, withdraw) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var bus = new PublisherBus();
            // Deliberately no consumer stream on the publisher's gateway.
            await using var peer = PublisherRoutes(opened, bus);
            var publisher = new PublisherWire();
            var epoch = await peer.RegisterStreamAsync(s.PublisherNodeId, new PublisherWriter(publisher),
                default, Provisioned(opened));
            var first = await AdmitPublisherLeaseInputAsync(peer, opened, publisher, epoch, 1);
            var output = PublisherLeaseOutput(first, 1);
            var expected = output.Frame.Clone();
            Assert.True(await peer.ForwardMemberOutputAsync(s.PublisherNodeId, epoch, output, default));
            var sent = Assert.Single(bus.Outputs);
            Assert.Equal(s.AgentConnectionId, sent.Target);
            Assert.Equal(expected, sent.Message.Frame);
            Assert.Null(bus.Envelope);

            var next = PublisherLeaseOutput(first, 2);
            await withdraw();
            Assert.True(await db.Sessions.AnyAsync(row => row.Id == id.Value && row.Status == SessionStatus.Active));
            Assert.True(await opened.ReceiverGrain.IsMemberPublisherAsync(s.AgentConnectionId, s.PublisherNodeId));
            Assert.False(await peer.ForwardMemberOutputAsync(s.PublisherNodeId, epoch, next, default));
            Assert.Equal(sent, Assert.Single(bus.Outputs));
            Assert.Null(bus.Envelope);
            publisher.Empty();
            await opened.CloseAsync();
        }, id);
    }

    [Fact]
    public Task ServicePublisherWireRemoteArrivalAfterWithdrawalCannotReleasePayload()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, withdraw) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            var conn = new ConnectionContext { NodeId = node, SpaceId = s.SpaceId, NodeKind = NodeKind.Publisher,
                BearerUserId = Guid.NewGuid(), HelloReceived = true };
            var hello = new NodeHello { NodeKind = "publisher" };
            var provisioned = Provisioned(opened);
            Assert.False(Gateway.SupportsPublisherChecks(conn, hello, provisioned.Authority));
            hello.Capabilities.Add(MemberDispatchProtocol.Capability);
            Assert.False(Gateway.SupportsPublisherChecks(conn, hello, new EfMetadataRepository(opened.Databases)));
            Assert.True(Gateway.SupportsPublisherChecks(conn, hello, provisioned.Authority));
            conn.NodeKind = NodeKind.Agent;
            Assert.False(Gateway.SupportsPublisherChecks(conn, hello, provisioned.Authority));
            conn.NodeKind = NodeKind.Publisher;
            conn.BearerUserId = null;
            Assert.False(Gateway.SupportsPublisherChecks(conn, hello, provisioned.Authority));

            var bus = new PublisherBus();
            await using var origin = PublisherRoutes(opened, bus);
            await using var peer = PublisherRoutes(opened, bus);
            var wire = new PublisherWire();
            var epoch = await peer.RegisterStreamAsync(node, new PublisherWriter(wire), default, provisioned);
            Assert.NotEqual(NatsSubjects.Frame(node), NatsSubjects.MemberFrame(node));
            Assert.Equal(FrameForwardOutcome.Delivered,
                await origin.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, 1), default, true));
            var envelope = Assert.IsType<GatewayToNodeMessage>(bus.Envelope);
            Assert.Null(envelope.Frame);
            var work = Assert.IsType<MemberForward>(envelope.MemberForward);
            Assert.Equal((s.SpaceId.Value, s.AgentConnectionId.Value, s.McpServerId.Value, node.Value),
                (work.SpaceId, work.AgentConnectionId, work.Frame.McpServerId, work.PublisherNodeId));
            var receive = bus.Receive!;
            var changed = work.Clone();
            changed.SpaceId = SpaceId.New().Value;
            await receive(changed, default);
            changed = work.Clone();
            changed.PublisherNodeId = NodeId.New().Value;
            await receive(changed, default);
            changed = work.Clone();
            changed.AgentConnectionId = ConnectionId.AggregatorPrefix + Guid.NewGuid().ToString("N");
            await receive(changed, default);
            wire.Empty();

            await withdraw();
            var pending = receive(work, default);
            var offer = Assert.IsType<MemberDispatchOffer>((await wire.Next()).MemberDispatchOffer);
            peer.AnswerPublisherOffer(node, epoch, ReplyFor(opened, offer));
            await pending;
            var decision = Assert.IsType<MemberDispatchDecision>((await wire.Next()).MemberDispatchDecision);
            Assert.False(decision.Allowed);
            Assert.True(decision.Payload.IsEmpty);
            await peer.RegisterStreamAsync(node, new PublisherWire(), default);
            await receive(work, default);
            wire.Empty();
            await opened.CloseAsync();
        }, id);
    }

    private sealed class HeldPublisherWriter : IServerStreamWriter<GatewayToNodeMessage>
    {
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MemberDispatchDecision? Observed;
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
        public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct)
        {
            if (message.HeartbeatAck is not null)
            {
                Blocked.SetResult();
                await Release.Task.WaitAsync(ct);
            }
            else Observed = message.MemberDispatchDecision;
        }
    }

    [Fact]
    public async Task ServicePublisherWireRereadsPermissionAfterAnInterveningWriter()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sink = new HeldPublisherWriter();
        var writer = new PublisherWriter(sink);
        var reads = 0;
        Task other = Task.CompletedTask;
        async Task<Func<bool>?> Authorize(CancellationToken ct)
        {
            if (++reads != 1) return null;
            other = writer.WriteAsync(new() { HeartbeatAck = new() }, ct);
            await sink.Blocked.Task.WaitAsync(ct);
            return static () => true;
        }
        var check = writer.DecideAsync(new(), ByteString.CopyFromUtf8("held"), () => true, Authorize, deadline.Token);
        await sink.Blocked.Task.WaitAsync(deadline.Token);
        Assert.False(check.IsCompleted);
        sink.Release.SetResult();
        await other;
        Assert.False(await check);
        Assert.Equal(2, reads);
        Assert.False(sink.Observed!.Allowed);
        Assert.True(sink.Observed.Payload.IsEmpty);
    }
}
