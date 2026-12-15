using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly ByteString FirstRequest = ByteString.CopyFrom(0x10, 0x00, 0xff, 0x0a);
    private static readonly ByteString NextRequest = ByteString.CopyFrom(0x20, 0x00, 0xfe, 0x0a);
    private static readonly ByteString Reply = ByteString.CopyFrom(0x30, 0x00, 0xfd, 0x0a);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approved_member_roundtrips_bytes_through_the_live_publisher_dispatch(bool serviceMode)
    {
        await using var wire = new Fixture(serviceMode);
        await wire.ConnectAsync();
        var session = wire.OpenSession(member: true);

        var first = await AwaitPublisherCheckAsync(wire, session, 1, FirstRequest);
        wire.AssertEffects(launches: 0, writes: 0);
        await DeliverDecisionAsync(wire, first, FirstRequest, allowed: true);
        var process = await wire.NextLaunchAsync();
        Assert.Equal(wire.Spec, process.Spec);
        Assert.Equal(FirstRequest, await process.NextInputAsync());

        process.Emit(Reply);
        await wire.RoutePublisherReplyAsync(new RelayFrame
        {
            SessionId = session.Value,
            Direction = "server_to_client",
            SequenceNumber = 1,
            Ciphertext = Reply
        });

        var next = await AwaitPublisherCheckAsync(wire, session, 2, NextRequest);
        Assert.NotEqual(first.Check.Challenge, next.Check.Challenge);
        Assert.NotEqual(first.Check.Offer.OfferId, next.Check.Offer.OfferId);
        wire.AssertEffects(launches: 1, writes: 1);
        await DeliverDecisionAsync(wire, next, NextRequest, allowed: true);
        Assert.Equal(NextRequest, await process.NextInputAsync());

        var messages = wire.ToPublisher.WrittenCount;
        Assert.Equal(FrameForwardOutcome.DeliveryUnknown, await wire.SendAsync(session, 2, NextRequest, member: true));
        Assert.Equal(messages, wire.ToPublisher.WrittenCount);
        Assert.Equal(2, wire.AuthorityChecks.Count);
        wire.AssertEffects(launches: 1, writes: 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Withdrawal_while_waiting_on_publisher_prevents_launch_and_later_stdin_writes(bool serviceMode)
    {
        await using var wire = new Fixture(serviceMode);
        await wire.ConnectAsync();
        var owner = wire.OpenSession(member: false);
        Assert.Equal(FrameForwardOutcome.Delivered, await wire.SendAsync(owner, 1, FirstRequest, member: false));
        await wire.DispatchOrdinaryFrameAsync(owner, 1, FirstRequest);
        var ownerProcess = await wire.NextLaunchAsync();
        Assert.Equal(FirstRequest, await ownerProcess.NextInputAsync());

        var withdrawnBeforeLaunch = wire.OpenSession(member: true);
        var first = await AwaitPublisherCheckAsync(wire, withdrawnBeforeLaunch, 1, FirstRequest);
        wire.AssertEffects(launches: 1, writes: 1);
        wire.Withdraw(withdrawnBeforeLaunch);
        await DeliverDecisionAsync(wire, first, FirstRequest, allowed: false);
        await wire.ExpectPublisherCloseAsync(withdrawnBeforeLaunch);
        wire.AssertEffects(launches: 1, writes: 1);

        var withdrawnAfterLaunch = wire.OpenSession(member: true);
        var allowed = await AwaitPublisherCheckAsync(wire, withdrawnAfterLaunch, 1, FirstRequest);
        await DeliverDecisionAsync(wire, allowed, FirstRequest, allowed: true);
        var memberProcess = await wire.NextLaunchAsync();
        Assert.NotSame(ownerProcess, memberProcess);
        Assert.Equal(FirstRequest, await memberProcess.NextInputAsync());

        var pendingWrite = await AwaitPublisherCheckAsync(wire, withdrawnAfterLaunch, 2, NextRequest);
        wire.AssertEffects(launches: 2, writes: 2);
        wire.Withdraw(withdrawnAfterLaunch);
        await DeliverDecisionAsync(wire, pendingWrite, NextRequest, allowed: false);
        await wire.ExpectPublisherCloseAsync(withdrawnAfterLaunch);
        await memberProcess.Disposed.WaitAsync(Deadline);
        wire.AssertEffects(launches: 2, writes: 2);

        Assert.Equal(FrameForwardOutcome.Delivered, await wire.SendAsync(owner, 2, NextRequest, member: false));
        await wire.DispatchOrdinaryFrameAsync(owner, 2, NextRequest);
        Assert.Equal(NextRequest, await ownerProcess.NextInputAsync());
        Assert.False(ownerProcess.Disposed.IsCompleted);

        var fresh = wire.OpenSession(member: true);
        var freshCheck = await AwaitPublisherCheckAsync(wire, fresh, 1, FirstRequest);
        await DeliverDecisionAsync(wire, freshCheck, FirstRequest, allowed: true);
        Assert.Equal(FirstRequest, await (await wire.NextLaunchAsync()).NextInputAsync());
        wire.AssertEffects(launches: 3, writes: 4);
        Assert.Equal(4, wire.AuthorityChecks.Count);
    }

    [Fact]
    public async Task Local_removal_after_the_challenge_notifies_the_requesting_connection_even_after_approval()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var session = wire.OpenSession(member: true);
        var pending = await AwaitPublisherCheckAsync(wire, session, 1, FirstRequest);
        wire.LocalProfilePresent = false;
        await DeliverDecisionAsync(wire, pending, FirstRequest, allowed: true);
        await wire.ExpectPublisherCloseAsync(session);
        wire.AssertEffects(launches: 0, writes: 0);
    }

    [Fact]
    public async Task Replacement_on_another_gateway_retires_the_still_open_local_stream()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var inflight = wire.OpenSession(member: true);
        var pending = await AwaitPublisherCheckAsync(wire, inflight, 1, FirstRequest);
        // No local reconnect, cancellation or database withdrawal. Only the
        // shared node registration has changed since the offer was sent.
        wire.CurrentOnCluster = false;
        await DeliverDecisionAsync(wire, pending, FirstRequest, allowed: false);
        var before = wire.ToPublisher.WrittenCount;
        var later = wire.OpenSession(member: true);
        Assert.Equal(FrameForwardOutcome.DeliveryUnknown, await wire.SendAsync(later, 1, NextRequest, member: true));
        Assert.Equal(before, wire.ToPublisher.WrittenCount);
        wire.AssertEffects(launches: 0, writes: 0);
    }

    [Fact]
    public async Task Legacy_registration_and_unmarked_member_frame_cannot_reach_ordinary_dispatch()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var member = wire.OpenSession(member: true);

        Assert.Equal(FrameForwardOutcome.Rejected, await wire.SendAsync(member, 1, FirstRequest, member: false));
        Assert.Equal(0, wire.ToPublisher.WrittenCount);
        await wire.ReplacePublisherWithLegacyAsync();
        Assert.Equal(FrameForwardOutcome.DeliveryUnknown, await wire.SendAsync(member, 1, FirstRequest, member: true));
        Assert.Equal(0, wire.ToPublisher.WrittenCount);
        Assert.Empty(wire.AuthorityChecks);
        wire.AssertEffects(launches: 0, writes: 0);

        var owner = wire.OpenSession(member: false);
        Assert.Equal(FrameForwardOutcome.Delivered, await wire.SendAsync(owner, 1, FirstRequest, member: false));
        await wire.DispatchOrdinaryFrameAsync(owner, 1, FirstRequest);
        Assert.Equal(FirstRequest, await (await wire.NextLaunchAsync()).NextInputAsync());
        wire.AssertEffects(launches: 1, writes: 1);
    }

    private static async Task<(Task<FrameForwardOutcome> Forwarding, MemberDispatchCheck Check)> AwaitPublisherCheckAsync(
        Fixture wire, SessionId session, ulong sequence, ByteString request)
    {
        var previousChecks = wire.AuthorityChecks.Count;
        var forwarding = wire.SendAsync(session, sequence, request, member: true);
        var message = await wire.ToPublisher.ReadAsync();
        var offer = message.MemberDispatchOffer;
        Assert.NotNull(offer);
        AssertCanonicalId(offer.OfferId);
        Assert.Equal(new MemberDispatchOffer
        {
            OfferId = offer.OfferId,
            SessionId = session.Value,
            McpServerId = wire.Server.Value,
            SequenceNumber = sequence
        }, offer);
        Assert.Equal((wire.Connection, wire.Publisher, wire.Epoch, sequence), wire.LastClaim(session));
        await wire.DispatchAsync(message).WaitAsync(Deadline);

        var upstream = await wire.FromPublisher.ReadAsync();
        var check = upstream.MemberDispatchCheck;
        Assert.NotNull(check);
        AssertCanonicalId(check.Challenge);
        Assert.Equal(new MemberDispatchCheck
        {
            Offer = offer,
            Challenge = check.Challenge,
            ProfileId = wire.Spec.MemberProfileId,
            DefinitionDigest = wire.Digest
        }, check);
        Assert.Equal(previousChecks, wire.AuthorityChecks.Count);
        Assert.False(forwarding.IsCompleted);
        return (forwarding, check);
    }

    private static async Task DeliverDecisionAsync(Fixture wire,
        (Task<FrameForwardOutcome> Forwarding, MemberDispatchCheck Check) pending, ByteString request, bool allowed)
    {
        var check = pending.Check;
        wire.Table.AnswerPublisherOffer(wire.Publisher, wire.Epoch, check);
        var message = await wire.ToPublisher.ReadAsync();
        Assert.Equal(new MemberDispatchDecision
        {
            Offer = check.Offer,
            Challenge = check.Challenge,
            Allowed = allowed,
            Payload = allowed ? request : ByteString.Empty
        }, message.MemberDispatchDecision);
        Assert.Equal((new SessionId(check.Offer.SessionId), wire.Connection, wire.Space, wire.Server, wire.Publisher,
            Guid.ParseExact(wire.Spec.MemberProfileId!, "N"), wire.Digest), wire.AuthorityChecks.Last());
        await wire.DispatchAsync(message).WaitAsync(Deadline);
        Assert.Equal(allowed ? FrameForwardOutcome.Delivered : FrameForwardOutcome.DeliveryUnknown,
            await pending.Forwarding.WaitAsync(Deadline));
    }

    private static void AssertCanonicalId(string value)
    {
        Assert.True(Guid.TryParseExact(value, "N", out var id));
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(id.ToString("N"), value);
    }
}
