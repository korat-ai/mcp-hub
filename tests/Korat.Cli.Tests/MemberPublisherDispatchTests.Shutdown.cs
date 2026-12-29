namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    private const string ShutdownError = "Could not confirm local process shutdown.";
    private const string LocalFailureDetail = "/synthetic/private/process-stop-failure";

    [Fact]
    public async Task Shutdown_waits_for_a_process_that_starts_after_member_close()
    {
        using var releaseLaunch = new ManualResetEventSlim();
        await using var fixture = new Fixture();
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.AfterLaunch = process =>
        {
            process.OnDispose = () =>
            {
                disposeEntered.TrySetResult();
                return releaseDispose.Task;
            };
            launchEntered.TrySetResult();
            releaseLaunch.Wait();
        };

        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        Task shutdown;
        try
        {
            fixture.Decide(Allow(await fixture.NextCheckAsync(offer), FirstRequest, requestStopReceipt: true));
            await launchEntered.Task.WaitAsync(TestDeadline);
            await Task.Run(() => fixture.DispatchAsync(serviceMode: true,
                new() { CloseSession = new() { SessionId = offer.SessionId } })).WaitAsync(TestDeadline);
            Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());
            shutdown = await BeginTeardownAsync(fixture.Bridge.ShutdownAllAsync);

            releaseLaunch.Set();
            await disposeEntered.Task.WaitAsync(TestDeadline);
            Assert.False(shutdown.IsCompleted);
            Assert.Empty(fixture.StopAttempts);
            Assert.False(Assert.Single(fixture.Processes).Disposed.IsCompleted);
            fixture.AssertEffects(launches: 1, writes: 0);
        }
        finally
        {
            releaseLaunch.Set();
            releaseDispose.TrySetResult();
        }

        await shutdown.WaitAsync(TestDeadline);
        AssertReceipt(fixture, offer);
        var process = Assert.Single(fixture.Processes);
        Assert.True(process.Disposed.IsCompletedSuccessfully);
        await pending.WaitAsync(TestDeadline);
        Assert.Equal(1, process.DisposeCount);
        fixture.AssertEffects(launches: 1, writes: 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_bridge_disposals_wait_for_the_same_outcome(bool stopFails)
    {
        var fixture = new Fixture();
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.AfterLaunch = process => process.OnDispose = () =>
        {
            disposeEntered.TrySetResult();
            return releaseDispose.Task;
        };

        try
        {
            var offer = Offer();
            await fixture.AllowAsync(offer, requestStopReceipt: true);
            Task first;
            Task second;
            try
            {
                first = await BeginTeardownAsync(() => fixture.Bridge.DisposeAsync().AsTask());
                await disposeEntered.Task.WaitAsync(TestDeadline);
                second = await BeginTeardownAsync(() => fixture.Bridge.DisposeAsync().AsTask());
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                if (stopFails)
                    releaseDispose.TrySetException(new IOException(LocalFailureDetail));
                else
                    releaseDispose.TrySetResult();
            }

            if (stopFails)
            {
                await AssertSanitizedShutdownErrorAsync(first);
                await AssertSanitizedShutdownErrorAsync(second);
                Assert.Empty(fixture.StopAttempts);
            }
            else
            {
                await Task.WhenAll(first, second).WaitAsync(TestDeadline);
                AssertReceipt(fixture, offer);
            }

            Assert.Equal(1, Assert.Single(fixture.Processes).DisposeCount);
        }
        finally
        {
            await DisposeShutdownFixtureAsync(fixture, stopFails);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_synchronous_child_dispose_does_not_block_the_receive_dispatcher(bool serviceMode)
    {
        using var releaseDispose = new ManualResetEventSlim();
        await using var fixture = new Fixture();
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offer = Offer();
        await fixture.AllowAsync(offer);
        var first = Assert.Single(fixture.Processes);
        first.OnDispose = () =>
        {
            disposeEntered.TrySetResult();
            releaseDispose.Wait();
            return Task.CompletedTask;
        };

        var close = Task.Run(() => fixture.DispatchAsync(serviceMode,
            new() { CloseSession = new() { SessionId = offer.SessionId } }));
        Task shutdown;
        try
        {
            await disposeEntered.Task.WaitAsync(TestDeadline);
            await close.WaitAsync(TestDeadline);

            var next = Offer();
            await fixture.DispatchAsync(serviceMode, new() { MemberDispatchOffer = next }).WaitAsync(TestDeadline);
            var check = await fixture.NextCheckAsync(next);
            await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(check, SecondRequest) })
                .WaitAsync(TestDeadline);
            Assert.Equal(SecondRequest, await fixture.NextWriteAsync());

            // The other member can receive the matching reply before A's
            // synchronous DisposeAsync returns, in either command loop.
            var second = fixture.Processes.Last();
            Assert.NotSame(first, second);
            second.Emit(SyntheticReply);
            var reply = await fixture.NextMemberOutputAsync();
            Assert.Equal(next.SessionId, reply.Frame.SessionId);
            Assert.Equal(next.OfferId, reply.LeaseId);
            Assert.Equal(SyntheticReply, reply.Frame.Ciphertext);
            Assert.False(first.Disposed.IsCompleted);

            shutdown = await BeginTeardownAsync(fixture.Bridge.ShutdownAllAsync);
            Assert.False(shutdown.IsCompleted);
            Assert.False(first.Disposed.IsCompleted);
        }
        finally
        {
            releaseDispose.Set();
        }

        await shutdown.WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: 2, writes: 2);
        Assert.All(fixture.Processes, process =>
        {
            Assert.True(process.Disposed.IsCompletedSuccessfully);
            Assert.Equal(1, process.DisposeCount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_reports_a_failed_member_stop_and_still_disposes_other_sessions(bool lateLaunch)
    {
        using var releaseLaunch = new ManualResetEventSlim();
        var fixture = new Fixture();
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await fixture.DeliverOrdinaryFrameAsync(NewId(), SecondRequest).WaitAsync(TestDeadline);
            Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
            var owner = Assert.Single(fixture.Processes);

            fixture.AfterLaunch = process =>
            {
                process.OnDispose = () => throw new IOException(LocalFailureDetail);
                launchEntered.TrySetResult();
                if (lateLaunch)
                    releaseLaunch.Wait();
            };

            var offer = Offer();
            var pending = fixture.OfferAsync(offer);
            fixture.Decide(Allow(await fixture.NextCheckAsync(offer), FirstRequest));
            await launchEntered.Task.WaitAsync(TestDeadline);
            if (!lateLaunch)
            {
                await pending.WaitAsync(TestDeadline);
                Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
            }

            await Task.Run(() => fixture.DispatchAsync(serviceMode: true,
                new() { CloseSession = new() { SessionId = offer.SessionId } })).WaitAsync(TestDeadline);
            releaseLaunch.Set();
            await pending.WaitAsync(TestDeadline);
            var faulty = fixture.Processes.Last();
            await faulty.Disposed.WaitAsync(TestDeadline);
            Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());

            fixture.AfterLaunch = null;
            await fixture.AllowAsync(Offer());
            var healthy = fixture.Processes.Last();
            Assert.Equal(0, owner.DisposeCount);
            Assert.Equal(0, healthy.DisposeCount);

            await AssertSanitizedShutdownErrorAsync(fixture.Bridge.ShutdownAllAsync());
            await AssertSanitizedShutdownErrorAsync(fixture.Bridge.DisposeAsync().AsTask());
            Assert.Equal(1, fixture.UnconfirmedExits);
            fixture.AssertEffects(launches: 3, writes: lateLaunch ? 2 : 3);
            Assert.All(fixture.Processes, process =>
            {
                Assert.True(process.Disposed.IsCompletedSuccessfully);
                Assert.Equal(1, process.DisposeCount);
            });
        }
        finally
        {
            releaseLaunch.Set();
            await DisposeShutdownFixtureAsync(fixture, stopFails: true);
        }
    }

    // The outer task confirms the API returned, even with a synchronous child teardown.
    private static Task<Task> BeginTeardownAsync(Func<Task> teardown) =>
        Task.Factory.StartNew(teardown, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default)
            .WaitAsync(TestDeadline);

    private static async Task AssertSanitizedShutdownErrorAsync(Task teardown)
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => teardown.WaitAsync(TestDeadline));
        Assert.Equal(ShutdownError, failure.Message);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(LocalFailureDetail, failure.ToString());
    }

    private static async Task DisposeShutdownFixtureAsync(Fixture fixture, bool stopFails)
    {
        try { await fixture.DisposeAsync(); }
        catch (InvalidOperationException failure) when (stopFails && failure.Message == ShutdownError)
        {
            // Tests that induce a stop failure assert the teardown result themselves.
        }
    }
}
