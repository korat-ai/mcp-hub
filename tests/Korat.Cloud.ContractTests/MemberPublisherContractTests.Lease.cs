using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cloud.ContractTests;

public sealed partial class MemberPublisherContractTests
{
    public enum WriterChange { Withdrawal, Replacement, MonotonicExpiry, UtcExpiry }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewals_keep_the_same_child_past_the_first_lease_without_a_new_input(bool serviceMode)
    {
        await using var wire = new Fixture(serviceMode);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);

        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        Assert.NotEqual(first.Challenge, renewal.Challenge);
        await wire.DispatchAsync(await RenewAndReadDecisionAsync(wire, renewal, allowed: true));

        // The original lease is expired on both sides. The second renewal uses the
        // first offer's ID and a counter unrelated to either direction's fragments.
        var next = await StartRenewalAsync(wire, first.Offer, 2);
        Assert.NotEqual(renewal.Challenge, next.Challenge);
        await wire.DispatchAsync(await RenewAndReadDecisionAsync(wire, next, allowed: true));

        process.Emit(Reply);
        await wire.RoutePublisherReplyAsync(first.Offer, Reply);
        Assert.False(process.Disposed.IsCompleted);
        wire.AssertEffects(launches: 1, writes: 1);
        Assert.Equal(4, wire.AuthorityChecks.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_denied_renewal_closes_the_child_without_an_input_or_output(bool serviceMode)
    {
        await using var wire = new Fixture(serviceMode);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        var session = new SessionId(first.Offer.SessionId);

        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        wire.Withdraw(session);
        await wire.DispatchAsync(await RenewAndReadDecisionAsync(wire, renewal, allowed: false));
        await process.Disposed.WaitAsync(Deadline);
        await wire.ExpectPublisherCloseAsync(session);

        Assert.Equal(2, wire.AuthorityChecks.Count);
        Assert.Equal(1, wire.ToSenderCount);
        wire.AssertEffects(launches: 1, writes: 1);
    }

    [Theory]
    [InlineData(ClockChange.Monotonic)]
    [InlineData(ClockChange.Utc)]
    [InlineData(ClockChange.UtcRollback)]
    public async Task A_late_allowed_renewal_closes_the_child_before_the_publisher_timer_fires(ClockChange change)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        var decision = await RenewAndReadDecisionAsync(wire, renewal, allowed: true);

        ExpireAfterRenewal(wire.PublisherClock, change);
        Assert.False(process.Disposed.IsCompleted);
        await wire.DispatchAsync(decision);
        await process.Disposed.WaitAsync(Deadline);
        await wire.ExpectPublisherCloseAsync(new(first.Offer.SessionId));
        Assert.Equal(1, wire.ToSenderCount);
        wire.AssertEffects(launches: 1, writes: 1);
    }

    [Theory]
    [InlineData(ClockChange.Monotonic, true)]
    [InlineData(ClockChange.Utc, true)]
    [InlineData(ClockChange.UtcRollback, true)]
    [InlineData(ClockChange.Monotonic, false)]
    [InlineData(ClockChange.Utc, false)]
    [InlineData(ClockChange.UtcRollback, false)]
    public async Task The_gateway_rejects_traffic_after_expiry_even_while_the_publisher_is_live(ClockChange change, bool renew)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        ExpireAfterRenewal(wire.GatewayClock, change);

        if (renew)
        {
            Assert.False(await wire.RenewAsync(wire.Epoch, renewal));
            Assert.Equal(2, wire.ToPublisher.WrittenCount);
        }
        else
        {
            process.Emit(Reply);
            var output = await wire.ReadPublisherOutputAsync(first.Offer, Reply);
            Assert.False(await wire.ForwardOutputAsync(wire.Epoch, output));
        }

        Assert.Equal(0, wire.ToSenderCount);
        Assert.Single(wire.AuthorityChecks);
        Assert.False(process.Disposed.IsCompleted);
        wire.AssertEffects(launches: 1, writes: 1);
    }

    [Fact]
    public async Task A_second_input_does_not_renew_the_lease_on_either_side()
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        var session = new SessionId(first.Offer.SessionId);
        wire.PublisherClock.Advance(MemberDispatchProtocol.RenewAfter);
        wire.GatewayClock.Advance(MemberDispatchProtocol.RenewAfter);

        var next = await AwaitPublisherCheckAsync(wire, session, 2, NextRequest);
        await DeliverDecisionAsync(wire, next, NextRequest, allowed: true);
        Assert.Equal(NextRequest, await process.NextInputAsync());
        wire.GatewayClock.Advance(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);

        process.Emit(Reply);
        var output = await wire.ReadPublisherOutputAsync(first.Offer, Reply);
        Assert.False(await wire.ForwardOutputAsync(wire.Epoch, output));
        Assert.Equal(0, wire.ToSenderCount);
        Assert.Equal(2, wire.AuthorityChecks.Count);

        wire.PublisherClock.Advance(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
        wire.PublisherClock.FireDueTimers();
        await process.Disposed.WaitAsync(Deadline);
        await wire.ExpectPublisherCloseAsync(session);
        wire.AssertEffects(launches: 1, writes: 2);
    }

    [Theory]
    [InlineData(WriterChange.Withdrawal)]
    [InlineData(WriterChange.Replacement)]
    [InlineData(WriterChange.MonotonicExpiry)]
    [InlineData(WriterChange.UtcExpiry)]
    public async Task A_renewal_waiting_for_the_publisher_writer_cannot_extend_a_lost_lease(WriterChange change)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        var renewal = await StartRenewalAsync(wire, first.Offer, 1);
        var heartbeat = new GatewayToNodeMessage { HeartbeatAck = new() };
        using var held = wire.ToPublisher.HoldNextWrite();
        var blockingWrite = wire.PublisherWriter.WriteAsync(heartbeat);
        await held.Entered;

        var waiting = wire.RenewAsync(wire.Epoch, renewal);
        Assert.False(waiting.IsCompleted);
        Assert.Single(wire.AuthorityChecks);
        var replacement = await ChangeWhileWaitingAsync(wire, first.Offer, change);
        held.Dispose();
        await blockingWrite.WaitAsync(Deadline);

        Assert.False(await waiting);
        Assert.Equal(heartbeat, await wire.ToPublisher.ReadAsync());
        if (replacement is { } epoch)
        {
            Assert.False(await wire.RenewAsync(wire.Epoch, renewal));
            Assert.False(await wire.RenewAsync(epoch, renewal));
            // No decision about the lease, only the end of its session.
            Assert.Equal(first.Offer.SessionId, (await wire.ToPublisher.ReadAsync()).CloseSession.SessionId);
            Assert.Equal(4, wire.ToPublisher.WrittenCount);
            Assert.Single(wire.AuthorityChecks);
        }
        else
        {
            var denial = (await wire.ToPublisher.ReadAsync()).MemberLeaseDecision;
            Assert.Equal(new MemberLeaseDecision { Check = renewal, Allowed = false }, denial);
            Assert.Equal(2, wire.AuthorityChecks.Count);
        }

        process.Emit(Reply);
        var output = await wire.ReadPublisherOutputAsync(first.Offer, Reply);
        Assert.False(await wire.ForwardOutputAsync(wire.Epoch, output));
        Assert.Equal(0, wire.ToSenderCount);
    }

    [Theory]
    [InlineData(WriterChange.Withdrawal)]
    [InlineData(WriterChange.Replacement)]
    [InlineData(WriterChange.MonotonicExpiry)]
    [InlineData(WriterChange.UtcExpiry)]
    public async Task An_output_waiting_for_the_consumer_writer_is_dropped_if_the_lease_changes(WriterChange change)
    {
        await using var wire = new Fixture(serviceMode: true);
        await wire.ConnectAsync();
        var (first, process) = await LaunchMemberAsync(wire);
        process.Emit(Reply);
        var output = await wire.ReadPublisherOutputAsync(first.Offer, Reply);
        var heartbeat = new GatewayToNodeMessage { HeartbeatAck = new() };
        using var held = wire.HoldConsumerWriter();
        var blockingWrite = wire.Table.SendToConnectionAsync(wire.Connection, heartbeat, default);
        await held.Entered;

        var waiting = wire.ForwardOutputAsync(wire.Epoch, output);
        Assert.False(waiting.IsCompleted);
        Assert.Single(wire.AuthorityChecks);
        var replacement = await ChangeWhileWaitingAsync(wire, first.Offer, change);
        held.Dispose();
        Assert.True(await blockingWrite.WaitAsync(Deadline));

        Assert.False(await waiting);
        if (replacement is { } epoch)
        {
            Assert.False(await wire.ForwardOutputAsync(wire.Epoch, output));
            Assert.False(await wire.ForwardOutputAsync(epoch, output));
        }
        Assert.Equal(1, wire.ToSenderCount);
        Assert.Equal(heartbeat, await wire.ReadConsumerAsync());
    }

    private static async Task<Guid?> ChangeWhileWaitingAsync(Fixture wire, MemberDispatchOffer first, WriterChange change)
    {
        switch (change)
        {
            case WriterChange.Replacement:
                var replacement = new Wire<GatewayToNodeMessage>(GatewayToNodeMessage.Parser);
                var epoch = await wire.RegisterPublisherAsync(new PublisherWriter(replacement));
                Assert.NotEqual(wire.Epoch, epoch);
                return epoch;
            case WriterChange.Withdrawal:
                wire.Withdraw(new(first.SessionId));
                break;
            case WriterChange.MonotonicExpiry:
                wire.GatewayClock.Advance(MemberDispatchProtocol.Lifetime, ClockChange.Monotonic);
                break;
            case WriterChange.UtcExpiry:
                wire.GatewayClock.Advance(MemberDispatchProtocol.Lifetime, ClockChange.Utc);
                break;
        }
        return null;
    }

    private static async Task<(MemberDispatchCheck Check, RecordingProcess Process)> LaunchMemberAsync(Fixture wire)
    {
        var first = await AwaitPublisherCheckAsync(wire, wire.OpenSession(member: true), 1, FirstRequest);
        await DeliverDecisionAsync(wire, first, FirstRequest, allowed: true);
        var process = await wire.NextLaunchAsync();
        Assert.Equal(FirstRequest, await process.NextInputAsync());
        return (first.Check, process);
    }

    private static async Task<MemberLeaseCheck> StartRenewalAsync(Fixture wire, MemberDispatchOffer first, ulong sequence) =>
        (await ReadRenewalAsync(wire, first, sequence)).MemberLeaseCheck;

    private static async Task<NodeToGatewayMessage> ReadRenewalAsync(Fixture wire, MemberDispatchOffer first, ulong sequence)
    {
        wire.PublisherClock.Advance(MemberDispatchProtocol.RenewAfter);
        wire.GatewayClock.Advance(MemberDispatchProtocol.RenewAfter);
        wire.PublisherClock.FireDueTimers();
        var message = await wire.FromPublisher.ReadAsync();
        var check = Assert.IsType<MemberLeaseCheck>(message.MemberLeaseCheck);
        Assert.Equal((first.SessionId, first.OfferId, sequence), (check.SessionId, check.LeaseId, check.SequenceNumber));
        AssertCanonicalId(check.Challenge);
        return message;
    }

    private static async Task<GatewayToNodeMessage> RenewAndReadDecisionAsync(Fixture wire, MemberLeaseCheck check, bool allowed)
    {
        Assert.Equal(allowed, await wire.RenewAsync(wire.Epoch, check));
        var decision = await wire.ToPublisher.ReadAsync();
        Assert.Equal(new MemberLeaseDecision { Check = check, Allowed = allowed }, decision.MemberLeaseDecision);
        return decision;
    }

    private static void ExpireAfterRenewal(ManualClock clock, ClockChange change) =>
        clock.Advance(change == ClockChange.UtcRollback
            ? MemberDispatchProtocol.Lifetime
            : MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter, change);
}
