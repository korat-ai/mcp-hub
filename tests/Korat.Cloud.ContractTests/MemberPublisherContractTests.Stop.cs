using System.Collections.Concurrent;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    private sealed class StopStore : IMemberPublisherStopStore
    {
        public ConcurrentQueue<(SessionId, ConnectionId, SpaceId, McpServerId, NodeId, Guid, Guid)> Reservations { get; } = new();
        public ConcurrentQueue<(SessionId, SpaceId, NodeId, Guid, Guid)> Confirmations { get; } = new();
        public Func<CancellationToken, Task<bool>> Reserve { get; set; } = _ => Task.FromResult(true);
        public Func<CancellationToken, Task<bool>> Confirm { get; set; } = _ => Task.FromResult(true);

        public Task<bool> ReservePublisherStopAsync(SessionId id, ConnectionId connection, SpaceId space,
            McpServerId server, NodeId publisher, Guid epoch, Guid leaseId, CancellationToken ct)
        {
            Reservations.Enqueue((id, connection, space, server, publisher, epoch, leaseId));
            return Reserve(ct);
        }

        public Task<bool> ConfirmPublisherStopAsync(SessionId id, SpaceId space, NodeId publisher,
            Guid epoch, Guid leaseId, CancellationToken ct)
        {
            Confirmations.Enqueue((id, space, publisher, epoch, leaseId));
            return Confirm(ct);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_local_stop_is_bound_to_the_first_decision_regardless_of_close_order(
        bool serviceMode, bool closeFirst)
    {
        await using var wire = new Fixture(serviceMode);
        await wire.ConnectAsync();
        await using var inbox = wire.CreateInbox();
        var (first, process) = await LaunchMemberAsync(wire);
        var session = new SessionId(first.Offer.SessionId);
        var lease = Guid.ParseExact(first.Offer.OfferId, "N");
        var second = await AwaitPublisherCheckAsync(wire, session, 2, NextRequest);
        await DeliverDecisionAsync(wire, second, NextRequest, allowed: true);
        Assert.Equal(NextRequest, await process.NextInputAsync());
        Assert.Equal((session, wire.Connection, wire.Space, wire.Server, wire.Publisher, wire.Epoch, lease),
            Assert.Single(wire.Stops.Reservations));

        process.CompleteOutput();
        if (closeFirst) await wire.ExpectPublisherCloseAsync(session);
        var terminal = await wire.StopReceipts.ReadAsync();
        Assert.True(process.Disposed.IsCompletedSuccessfully);
        Assert.Equal(new MemberPublisherStopped
        {
            SessionId = session.Value, LeaseId = first.Offer.OfferId
        }, terminal.MemberPublisherStopped);
        Assert.True(inbox.TryHandle(terminal));
        await inbox.DrainAsync().WaitAsync(Deadline);
        Assert.Equal((session, wire.Space, wire.Publisher, wire.Epoch, lease),
            Assert.Single(wire.Stops.Confirmations));
        if (!closeFirst) await wire.ExpectPublisherCloseAsync(session);
        await wire.AssertClosedAsync(session);
        Assert.Equal(1, wire.StopReceipts.WrittenCount);
    }

    [Theory]
    [InlineData("storage denied")]
    [InlineData("lost commit reply")]
    [InlineData("withdrawal while waiting")]
    public async Task A_first_input_waits_for_the_reservation_and_fresh_authority(string change)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var session = wire.OpenSession(member: true);
        var first = await AwaitPublisherCheckAsync(wire, session, 1, FirstRequest);
        using var hold = new WriteBlock();
        wire.Stops.Reserve = async ct =>
        {
            await hold.WaitForReleaseAsync(ct);
            if (change == "lost commit reply") throw new IOException("synthetic");
            return change != "storage denied";
        };

        var written = wire.ToPublisher.WrittenCount;
        wire.Table.AnswerPublisherOffer(wire.Publisher, wire.Epoch, first.Check);
        await hold.Entered;
        Assert.False(first.Forwarding.IsCompleted);
        Assert.Equal(written, wire.ToPublisher.WrittenCount);
        if (change == "withdrawal while waiting") wire.Withdraw(session);
        hold.Dispose();

        Assert.NotEqual(FrameForwardOutcome.Delivered, await first.Forwarding.WaitAsync(Deadline));
        if (change != "lost commit reply")
        {
            var denied = Assert.IsType<MemberDispatchDecision>((await wire.ToPublisher.ReadAsync()).MemberDispatchDecision);
            Assert.False(denied.Allowed);
            Assert.False(denied.RequestStopReceipt);
            Assert.True(denied.Payload.IsEmpty);
            await wire.DispatchAsync(new() { MemberDispatchDecision = denied }).WaitAsync(Deadline);
        }
        else Assert.Equal(written, wire.ToPublisher.WrittenCount);

        Assert.Single(wire.Stops.Reservations);
        Assert.Empty(wire.Stops.Confirmations);
        Assert.Equal(0, wire.StopReceipts.WrittenCount);
        wire.AssertEffects(launches: 0, writes: 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_or_failed_receipt_does_not_block_sibling_renewal_or_repeat_the_close(bool fail)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        await using var inbox = wire.CreateInbox();
        var (first, child) = await LaunchMemberAsync(wire);
        var (sibling, live) = await LaunchMemberAsync(wire);
        child.CompleteOutput();
        await wire.ExpectPublisherCloseAsync(new(first.Offer.SessionId));
        var terminal = await wire.StopReceipts.ReadAsync();
        using var hold = new WriteBlock();
        wire.Stops.Confirm = async ct =>
        {
            await hold.WaitForReleaseAsync(ct);
            return fail ? throw new IOException("synthetic") : true;
        };
        Assert.True(inbox.TryHandle(terminal));
        await hold.Entered;
        Assert.True(inbox.TryHandle(terminal.Clone()));
        var malformed = terminal.Clone();
        malformed.MemberPublisherStopped.SessionId = "";
        Assert.True(inbox.TryHandle(malformed));
        malformed = terminal.Clone();
        malformed.MemberPublisherStopped.LeaseId = Guid.NewGuid().ToString("D");
        Assert.True(inbox.TryHandle(malformed));
        var drain = inbox.DrainAsync();
        Assert.False(drain.IsCompleted);
        await RenewThroughInboxAsync(wire, inbox, sibling.Offer);
        Assert.False(drain.IsCompleted);
        hold.Dispose();
        await inbox.DrainAsync().WaitAsync(Deadline);
        Assert.Single(wire.Stops.Confirmations);
        await wire.AssertClosedAsync(new(first.Offer.SessionId));
        Assert.False(live.Disposed.IsCompleted);
        live.Emit(Reply);
        await wire.RoutePublisherReplyAsync(sibling.Offer, Reply);
    }

    /// <summary>
    /// `korat up` has taken over from the service, and the service stays connected. The work that it has
    /// started ends, and it confirms that. It gets no new work, and nothing late from it arrives. When its
    /// connection ends at last, the work of the new one goes on.
    /// </summary>
    [Fact]
    public async Task A_waiting_publisher_only_confirms_the_stop_of_the_work_it_has_started()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        await using var inbox = wire.CreateInbox();
        var (first, process) = await LaunchMemberAsync(wire);
        var session = new SessionId(first.Offer.SessionId);
        var lease = Guid.ParseExact(first.Offer.OfferId, "N");
        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        process.Emit(Reply);
        var late = await wire.ReadPublisherOutputAsync(first.Offer, Reply);

        var toUp = new Wire<GatewayToNodeMessage>(GatewayToNodeMessage.Parser);
        var up = await wire.RegisterPublisherAsync(new PublisherWriter(toUp));

        var close = await wire.ToPublisher.ReadAsync();
        Assert.Equal(session.Value, close.CloseSession.SessionId);
        var told = wire.ToPublisher.WrittenCount;
        Assert.False(await wire.RenewAsync(wire.Epoch, renewal));
        Assert.False(await wire.ForwardOutputAsync(wire.Epoch, late));
        Assert.Equal(0, wire.ToSenderCount);

        await wire.DispatchAsync(close).WaitAsync(Deadline);
        await process.Disposed.WaitAsync(Deadline);
        var terminal = await wire.StopReceipts.ReadAsync();
        Assert.True(inbox.TryHandle(terminal));
        await inbox.DrainAsync().WaitAsync(Deadline);
        Assert.Equal((session, wire.Space, wire.Publisher, wire.Epoch, lease), Assert.Single(wire.Stops.Confirmations));

        // New work goes to the new one only, and the end of the earlier connection does not touch it.
        var next = wire.OpenSession(member: true);
        var forwarding = wire.SendAsync(next, 1, NextRequest, member: true);
        Assert.Equal(next.Value, (await toUp.ReadAsync()).MemberDispatchOffer.SessionId);
        await wire.Table.UnregisterStreamAsync(wire.Publisher, wire.Epoch);
        Assert.False(forwarding.IsCompleted);
        Assert.NotNull(await wire.Table.GetRouteAsync(next, default));
        Assert.Equal(told, wire.ToPublisher.WrittenCount);
        wire.AssertEffects(launches: 1, writes: 1);

        await wire.Table.UnregisterStreamAsync(wire.Publisher, up);
        Assert.NotEqual(FrameForwardOutcome.Delivered, await forwarding.WaitAsync(Deadline));
    }
}
