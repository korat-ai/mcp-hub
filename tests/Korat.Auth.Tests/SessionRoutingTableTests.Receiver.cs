namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancelled")]
    [InlineData("success-after-cancellation")]
    public async Task ReceiverConfirmationFollowsOriginalAdmittedWriteAcrossReplacement(string outcome)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var table = NewTable(backplane);
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingWriter
        {
            BeforeWrite = async token =>
            {
                admitted.SetResult();
                await release.Task.WaitAsync(Deadline);
                if (outcome == "failure") throw new InvalidOperationException();
                if (outcome == "cancelled") token.ThrowIfCancellationRequested();
            }
        };
        var confirmations = new List<string>();
        Task Confirm(string id)
        {
            confirmations.Add(id);
            return Task.CompletedTask;
        }
        var original = table.BeginSpaceStreamRegistration(Employee, writer, default, _ => Confirm("original"));
        await original.Registered.WaitAsync(Deadline);
        Assert.True(original.TryBindBackend(RecipientSession));
        var write = table.SendToConnectionAsync(Employee, Frame("admitted"), cancellation.Token);
        try
        {
            await admitted.Task.WaitAsync(Deadline);
            var replacement = table.BeginSpaceStreamRegistration(Employee, new RecordingWriter(), default,
                _ => Confirm("replacement"));
            await replacement.Registered.WaitAsync(Deadline);
            Assert.True(replacement.TryBindBackend(RecipientSession));
            Assert.True(await table.SendToConnectionAsync(Employee, Frame("current"), default));
            replacement.Close();
            await replacement.Cleanup.WaitAsync(Deadline);
            Assert.False(original.Cleanup.IsCompleted);
            Assert.Equal(["replacement"], confirmations);
            // Inbox disposal requests cancellation even if the admitted callback
            // goes on to return successfully. Only its awaited outcome is evidence.
            if (outcome is "success-after-cancellation" or "cancelled") cancellation.Cancel();
        }
        finally
        {
            release.TrySetResult();
        }
        var completed = outcome is "success" or "success-after-cancellation";
        Assert.Equal(completed, await write.WaitAsync(Deadline));
        await original.Cleanup.WaitAsync(Deadline);
        if (completed) Assert.Equal(["replacement", "original"], confirmations);
        else Assert.Equal(["replacement"], confirmations);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("dispose-failed")]
    [InlineData("subscribe-cancelled")]
    public async Task ReceiverConfirmationRequiresSuccessfulLateSubscriptionAndDisposal(string outcome)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var table = NewTable(backplane);
        var pending = backplane.DelayNextRegistration();
        var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var request = new CancellationTokenSource();
        var confirmations = 0;
        var original = table.BeginSpaceStreamRegistration(Employee, new RecordingWriter(), request.Token, _ =>
        {
            Interlocked.Increment(ref confirmations);
            return Task.CompletedTask;
        });
        var subscription = Assert.Single(backplane.Subscriptions);
        subscription.WaitBeforeDispose = disposal.Task;
        original.Close();
        try
        {
            Assert.False(original.Cleanup.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref confirmations));
            if (outcome == "subscribe-cancelled") request.Cancel();
            pending.SetResult();
            Assert.False(original.Registered.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref confirmations));
            if (outcome == "dispose-failed") disposal.SetException(new InvalidOperationException());
            else disposal.SetResult();
            if (outcome == "dispose-failed")
                await Assert.ThrowsAsync<InvalidOperationException>(() => original.Cleanup.WaitAsync(Deadline));
            else if (outcome == "subscribe-cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Cleanup.WaitAsync(Deadline));
            else
                await original.Cleanup.WaitAsync(Deadline);
        }
        finally
        {
            pending.TrySetResult();
            disposal.TrySetResult();
        }
        Assert.Equal(1, subscription.Disposals);
        Assert.Equal(outcome == "success" ? 1 : 0, Volatile.Read(ref confirmations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverLostConfirmationDoesNotBlockCleanupOrRetryOnShutdown(bool stalled)
    {
        var backplane = new SerializedConnectionBackplane();
        var table = NewTable(backplane);
        using var request = new CancellationTokenSource();
        var unanswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var received = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = table.BeginSpaceStreamRegistration(Employee, new RecordingWriter(), request.Token, token =>
        {
            Interlocked.Increment(ref attempts);
            received.TrySetResult(token);
            return stalled ? unanswered.Task : Task.FromException(new InvalidOperationException());
        });
        try
        {
            await registration.Registered.WaitAsync(Deadline);
            request.Cancel();
            registration.Close();
            var token = await received.Task.WaitAsync(Deadline);
            Assert.NotEqual(request.Token, token);
            Assert.True(token.CanBeCanceled);
            await registration.Cleanup.WaitAsync(Deadline);
            Assert.Equal(stalled, token.IsCancellationRequested);
            registration.Close();
        }
        finally
        {
            unanswered.TrySetResult();
            await table.DisposeAsync().AsTask().WaitAsync(Deadline);
        }
        Assert.Equal(1, Volatile.Read(ref attempts));
    }
}
