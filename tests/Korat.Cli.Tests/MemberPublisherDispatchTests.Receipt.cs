using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    private static void AssertReceipt(Fixture fixture, MemberDispatchOffer first) =>
        Assert.Equal(new MemberPublisherStopped
        {
            SessionId = first.SessionId, LeaseId = first.OfferId
        }, Assert.Single(fixture.StopAttempts));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_first_decision_requests_a_receipt_and_names_the_lease(bool optIn)
    {
        await using var fixture = new Fixture();
        var first = Offer();
        await fixture.AllowAsync(first, requestStopReceipt: optIn);
        await fixture.AllowAsync(Following(first), requestStopReceipt: !optIn);
        var process = Assert.Single(fixture.Processes);
        process.Emit(SyntheticReply);
        process.CompleteOutput();
        Assert.Equal(SyntheticReply, (await fixture.NextMemberOutputAsync()).Frame.Ciphertext);
        Assert.Equal(first.SessionId, await fixture.NextClosedAsync());

        await fixture.Bridge.CloseSessionAsync(first.SessionId);
        await fixture.OfferAsync(first.Clone());
        await fixture.DeliverOrdinaryFrameAsync(first.SessionId, SecondRequest);
        await fixture.Bridge.ShutdownAllAsync().WaitAsync(TestDeadline);
        Assert.Equal(1, process.DisposeCount);
        fixture.AssertEffects(launches: 1, writes: 2);
        if (optIn) AssertReceipt(fixture, first);
        else Assert.Empty(fixture.StopAttempts);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("mismatch")]
    [InlineData("null")]
    [InlineData("throws")]
    [InlineData("sealed")]
    public async Task Only_an_accepted_decision_with_no_launch_attempt_can_confirm_no_start(string outcome)
    {
        await using var fixture = new Fixture();
        var attempts = 0;
        fixture.BeforeLaunch = () =>
        {
            Interlocked.Increment(ref attempts);
            if (outcome == "throws") throw new IOException(LocalFailureDetail);
        };
        fixture.ReturnNullOnLaunch = outcome == "null";
        var first = Offer();
        var pending = fixture.OfferAsync(first);
        var decision = Allow(await fixture.NextCheckAsync(first), FirstRequest, requestStopReceipt: true);
        if (outcome == "denied") decision.Allowed = false;
        if (outcome == "mismatch") decision.Challenge = NewId();
        if (outcome == "sealed") fixture.Locals = []; // Profile gone before RequireInput.
        fixture.Decide(decision);
        await pending.WaitAsync(TestDeadline);
        Assert.Equal(first.SessionId, await fixture.NextClosedAsync());
        await fixture.Bridge.ShutdownAllAsync().WaitAsync(TestDeadline);
        Assert.Equal(outcome is "null" or "throws" ? 1 : 0, attempts);
        fixture.AssertEffects(launches: 0, writes: 0);
        if (outcome == "sealed") AssertReceipt(fixture, first);
        else Assert.Empty(fixture.StopAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_receipt_waits_for_underlying_writes_after_worker_cancellation(bool holdOutput)
    {
        await using var fixture = new Fixture();
        var input = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.AfterLaunch = process => process.WriteCompletion = input.Task;
        fixture.WriteMemberOutput = write =>
        {
            write();
            return output.Task;
        };
        fixture.StopCompletion = () =>
        {
            observed.TrySetResult(input.Task.IsCompleted && output.Task.IsCompleted);
            return Task.CompletedTask;
        };
        var first = Offer();
        var pending = fixture.OfferAsync(first);
        try
        {
            fixture.Decide(Allow(await fixture.NextCheckAsync(first), FirstRequest, requestStopReceipt: true));
            Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
            var process = Assert.Single(fixture.Processes);
            process.Emit(SyntheticReply);
            await fixture.NextMemberOutputAsync();
            var next = fixture.OfferAsync(Following(first));
            await fixture.Bridge.CloseSessionAsync(first.SessionId);
            await process.Disposed.WaitAsync(TestDeadline);
            await Task.WhenAll(pending, next).WaitAsync(TestDeadline);
            (holdOutput ? input : output).SetResult();
            Assert.Empty(fixture.StopAttempts);
            (holdOutput ? output : input).SetResult();
            Assert.True(await observed.Task.WaitAsync(TestDeadline));
            AssertReceipt(fixture, first);
            fixture.AssertEffects(launches: 1, writes: 1);
        }
        finally
        {
            input.TrySetResult();
            output.TrySetResult();
        }
    }

    [Fact]
    public async Task A_failed_stop_send_is_not_retried_and_does_not_close_other_sessions()
    {
        await using var fixture = new Fixture();
        var first = Offer();
        var sibling = Offer();
        var ownerId = NewId();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.StopCompletion = () =>
        {
            attempted.TrySetResult();
            throw new IOException(LocalFailureDetail);
        };
        await fixture.AllowAsync(first, requestStopReceipt: true);
        await fixture.AllowAsync(sibling);
        await fixture.DeliverOrdinaryFrameAsync(ownerId, SecondRequest);
        Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
        await fixture.Bridge.CloseSessionAsync(first.SessionId);
        await attempted.Task.WaitAsync(TestDeadline);
        await fixture.Bridge.CloseSessionAsync(first.SessionId);
        await fixture.AllowAsync(Following(sibling));
        await fixture.DeliverOrdinaryFrameAsync(ownerId, SecondRequest);
        Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
        fixture.AssertEffects(launches: 3, writes: 5);
        await fixture.Bridge.ShutdownAllAsync().WaitAsync(TestDeadline);
        AssertReceipt(fixture, first);
    }

    [Fact]
    public async Task A_disconnected_bridge_cannot_transfer_a_pending_stop_to_a_new_stream()
    {
        await using var previous = new Fixture();
        await using var current = new Fixture();
        var first = Offer();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await previous.AllowAsync(first, requestStopReceipt: true);
            Assert.Single(previous.Processes).OnDispose = () => exit.Task;
            await previous.Bridge.CloseSessionAsync(first.SessionId);
            Assert.Equal(first.SessionId, await previous.NextClosedAsync());
            previous.Disconnect();
            await current.AllowAsync(first.Clone());
        }
        finally
        {
            exit.TrySetResult();
        }
        await previous.Bridge.ShutdownAllAsync().WaitAsync(TestDeadline);
        Assert.Equal(0, Assert.Single(current.Processes).DisposeCount);
        await current.Bridge.ShutdownAllAsync().WaitAsync(TestDeadline);
        Assert.Empty(previous.StopAttempts);
        Assert.Empty(current.StopAttempts);
    }

    [Fact]
    public async Task Stalled_writes_cannot_confirm_stop_or_hold_bridge_disposal_open()
    {
        await using var fixture = new Fixture();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var clean = Offer();
        try
        {
            fixture.StopCompletion = () => stalled.Task;
            fixture.CloseCompletion = _ => stalled.Task;
            await fixture.AllowAsync(clean, requestStopReceipt: true);

            var output = Offer();
            await fixture.AllowAsync(output, requestStopReceipt: true);
            fixture.WriteMemberOutput = write =>
            {
                write();
                return stalled.Task;
            };
            fixture.Processes.Last().Emit(SyntheticReply);
            await fixture.NextMemberOutputAsync();

            var input = Offer();
            fixture.AfterLaunch = process => process.WriteCompletion = stalled.Task;
            var pending = fixture.OfferAsync(input);
            fixture.Decide(Allow(await fixture.NextCheckAsync(input), FirstRequest, requestStopReceipt: true));
            await fixture.NextWriteAsync();

            // These two workers have entered a write but have no Task to publish
            // yet. Reading the last writes before joining the workers misses them.
            var outputWorker = Offer();
            fixture.AfterLaunch = null;
            await fixture.AllowAsync(outputWorker, requestStopReceipt: true);
            fixture.WriteMemberOutput = write =>
            {
                write();
                release.Wait();
                return Task.CompletedTask;
            };
            fixture.Processes.Last().Emit(SyntheticReply);
            await fixture.NextMemberOutputAsync();
            var inputWorker = Offer();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.AfterLaunch = process => process.OnStdinWrite = _ =>
            {
                entered.TrySetResult();
                release.Wait();
            };
            var writing = fixture.OfferAsync(inputWorker);
            fixture.Decide(Allow(await fixture.NextCheckAsync(inputWorker), FirstRequest, requestStopReceipt: true));
            await entered.Task.WaitAsync(TestDeadline);

            var shutdown = fixture.Bridge.DisposeAsync().AsTask();
            await Task.WhenAll(fixture.Processes.Select(process => process.Disposed)).WaitAsync(TestDeadline);
            await pending.WaitAsync(TestDeadline);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            release.Set();
            await writing.WaitAsync(TestDeadline);
            AssertReceipt(fixture, clean);
        }
        finally
        {
            release.Set();
            stalled.TrySetResult();
        }
    }
}
