using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<MemberDispatchOffer> AdmitPublisherLeaseInputAsync(SessionRoutingTable routes,
        PublisherAttempt opened, PublisherWire publisher, Guid epoch, ulong sequence)
    {
        var s = opened.Session;
        var pending = routes.ForwardFrameWithOutcomeAsync(s.ClientNodeId, PublisherInput(s, sequence),
            default, memberAuthorized: true);
        var offer = Assert.IsType<MemberDispatchOffer>((await publisher.Next()).MemberDispatchOffer);
        Assert.Equal((s.Id.Value, s.McpServerId.Value, sequence), (offer.SessionId, offer.McpServerId, offer.SequenceNumber));
        var check = ReplyFor(opened, offer);
        routes.AnswerPublisherOffer(s.PublisherNodeId, epoch, check);
        Assert.Equal(FrameForwardOutcome.Delivered, await pending);
        var decision = Assert.IsType<MemberDispatchDecision>((await publisher.Next()).MemberDispatchDecision);
        Assert.True(decision.Allowed);
        Assert.Equal(sequence == 1, decision.RequestStopReceipt);
        Assert.Equal((offer, check.Challenge, PublisherInput(s, sequence).Ciphertext),
            (decision.Offer, decision.Challenge, decision.Payload));
        return offer;
    }

    private static MemberLeaseCheck PublisherLeaseCheck(MemberDispatchOffer first, ulong sequence) => new()
    {
        SessionId = first.SessionId, LeaseId = first.OfferId,
        Challenge = Guid.NewGuid().ToString("N"), SequenceNumber = sequence
    };

    private static MemberOutput PublisherLeaseOutput(MemberDispatchOffer first, ulong sequence) => new()
    {
        LeaseId = first.OfferId,
        Frame = new RelayFrame
        {
            SessionId = first.SessionId, Direction = "server_to_client", SequenceNumber = sequence,
            Ciphertext = ByteString.CopyFromUtf8("synthetic-response-" + sequence)
        }
    };

    private static async Task AssertPublisherLeaseOutputAsync(PublisherWire consumer, RelayFrame expected)
    {
        var frame = Assert.IsType<RelayFrame>((await consumer.Next()).Frame);
        Assert.Equal((expected.SessionId, expected.Direction, expected.SequenceNumber, expected.Ciphertext),
            (frame.SessionId, frame.Direction, frame.SequenceNumber, frame.Ciphertext));
        Assert.Empty(frame.McpServerId);
        Assert.Equal(0U, frame.Enc);
        Assert.Null(frame.Meta);
    }

    [Fact]
    public Task ServicePublisherLeaseKeepsTheFirstOfferAndIndependentSequences()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            await using var routes = PublisherRoutes(opened);
            var publisher = new PublisherWire();
            var consumer = new PublisherWire();
            await routes.RegisterAgentStreamAsync(s.AgentConnectionId, consumer, default);
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(publisher), default, Provisioned(opened));

            var first = await AdmitPublisherLeaseInputAsync(routes, opened, publisher, epoch, 1);
            var check = PublisherLeaseCheck(first, 1);
            Assert.True(await routes.RenewPublisherLeaseAsync(node, epoch, check, default));
            var renewed = Assert.IsType<MemberLeaseDecision>((await publisher.Next()).MemberLeaseDecision);
            Assert.Equal(check, renewed.Check);
            Assert.True(renewed.Allowed);

            var second = await AdmitPublisherLeaseInputAsync(routes, opened, publisher, epoch, 2);
            Assert.NotEqual(first.OfferId, second.OfferId);
            var secondCheck = PublisherLeaseCheck(first, 2);
            Assert.True(await routes.RenewPublisherLeaseAsync(node, epoch, secondCheck, default));
            renewed = Assert.IsType<MemberLeaseDecision>((await publisher.Next()).MemberLeaseDecision);
            Assert.Equal(secondCheck, renewed.Check);
            Assert.True(renewed.Allowed);

            var output = PublisherLeaseOutput(first, 1);
            Assert.True(await routes.ForwardMemberOutputAsync(node, epoch, output.Clone(), default));
            await AssertPublisherLeaseOutputAsync(consumer, output.Frame);
            var ordinaryFrame = PublisherLeaseOutput(first, 2).Frame;
            Assert.False(await routes.ForwardFrameAsync(node, ordinaryFrame, default));
            consumer.Empty();
            publisher.Empty();
            await opened.CloseAsync();
        }, id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task ServicePublisherLeaseRereadsDatabaseForEachRenewalOrOutput(bool replaceProfile, bool renew)
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, withdraw) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            await using var routes = PublisherRoutes(opened);
            var publisher = new PublisherWire();
            var consumer = new PublisherWire();
            await routes.RegisterAgentStreamAsync(s.AgentConnectionId, consumer, default);
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(publisher), default, Provisioned(opened));

            var first = await AdmitPublisherLeaseInputAsync(routes, opened, publisher, epoch, 1);
            var check = PublisherLeaseCheck(first, 1);
            Assert.True(await routes.RenewPublisherLeaseAsync(node, epoch, check, default));
            var allowed = Assert.IsType<MemberLeaseDecision>((await publisher.Next()).MemberLeaseDecision);
            Assert.Equal(check, allowed.Check);
            Assert.True(allowed.Allowed);
            var output = PublisherLeaseOutput(first, 1);
            Assert.True(await routes.ForwardMemberOutputAsync(node, epoch, output.Clone(), default));
            await AssertPublisherLeaseOutputAsync(consumer, output.Frame);

            if (replaceProfile)
            {
                var registration = db.Set<OrganizationPublisherProfile>().Where(p => p.ServerId == key.ServerId);
                var originalRevision = await registration.Select(p => p.Revision).SingleAsync();
                var otherProfile = Guid.NewGuid();
                Assert.Equal(1, await registration.ExecuteUpdateAsync(update => update.SetProperty(p => p.ProfileId, otherProfile)));
                Assert.Equal(1, await registration.ExecuteUpdateAsync(update => update.SetProperty(p => p.ProfileId, profile)));
                Assert.NotEqual(originalRevision, await registration.Select(p => p.Revision).SingleAsync());
            }
            else
            {
                await withdraw();
            }

            Assert.True(await db.Sessions.AnyAsync(row => row.Id == id.Value && row.Status == SessionStatus.Active));
            Assert.True(await opened.ReceiverGrain.IsMemberPublisherAsync(s.AgentConnectionId, node));
            if (renew)
            {
                var afterChange = PublisherLeaseCheck(first, 2);
                Assert.False(await routes.RenewPublisherLeaseAsync(node, epoch, afterChange, default));
                var denied = Assert.IsType<MemberLeaseDecision>((await publisher.Next()).MemberLeaseDecision);
                Assert.Equal(afterChange, denied.Check);
                Assert.False(denied.Allowed);
            }
            else
            {
                Assert.False(await routes.ForwardMemberOutputAsync(node, epoch, PublisherLeaseOutput(first, 2), default));
            }

            consumer.Empty();
            await opened.CloseAsync();
        }, id);
    }

    [Fact]
    public Task ServicePublisherLeaseCannotMoveToAReplacementStreamAndOwnerKeepsLegacyRouting()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = opened.Session;
            var node = s.PublisherNodeId;
            await using var routes = PublisherRoutes(opened);
            var publisher = new PublisherWire();
            var member = new PublisherWire();
            await routes.RegisterAgentStreamAsync(s.AgentConnectionId, member, default);
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(publisher), default, Provisioned(opened));
            var first = await AdmitPublisherLeaseInputAsync(routes, opened, publisher, epoch, 1);

            var owner = SessionId.New();
            var ownerNode = NodeId.New();
            var ownerConnection = ConnectionId.New();
            var ownerConsumer = new PublisherWire();
            await routes.RegisterAgentStreamAsync(ownerConnection, ownerConsumer, default);
            routes.OpenSession(owner, ownerNode, node, s.McpServerId, s.SpaceId, ownerConnection);

            var replacement = new PublisherWire();
            var newEpoch = await routes.RegisterStreamAsync(node, new PublisherWriter(replacement), default, Provisioned(opened));
            Assert.NotEqual(epoch, newEpoch);
            Assert.False(await routes.UnregisterStreamAsync(node, epoch));
            Assert.True(Assert.IsType<Func<bool>>(await opened.CheckAsync())());

            var input = PublisherInput(s, 1);
            input.SessionId = owner.Value;
            Assert.True(await routes.ForwardFrameAsync(ownerNode, input, default));
            var ownerRequest = Assert.IsType<RelayFrame>((await replacement.Next()).Frame);
            Assert.Equal((owner.Value, s.McpServerId.Value, input.Ciphertext),
                (ownerRequest.SessionId, ownerRequest.McpServerId, ownerRequest.Ciphertext));

            foreach (var rejectedEpoch in new[] { epoch, newEpoch })
            {
                Assert.False(await routes.RenewPublisherLeaseAsync(node, rejectedEpoch, PublisherLeaseCheck(first, 1), default));
                Assert.False(await routes.ForwardMemberOutputAsync(node, rejectedEpoch, PublisherLeaseOutput(first, 1), default));
            }
            member.Empty();
            // The replaced publisher hears only that its session is over.
            Assert.Equal(id.Value, (await publisher.Next()).CloseSession.SessionId);
            publisher.Empty();

            var output = PublisherLeaseOutput(first, 1).Frame;
            output.SessionId = owner.Value;
            Assert.True(await routes.ForwardFrameAsync(node, output.Clone(), default));
            await AssertPublisherLeaseOutputAsync(ownerConsumer, output);
            member.Empty();
            await opened.CloseAsync();
        }, id);
    }
}
