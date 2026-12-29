using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed class PublisherWire : IServerStreamWriter<GatewayToNodeMessage>
    {
        private readonly Channel<GatewayToNodeMessage> _written = Channel.CreateUnbounded<GatewayToNodeMessage>();
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) =>
            _written.Writer.WriteAsync(GatewayToNodeMessage.Parser.ParseFrom(message.ToByteArray()), ct).AsTask();
        public Task<GatewayToNodeMessage> Next() => _written.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        public void Empty() => Assert.False(_written.Reader.TryPeek(out _));
    }

    private static SessionRoutingTable PublisherRoutes(PublisherAttempt opened, IRelayBackplane? bus = null)
    {
        var client = InvalidationFake<IClusterClient>((method, args) =>
            method.Name == "GetGrain" && (string)args![0]! == opened.Session.Id.Value
                ? opened.ReceiverGrain : throw new NotSupportedException(method.Name));
        var resolver = new OrleansSessionRouteResolver(client, NullLogger<OrleansSessionRouteResolver>.Instance);
        var inspector = new McpToolCallInspector(InvalidationFake<IMcpToolCallSink>((_, _) =>
            throw new NotSupportedException()), NullLogger<McpToolCallInspector>.Instance);
        return new(bus ?? new NullRelayBackplane(), resolver, inspector, _ => opened.ReceiverGrain,
            _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance);
    }

    private static RelayFrame PublisherInput(RelaySession s, ulong seq) => new()
    {
        SessionId = s.Id.Value, McpServerId = McpServerId.New().Value, Direction = "client_to_server",
        SequenceNumber = seq, Ciphertext = ByteString.CopyFromUtf8("synthetic-read-" + seq)
    };

    private static MemberDispatchCheck ReplyFor(PublisherAttempt attempt, MemberDispatchOffer offer) => new()
    {
        Offer = offer, ProfileId = attempt.Profile.ToString("N"),
        DefinitionDigest = attempt.Digest, Challenge = Guid.NewGuid().ToString("N")
    };

    private static MemberPublisherRegistration Provisioned(PublisherAttempt opened)
    {
        var store = new EfMetadataRepository(opened.Databases, opened.Authority);
        return new(opened.Session.SpaceId, store, store,
            key => key == opened.Session.Id.Value ? opened.ReceiverGrain : throw new NotSupportedException(),
            () => Task.FromResult(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServicePublisherWireHoldsBytesUntilFreshDecisionAndRejectsEarlierAdmission(bool cold)
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, withdraw) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            await using var routes = PublisherRoutes(opened);
            if (!cold)
                routes.OpenSession(id, s.ClientNodeId, s.PublisherNodeId, s.McpServerId, s.SpaceId,
                    s.AgentConnectionId, isMemberPublisher: true);
            var wire = new PublisherWire();
            var node = s.PublisherNodeId;
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(wire), default, Provisioned(opened));
            Task<FrameForwardOutcome> Send(ulong seq) =>
                routes.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, seq), default, memberAuthorized: true);

            Assert.False(await routes.ForwardFrameAsync(s.ClientNodeId, PublisherInput(s, 1), default));
            wire.Empty();
            var first = Send(1);
            var offer = Assert.IsType<MemberDispatchOffer>((await wire.Next()).MemberDispatchOffer);
            Assert.Equal((id.Value, s.McpServerId.Value, 1UL), (offer.SessionId, offer.McpServerId, offer.SequenceNumber));
            var check = ReplyFor(opened, offer);
            routes.AnswerPublisherOffer(node, Guid.NewGuid(), check);
            var altered = check.Clone();
            altered.Offer.SequenceNumber++;
            routes.AnswerPublisherOffer(node, epoch, altered);
            Assert.False(first.IsCompleted);
            wire.Empty();
            routes.AnswerPublisherOffer(node, epoch, check);
            Assert.Equal(FrameForwardOutcome.Delivered, await first);
            var decision = Assert.IsType<MemberDispatchDecision>((await wire.Next()).MemberDispatchDecision);
            Assert.True(decision.Allowed);
            Assert.Equal((offer, check.Challenge, PublisherInput(s, 1).Ciphertext),
                (decision.Offer, decision.Challenge, decision.Payload));

            routes.AnswerPublisherOffer(node, epoch, check);
            Assert.NotEqual(FrameForwardOutcome.Delivered, await Send(1));
            Assert.NotEqual(FrameForwardOutcome.Delivered, await Send(3));
            wire.Empty();
            var pending = Send(2);
            var second = Assert.IsType<MemberDispatchOffer>((await wire.Next()).MemberDispatchOffer);
            Assert.NotEqual(offer.OfferId, second.OfferId);
            await withdraw();
            routes.AnswerPublisherOffer(node, epoch, ReplyFor(opened, second));
            Assert.NotEqual(FrameForwardOutcome.Delivered, await pending);
            var denied = Assert.IsType<MemberDispatchDecision>((await wire.Next()).MemberDispatchDecision);
            Assert.False(denied.Allowed);
            Assert.True(denied.Payload.IsEmpty);
            wire.Empty();

            await opened.ReceiverGrain.CloseAsync(SessionCloseReason.Revoked);
            Assert.Null(await opened.ReceiverGrain.IsMemberPublisherAsync(s.AgentConnectionId, node));
            Assert.False(await opened.ReceiverGrain.ClaimPublisherFrameAsync(s.AgentConnectionId, node, epoch, 3));
        }, id);
    }

    [Fact]
    public Task ServicePublisherWireNeverDemotesARequestWhenThePublisherReconnects()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            await using var routes = PublisherRoutes(opened);
            var legacy = new PublisherWire();
            await routes.RegisterStreamAsync(node, legacy, default);
            Task<FrameForwardOutcome> Send(ulong seq) =>
                routes.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, seq), default, true);
            Assert.NotEqual(FrameForwardOutcome.Delivered, await Send(1));
            legacy.Empty();

            var wire = new PublisherWire();
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(wire), default, Provisioned(opened));
            var pending = Send(1);
            var check = ReplyFor(opened, Assert.IsType<MemberDispatchOffer>((await wire.Next()).MemberDispatchOffer));
            var next = new PublisherWire();
            var replaced = await routes.RegisterStreamAsync(node, new PublisherWriter(next), default, Provisioned(opened));
            Assert.False(await routes.UnregisterStreamAsync(node, epoch));
            routes.AnswerPublisherOffer(node, epoch, check);
            routes.AnswerPublisherOffer(node, replaced, check);
            Assert.NotEqual(FrameForwardOutcome.Delivered, await pending.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.NotEqual(FrameForwardOutcome.Delivered, await Send(1));
            Assert.NotEqual(FrameForwardOutcome.Delivered, await Send(2));
            wire.Empty();
            next.Empty();

            var owner = SessionId.New();
            routes.OpenSession(owner, s.ClientNodeId, node, s.McpServerId, s.SpaceId, ConnectionId.New());
            var input = PublisherInput(s, 1);
            input.SessionId = owner.Value;
            Assert.Equal(FrameForwardOutcome.Rejected, await routes.ForwardFrameWithOutcomeAsync(
                s.ClientNodeId, input, default, memberAuthorized: true));
            Assert.True(await routes.ForwardFrameAsync(s.ClientNodeId, input, default));
            Assert.Equal(owner.Value, (await next.Next()).Frame.SessionId);
            await opened.CloseAsync();
        }, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServicePublisherWireEndsAnAcceptedSessionWhenItsStreamIsReplaced(bool fromAnotherHub)
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            var bus = new PublisherBus();
            await using var origin = PublisherRoutes(opened, bus);
            await using var routes = PublisherRoutes(opened, bus);
            var ended = new List<SessionId>();
            Task End(IReadOnlyCollection<SessionId> sessions)
            {
                ended.AddRange(sessions);
                return Task.CompletedTask;
            }
            PublisherConnection Connection(long at) => new(new(at, TimeSpan.Zero), () => Task.FromResult(false), End);
            var wire = new PublisherWire();
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(wire), default, Provisioned(opened), Connection(1));
            if (fromAnotherHub)
            {
                Assert.Equal(FrameForwardOutcome.Delivered,
                    await origin.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, 1), default, true));
                var pending = bus.Receive!(bus.Envelope!.MemberForward, default);
                var offer = Assert.IsType<MemberDispatchOffer>((await wire.Next()).MemberDispatchOffer);
                Assert.Empty(ended);
                routes.AnswerPublisherOffer(node, epoch, ReplyFor(opened, offer));
                await pending;
                Assert.True((await wire.Next()).MemberDispatchDecision.Allowed);
            }
            else await AdmitPublisherLeaseInputAsync(routes, opened, wire, epoch, 1);

            var next = new PublisherWire();
            await routes.RegisterStreamAsync(node, new PublisherWriter(next), default, Provisioned(opened), Connection(2));

            Assert.Equal([id], ended);
            Assert.NotEqual(FrameForwardOutcome.Delivered,
                await routes.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, 2), default, true));
            next.Empty();
            // The replaced publisher hears only that its session is over.
            Assert.Equal(id.Value, (await wire.Next()).CloseSession.SessionId);
            wire.Empty();
            await opened.CloseAsync();
        }, id);
    }
}
