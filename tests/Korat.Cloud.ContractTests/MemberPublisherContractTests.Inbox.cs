using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    [Fact]
    public async Task Blocked_member_output_preserves_its_session_order_while_the_publisher_inbox_keeps_receiving()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        await using var inbox = wire.CreateInbox();
        var (first, member) = await LaunchMemberAsync(wire);
        var session = new SessionId(first.Offer.SessionId);

        var (ownerSession, ownerConsumer) = await wire.OpenOwnerSessionOnAnotherConnectionAsync();
        Assert.Equal(FrameForwardOutcome.Delivered, await wire.SendAsync(ownerSession, 1, FirstRequest, member: false));
        await wire.DispatchOrdinaryFrameAsync(ownerSession, 1, FirstRequest);
        var owner = await wire.NextLaunchAsync();
        Assert.Equal(FirstRequest, await owner.NextInputAsync());

        var heartbeat = new GatewayToNodeMessage { HeartbeatAck = new() };
        using var held = wire.HoldConsumerWriter();
        var blockingWrite = wire.Table.SendToConnectionAsync(wire.Connection, heartbeat, default);
        await held.Entered;

        await EnqueueMemberOutputAsync(wire, inbox, member, first.Offer, 1, Reply);
        await EnqueueMemberOutputAsync(wire, inbox, member, first.Offer, 2, NextRequest);
        await RenewThroughInboxAsync(wire, inbox, first.Offer);

        member.CompleteOutput();
        var closing = await wire.FromPublisher.ReadAsync();
        var close = new CloseSession { SessionId = session.Value, Reason = "member-closed" };
        Assert.Equal(close, closing.CloseSession);
        Assert.True(inbox.TryHandle(closing));

        owner.Emit(Reply);
        var ownerReply = await wire.FromPublisher.ReadAsync();
        var ownerOutput = new GatewayToNodeMessage { Frame = ReplyFrame(ownerSession, 1, Reply) };
        Assert.Equal(ownerOutput.Frame, ownerReply.Frame);
        Assert.False(inbox.TryHandle(ownerReply));
        Assert.True(await wire.Table.ForwardFrameAsync(wire.Publisher, ownerReply.Frame, default).WaitAsync(Deadline));
        Assert.Equal(ownerOutput, await ownerConsumer.ReadAsync());
        Assert.Equal(0, wire.ToSenderCount);

        held.Dispose();
        Assert.True(await blockingWrite.WaitAsync(Deadline));
        await inbox.DrainAsync().WaitAsync(Deadline);

        Assert.Equal(heartbeat, await wire.ReadConsumerAsync());
        Assert.Equal(new GatewayToNodeMessage { Frame = ReplyFrame(session, 1, Reply) }, await wire.ReadConsumerAsync());
        Assert.Equal(new GatewayToNodeMessage { Frame = ReplyFrame(session, 2, NextRequest) }, await wire.ReadConsumerAsync());
        Assert.Equal(new GatewayToNodeMessage { CloseSession = close }, await wire.ReadConsumerAsync());
        Assert.Equal(4, wire.ToSenderCount);
        await wire.AssertClosedAsync(session);
        Assert.Equal(1, ownerConsumer.WrittenCount);
        Assert.False(owner.Disposed.IsCompleted);
    }

    [Theory]
    [InlineData(32UL, 0)]
    [InlineData(2UL, 11 * 1024 * 1024)]
    public async Task Exceeding_the_pending_output_count_or_byte_budget_invalidates_the_lease(ulong pending, int chunkBytes)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        await using var inbox = wire.CreateInbox();
        var (first, member) = await LaunchMemberAsync(wire);
        var largeChunk = chunkBytes == 0 ? null : ByteString.CopyFrom(new byte[chunkBytes]);
        var heartbeat = new GatewayToNodeMessage { HeartbeatAck = new() };
        using var held = wire.HoldConsumerWriter();
        var blockingWrite = wire.Table.SendToConnectionAsync(wire.Connection, heartbeat, default);
        await held.Entered;

        for (ulong sequence = 1; sequence <= pending; sequence++)
            await EnqueueAsync(sequence);

        await RenewThroughInboxAsync(wire, inbox, first.Offer);
        await EnqueueAsync(pending + 1);
        var renewal = await StartRenewalAsync(wire, first.Offer, 2);
        Assert.False(await wire.RenewAsync(wire.Epoch, renewal));

        held.Dispose();
        Assert.True(await blockingWrite.WaitAsync(Deadline));
        await inbox.DrainAsync().WaitAsync(Deadline);

        Assert.Equal(heartbeat, await wire.ReadConsumerAsync());
        Assert.Equal(1, wire.ToSenderCount);

        async Task EnqueueAsync(ulong sequence)
        {
            if (largeChunk is null)
            {
                await EnqueueMemberOutputAsync(wire, inbox, member, first.Offer, sequence, Reply);
                return;
            }

            // Reuse the immutable payload to exercise the inbox's byte budget in process.
            Assert.True(inbox.TryHandle(new() { MemberOutput = Output(first.Offer, sequence, largeChunk) }));
        }
    }

    private static async Task EnqueueMemberOutputAsync(Fixture wire, MemberPublisherInbox inbox,
        RecordingProcess process, MemberDispatchOffer offer, ulong sequence, ByteString payload)
    {
        process.Emit(payload);
        var message = await wire.FromPublisher.ReadAsync();
        Assert.Equal(Output(offer, sequence, payload), message.MemberOutput);
        Assert.True(inbox.TryHandle(message));
    }

    private static MemberOutput Output(MemberDispatchOffer offer, ulong sequence, ByteString payload) => new()
    {
        LeaseId = offer.OfferId,
        Frame = ReplyFrame(new SessionId(offer.SessionId), sequence, payload)
    };

    private static async Task RenewThroughInboxAsync(Fixture wire, MemberPublisherInbox inbox, MemberDispatchOffer offer)
    {
        var renewal = await ReadRenewalAsync(wire, offer, 1);
        Assert.True(inbox.TryHandle(renewal));
        var decision = await wire.ToPublisher.ReadAsync();
        Assert.Equal(new MemberLeaseDecision { Check = renewal.MemberLeaseCheck, Allowed = true }, decision.MemberLeaseDecision);
        await wire.DispatchAsync(decision).WaitAsync(Deadline);
    }

    private static RelayFrame ReplyFrame(SessionId session, ulong sequence, ByteString payload) => new()
    {
        SessionId = session.Value,
        Direction = "server_to_client",
        SequenceNumber = sequence,
        Ciphertext = payload
    };
}
