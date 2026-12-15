using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_single_request_outlives_its_first_lease_through_independent_renewals(bool serviceMode)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var inputCheck = await fixture.NextCheckAsync(offer);
        var replyDelay = TimeSpan.FromSeconds(1);
        fixture.Clock.Elapse(replyDelay);
        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(inputCheck, FirstRequest) });
        await pending.WaitAsync(TestDeadline);
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());

        var previousChallenge = inputCheck.Challenge;
        var untilNextRenewal = MemberDispatchProtocol.RenewAfter - replyDelay;
        for (var index = 0; index < 3; index++)
        {
            fixture.Clock.Elapse(untilNextRenewal);
            fixture.Clock.FireDueTimers();
            var renewal = await fixture.NextLeaseCheckAsync();
            Assert.Equal(offer.SessionId, renewal.SessionId);
            Assert.Equal(offer.OfferId, renewal.LeaseId);
            Assert.Equal((ulong)index + 1, renewal.SequenceNumber);
            Assert.True(Guid.TryParseExact(renewal.Challenge, "N", out _));
            Assert.NotEqual(previousChallenge, renewal.Challenge);
            previousChallenge = renewal.Challenge;

            fixture.Clock.Elapse(replyDelay);
            await fixture.DispatchAsync(serviceMode, new() { MemberLeaseDecision = LeaseDecision(renewal) });
        }

        fixture.AssertEffects(launches: 1, writes: 1);
        Assert.Equal(1, fixture.ChecksSent);
        Assert.Equal(3, fixture.LeaseChecksSent);
        var process = Assert.Single(fixture.Processes);
        Assert.Equal(0, process.DisposeCount);
        process.Emit(SyntheticReply);
        var output = await fixture.NextMemberOutputAsync();
        Assert.Equal(offer.OfferId, output.LeaseId);
        Assert.Equal(offer.SessionId, output.Frame.SessionId);
        Assert.Equal("server_to_client", output.Frame.Direction);
        Assert.Equal(1UL, output.Frame.SequenceNumber);
        Assert.Equal(SyntheticReply, output.Frame.Ciphertext);
        fixture.AssertNoReplies();

        var nextOffer = Following(offer);
        var nextInput = fixture.OfferAsync(nextOffer);
        var nextCheck = await fixture.NextCheckAsync(nextOffer);
        Assert.NotEqual(previousChallenge, nextCheck.Challenge);
        fixture.AssertEffects(launches: 1, writes: 1);
        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(nextCheck, SecondRequest) });
        await nextInput.WaitAsync(TestDeadline);
        Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
    }

    [Fact]
    public async Task Eof_drains_the_last_authorized_output_and_disposes_the_child()
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        await fixture.AllowAsync(offer);
        var process = Assert.Single(fixture.Processes);

        process.Emit(SyntheticReply);
        process.CompleteOutput();

        var output = await fixture.NextMemberOutputAsync();
        Assert.Equal(offer.OfferId, output.LeaseId);
        Assert.Equal(SyntheticReply, output.Frame.Ciphertext);
        await process.Disposed.WaitAsync(TestDeadline);
        fixture.AssertNoReplies();
        fixture.AssertEffects(launches: 1, writes: 1);
    }

    [Fact]
    public async Task Disconnect_disposes_the_child_even_with_a_blocked_stdin_cancellation_callback()
    {
        await using var fixture = new Fixture();
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callbackReleased = new ManualResetEventSlim();
        CancellationTokenRegistration callback = default;
        fixture.AfterLaunch = process =>
        {
            process.WriteCompletion = flush.Task;
            process.OnStdinWrite = token => callback = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                callbackReleased.Wait();
            });
        };

        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        Task? disconnect = null;
        try
        {
            var check = await fixture.NextCheckAsync(offer);
            fixture.Decide(Allow(check, FirstRequest));
            Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
            var process = Assert.Single(fixture.Processes);

            disconnect = Task.Run(fixture.Disconnect);
            await callbackEntered.Task.WaitAsync(TestDeadline);
            await process.Disposed.WaitAsync(TestDeadline);
            fixture.AssertEffects(launches: 1, writes: 1);
        }
        finally
        {
            callbackReleased.Set();
            flush.TrySetResult();
            await callback.DisposeAsync();
            if (disconnect is not null)
                await disconnect.WaitAsync(TestDeadline);
        }
        await pending.WaitAsync(TestDeadline);
    }

    [Fact]
    public async Task A_blocked_stdin_flush_cannot_keep_the_child_past_expiry()
    {
        await using var fixture = new Fixture();
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.AfterLaunch = process => process.WriteCompletion = flush.Task;
        try
        {
            var offer = Offer();
            var input = fixture.OfferAsync(offer);
            var first = await fixture.NextCheckAsync(offer);
            fixture.Decide(Allow(first, FirstRequest));
            Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
            var process = Assert.Single(fixture.Processes);

            fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
            fixture.Clock.FireDueTimers();
            Assert.Equal(offer.OfferId, (await fixture.NextLeaseCheckAsync()).LeaseId);
            fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
            fixture.Clock.FireDueTimers();

            await process.Disposed.WaitAsync(TestDeadline);
            await input.WaitAsync(TestDeadline);
            fixture.AssertEffects(launches: 1, writes: 1);
        }
        finally
        {
            flush.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_hard_deadline_runs_from_when_the_check_started(bool renewed)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var first = await fixture.NextCheckAsync(offer);
        var replyDelay = TimeSpan.FromSeconds(1);
        fixture.Clock.Elapse(replyDelay);
        fixture.Decide(Allow(first, FirstRequest));
        await pending.WaitAsync(TestDeadline);
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
        var process = Assert.Single(fixture.Processes);

        fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter - replyDelay);
        fixture.Clock.FireDueTimers();
        var renewal = await fixture.NextLeaseCheckAsync();
        if (renewed)
        {
            fixture.Clock.Elapse(replyDelay);
            fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));
            fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter - replyDelay);
            fixture.Clock.FireDueTimers();
            var second = await fixture.NextLeaseCheckAsync();
            Assert.Equal(2UL, second.SequenceNumber);
        }

        fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
        fixture.Clock.FireDueTimers();
        await process.Disposed.WaitAsync(TestDeadline);
        Assert.Equal(1, process.DisposeCount);
    }

    [Fact]
    public async Task A_silent_gateway_cannot_keep_a_process_alive_even_when_close_cannot_be_written()
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.CloseCompletion = id => id == offer.SessionId ? close.Task : Task.CompletedTask;

        try
        {
            var ownerId = NewId();
            await fixture.DeliverOrdinaryFrameAsync(ownerId, SecondRequest);
            Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
            var owner = Assert.Single(fixture.Processes);

            await fixture.AllowAsync(offer);
            var member = fixture.Processes.Last();
            fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
            fixture.Clock.FireDueTimers();
            var renewal = await fixture.NextLeaseCheckAsync();
            Assert.Equal(offer.OfferId, renewal.LeaseId);

            fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
            fixture.Clock.FireDueTimers();
            await member.Disposed.WaitAsync(TestDeadline);
            Assert.Equal(1, member.DisposeCount);
            Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());

            fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));
            await fixture.OfferAsync(Following(offer)).WaitAsync(TestDeadline);
            fixture.AssertEffects(launches: 2, writes: 2);
            Assert.Equal(1, fixture.ChecksSent);

            owner.Emit(SyntheticReply);
            var ownerReply = await fixture.NextReplyAsync();
            Assert.Equal(ownerId, ownerReply.SessionId);
            Assert.Equal(SyntheticReply, ownerReply.Ciphertext);
            Assert.Equal(0, owner.DisposeCount);
            fixture.AssertNoReplies();
        }
        finally
        {
            close.TrySetResult();
        }
    }

    [Theory]
    [InlineData("monotonic")]
    [InlineData("UTC")]
    [InlineData("UTC moved backwards")]
    public async Task A_late_renewal_cannot_revive_a_lease_before_its_expiry_callback(string clock)
    {
        await using var fixture = new Fixture();
        await fixture.AllowAsync(Offer());
        var process = Assert.Single(fixture.Processes);
        fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
        fixture.Clock.FireDueTimers();
        var renewal = await fixture.NextLeaseCheckAsync();

        var elapsed = clock == "UTC moved backwards"
            ? -MemberDispatchProtocol.Lifetime
            : MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter;
        fixture.Clock.Elapse(elapsed, monotonic: clock == "monotonic", wall: clock != "monotonic");
        fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));

        await process.Disposed.WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: 1, writes: 1);
        fixture.AssertNoReplies();
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("wrong session")]
    [InlineData("wrong lease")]
    [InlineData("wrong challenge")]
    [InlineData("wrong sequence")]
    [InlineData("replayed")]
    [InlineData("renewal write failed")]
    [InlineData("profile removed")]
    [InlineData("gateway close")]
    [InlineData("disconnected")]
    public async Task Uncertain_renewal_terminates_the_existing_child_and_cannot_reopen_it(string reason)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        await fixture.AllowAsync(offer);
        var process = Assert.Single(fixture.Processes);

        if (reason == "renewal write failed")
            fixture.LeaseCheckFailure = new IOException("synthetic renewal write failure");
        if (reason == "profile removed")
            fixture.Locals = [];
        fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
        fixture.Clock.FireDueTimers();

        if (reason != "profile removed")
        {
            var renewal = await fixture.NextLeaseCheckAsync();
            switch (reason)
            {
                case "denied":
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal, allowed: false));
                    break;
                case "wrong session":
                    var wrongSession = renewal.Clone();
                    wrongSession.SessionId = NewId();
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(wrongSession));
                    break;
                case "wrong lease":
                    var wrongLease = renewal.Clone();
                    wrongLease.LeaseId = NewId();
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(wrongLease));
                    break;
                case "wrong challenge":
                    var wrongChallenge = renewal.Clone();
                    wrongChallenge.Challenge = NewId();
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(wrongChallenge));
                    break;
                case "wrong sequence":
                    var wrongSequence = renewal.Clone();
                    wrongSequence.SequenceNumber++;
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(wrongSequence));
                    break;
                case "replayed":
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));
                    break;
                case "gateway close":
                    await fixture.DispatchAsync(serviceMode: true, new() { CloseSession = new() { SessionId = offer.SessionId } });
                    break;
                case "disconnected":
                    fixture.Disconnect();
                    break;
            }

            await process.Disposed.WaitAsync(TestDeadline);
            fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(renewal));
        }
        else
        {
            await process.Disposed.WaitAsync(TestDeadline);
            Assert.Equal(0, fixture.LeaseChecksSent);
            fixture.Locals = [Local()];
        }

        await fixture.OfferAsync(Following(offer)).WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: 1, writes: 1);
        Assert.Equal(1, fixture.ChecksSent);
    }

    [Theory]
    [InlineData("monotonic")]
    [InlineData("UTC")]
    [InlineData("profile changed")]
    [InlineData("renewed")]
    public async Task The_writer_uses_current_expiry_and_profile_after_waiting_to_send_output(string change)
    {
        await using var fixture = new Fixture();
        var writerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.WriteMemberOutput = async write =>
        {
            writerEntered.TrySetResult();
            await writerReleased.Task;
            try
            {
                write();
            }
            finally
            {
                writerFinished.TrySetResult();
            }
        };

        try
        {
            var offer = Offer();
            await fixture.AllowAsync(offer);
            var process = Assert.Single(fixture.Processes);
            process.Emit(SyntheticReply);
            await writerEntered.Task.WaitAsync(TestDeadline);

            switch (change)
            {
                case "profile changed":
                    fixture.Locals = [Local(profileId: NewId())];
                    break;
                case "renewed":
                    fixture.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
                    fixture.Clock.FireDueTimers();
                    fixture.Bridge.HandleMemberLeaseDecision(LeaseDecision(await fixture.NextLeaseCheckAsync()));
                    fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime - MemberDispatchProtocol.RenewAfter);
                    fixture.Clock.FireDueTimers();
                    break;
                default:
                    fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime, monotonic: change == "monotonic", wall: change == "UTC");
                    break;
            }

            writerReleased.TrySetResult();
            await writerFinished.Task.WaitAsync(TestDeadline);
            if (change == "renewed")
            {
                var output = await fixture.NextMemberOutputAsync();
                Assert.Equal(offer.OfferId, output.LeaseId);
                Assert.Equal(SyntheticReply, output.Frame.Ciphertext);
                Assert.Equal(0, process.DisposeCount);
            }
            else
            {
                await process.Disposed.WaitAsync(TestDeadline);
            }
            fixture.AssertNoReplies();
        }
        finally
        {
            writerReleased.TrySetResult();
        }
    }

    private static MemberLeaseDecision LeaseDecision(MemberLeaseCheck check, bool allowed = true) =>
        new() { Check = check.Clone(), Allowed = allowed };
}
