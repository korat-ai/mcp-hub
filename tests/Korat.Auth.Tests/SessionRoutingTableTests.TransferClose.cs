using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Relay.V1;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Fact]
    public async Task TransferCloseFailedUnsubscribeDoesNotReportQueuedTransfer()
    {
        var failure = new InvalidOperationException("synthetic unsubscribe failure");
        var nats = new ReceiverNatsSubscription { BeforeDispose = () => Task.FromException(failure) };
        var withheld = new List<(Guid Attempt, string Session)>();
        var queuedAttempt = Guid.NewGuid();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CloseTransferInboxAsync(nats,
            () => nats.PushTransfer(Frame("queued"), queuedAttempt),
            (attempt, session, _) =>
            {
                withheld.Add((attempt, session));
                return Task.CompletedTask;
            }));

        Assert.Same(failure, error);
        Assert.Empty(withheld);
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task TransferCloseBufferedChannelFailureIsNotConfirmed()
    {
        var failure = new InvalidOperationException("synthetic inbox failure");
        var nats = new ReceiverNatsSubscription();
        var queuedAttempt = Guid.NewGuid();
        nats.BeforeDispose = () =>
        {
            // Leave a valid transfer in the tail so the fault is hidden until the channel is drained.
            nats.PushTransfer(Frame("buffered at unsubscribe"), Guid.NewGuid());
            nats.Messages.Writer.Complete(failure);
            return Task.CompletedTask;
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CloseTransferInboxAsync(nats,
            () => nats.PushTransfer(Frame("queued"), queuedAttempt),
            (_, _, _) => Task.CompletedTask));

        Assert.Same(failure, error);
        Assert.True(nats.Messages.Reader.Completion.IsFaulted);
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task TransferCloseDoesNotHideAnEarlyEndBehindQueuedReplies()
    {
        var nats = new ReceiverNatsSubscription();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CloseTransferInboxAsync(nats, () =>
        {
            nats.PushTransfer(Frame("queued"), Guid.NewGuid());
            nats.PushTransfer(Frame("queued last"), Guid.NewGuid());
            nats.Messages.Writer.Complete();
        }, (_, _, _) => Task.CompletedTask));

        Assert.True(nats.Messages.Reader.Completion.IsCompletedSuccessfully);
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task TransferCloseReportsOnlyValidTransferIdentities()
    {
        var nats = new ReceiverNatsSubscription();
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        var withheld = new List<(Guid Attempt, string Session)>();
        var lastFrame = Frame("last queued body");
        lastFrame.Frame.SessionId = "second-backend-session";

        await CloseTransferInboxAsync(nats, () =>
        {
            // The first buffered item can already have been dequeued by ReadAllAsync when cancellation wins.
            nats.PushTransfer(Frame("first queued body"), first);
            Assert.True(nats.Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = [] }));
            Assert.True(nats.Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = [0, 1] }));
            var malformed = new byte[19];
            malformed[1] = 1;
            Assert.True(Guid.NewGuid().TryWriteBytes(malformed.AsSpan(2, 16), bigEndian: true, out _));
            // The zero tag in the payload must not be mistaken for a valid Protobuf frame.
            Assert.True(nats.Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = malformed }));
            var unsupported = Frame("unsupported version");
            var unknownVersion = new byte[18 + unsupported.CalculateSize()];
            unknownVersion[1] = 2;
            Assert.True(Guid.NewGuid().TryWriteBytes(unknownVersion.AsSpan(2, 16), bigEndian: true, out _));
            unsupported.WriteTo(unknownVersion.AsSpan(18));
            Assert.True(nats.Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = unknownVersion }));
            nats.Push(Frame("ordinary frame"));
            nats.PushTransfer(Frame("zero attempt"), Guid.Empty);
            var missingSession = Frame("missing session");
            missingSession.Frame.SessionId = " ";
            nats.PushTransfer(missingSession, Guid.NewGuid());
            nats.PushTransfer(new GatewayToNodeMessage
            {
                CloseSession = new CloseSession { SessionId = "backend-session" }
            }, Guid.NewGuid());
            nats.PushTransfer(lastFrame, last);
        }, (attempt, session, _) =>
        {
            withheld.Add((attempt, session));
            return Task.CompletedTask;
        });

        Assert.Equal(new[] { (first, "backend-session"), (last, "second-backend-session") }, withheld);
        Assert.Equal(1, nats.Disposals);
        Assert.True(nats.Messages.Reader.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task TransferCloseWithholdingFailureDoesNotSkipRemainingIdentities()
    {
        var nats = new ReceiverNatsSubscription();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var withheld = new List<(Guid Attempt, string Session)>();

        await CloseTransferInboxAsync(nats, () =>
        {
            nats.PushTransfer(Frame("first queued body"), first);
            nats.PushTransfer(Frame("second queued body"), second);
        }, (attempt, session, _) =>
        {
            withheld.Add((attempt, session));
            return attempt == first
                ? Task.FromException(new InvalidOperationException("synthetic withholding failure"))
                : Task.CompletedTask;
        });

        Assert.Equal(new[] { (first, "backend-session"), (second, "backend-session") }, withheld);
        Assert.Equal(1, nats.Disposals);
        Assert.True(nats.Messages.Reader.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task TransferCloseStopsWaitingForAnUnresponsiveReceiptAndStillChecksTheChannel()
    {
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription();
        var fault = new InvalidOperationException("synthetic terminal failure");
        var first = Guid.NewGuid();
        var seen = new List<Guid>();
        CancellationToken receiptToken = default;
        nats.BeforeDispose = () =>
        {
            nats.Messages.Writer.Complete(fault);
            return Task.CompletedTask;
        };
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CloseTransferInboxAsync(nats, () =>
            {
                nats.PushTransfer(Frame("stalled"), first);
                nats.PushTransfer(Frame("unconfirmed"), Guid.NewGuid());
            }, (id, _, token) =>
            {
                seen.Add(id);
                receiptToken = token;
                return stalled.Task; // Deliberately ignore the deadline.
            }, cleanupTimeout: TimeSpan.FromSeconds(20)));
            Assert.Same(fault, error);
            Assert.Equal(first, Assert.Single(seen));
            Assert.True(receiptToken.IsCancellationRequested);
        }
        finally
        {
            stalled.TrySetResult();
        }
    }

    [Fact]
    public async Task TransferCloseCanceledSetupDoesNotReportUnreadTransfers()
    {
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription { ReleaseSetup = releaseSetup.Task };
        using var request = new CancellationTokenSource();
        var delivered = new List<Guid?>();
        var withheld = new List<Guid>();
        var subscribe = nats.CreateBackplane().SubscribeTransferAsync(Employee, (_, attempt, _) =>
        {
            delivered.Add(attempt);
            return Task.CompletedTask;
        }, request.Token, (attempt, _, _) =>
        {
            withheld.Add(attempt);
            return Task.CompletedTask;
        });
        try
        {
            await nats.SetupStarted.Task.WaitAsync(Deadline);
            nats.PushTransfer(Frame("buffered during setup"), Guid.NewGuid());
            request.Cancel();
        }
        finally
        {
            releaseSetup.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribe.WaitAsync(Deadline));
        Assert.Empty(delivered);
        Assert.Empty(withheld);
        Assert.Equal(1, nats.Disposals);
    }

    private static async Task CloseTransferInboxAsync(ReceiverNatsSubscription nats, Action enqueue,
        Func<Guid, string, CancellationToken, Task> onWithheld, TimeSpan? cleanupTimeout = null)
    {
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admittedAttempt = Guid.NewGuid();
        var admittedFrame = Frame("admitted body");
        var delivered = new List<(GatewayToNodeMessage Message, Guid? Attempt)>();
        var subscription = await nats.CreateBackplane().SubscribeTransferAsync(Employee, async (message, attempt, token) =>
        {
            delivered.Add((message, attempt));
            using var registration = token.Register(() => canceling.TrySetResult());
            admitted.TrySetResult();
            await release.Task.WaitAsync(Deadline);
        }, default, onWithheld);
        Task closing;
        try
        {
            nats.PushTransfer(admittedFrame, admittedAttempt);
            await admitted.Task.WaitAsync(Deadline);
            enqueue();
            closing = Assert.IsAssignableFrom<IObservedSubscription>(subscription).DisposeObservedAsync().AsTask();
            await canceling.Task.WaitAsync(Deadline);
            Assert.False(closing.IsCompleted);
            Assert.Equal(0, nats.Disposals);
        }
        finally
        {
            release.TrySetResult();
        }
        try
        {
            await closing.WaitAsync(cleanupTimeout ?? Deadline);
        }
        finally
        {
            Assert.Equal((admittedFrame, (Guid?)admittedAttempt), Assert.Single(delivered));
        }
    }
}
