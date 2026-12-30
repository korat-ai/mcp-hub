using System.Reflection;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    [Fact]
    public async Task NatsReceiverConfirmationAwaitsAdmittedWriteAndUnsubscribe()
    {
        var nats = new ReceiverNatsSubscription();
        await using var table = NewTable(nats.CreateBackplane());
        using var request = new CancellationTokenSource();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsubscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnsubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nats.BeforeDispose = async () =>
        {
            unsubscribing.SetResult();
            await releaseUnsubscribe.Task.WaitAsync(Deadline);
        };
        var writer = new RecordingWriter
        {
            BeforeWrite = async _ =>
            {
                writing.SetResult();
                await releaseWrite.Task.WaitAsync(Deadline);
            }
        };
        var confirmations = 0;
        var registration = table.BeginSpaceStreamRegistration(Employee, writer, request.Token, _ =>
        {
            Interlocked.Increment(ref confirmations);
            return Task.CompletedTask;
        });
        try
        {
            await registration.Registered.WaitAsync(Deadline);
            var setupToken = await nats.SetupStarted.Task.WaitAsync(Deadline);
            Assert.True(setupToken.CanBeCanceled);
            Assert.True(registration.TryBindBackend(RecipientSession));
            nats.Push(Frame("admitted"));
            await writing.Task.WaitAsync(Deadline);
            request.Cancel();
            Assert.False(setupToken.IsCancellationRequested);
            registration.Close();
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.False(unsubscribing.Task.IsCompleted);
            releaseWrite.SetResult();
            await unsubscribing.Task.WaitAsync(Deadline);
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref confirmations));
            releaseUnsubscribe.SetResult();
            await registration.Cleanup.WaitAsync(Deadline);
        }
        finally
        {
            releaseWrite.TrySetResult();
            releaseUnsubscribe.TrySetResult();
        }
        Assert.Single(writer.Written);
        Assert.Equal(1, nats.Disposals);
        Assert.Equal(1, Volatile.Read(ref confirmations));
    }

    [Theory]
    [InlineData("unsubscribe-fault")]
    [InlineData("unsubscribe-cancelled")]
    [InlineData("buffered-channel-fault")]
    [InlineData("buffered-channel-cancelled")]
    public async Task NatsReceiverWithFailedUnsubscribeOrChannelDoesNotConfirm(string outcome)
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var nats = new ReceiverNatsSubscription();
        var fault = new InvalidOperationException("synthetic inbox failure");
        nats.BeforeDispose = () =>
        {
            // The reader loop has already stopped. A queued frame hides the channel's
            // terminal failure until the adapter discards the remainder.
            if (outcome.StartsWith("buffered-channel", StringComparison.Ordinal))
            {
                nats.Push(Frame("discarded after close"));
                nats.Messages.Writer.Complete(outcome == "buffered-channel-fault" ? fault : new OperationCanceledException(canceled.Token));
                return Task.CompletedTask;
            }
            return outcome == "unsubscribe-fault" ? Task.FromException(fault) : Task.FromCanceled(canceled.Token);
        };
        await using var table = NewTable(nats.CreateBackplane());
        var writer = new RecordingWriter();
        var confirmations = 0;
        var registration = table.BeginSpaceStreamRegistration(Employee, writer, default, _ =>
        {
            Interlocked.Increment(ref confirmations);
            return Task.CompletedTask;
        });
        await registration.Registered.WaitAsync(Deadline);
        registration.Close();
        if (outcome.EndsWith("cancelled", StringComparison.Ordinal))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.Cleanup.WaitAsync(Deadline));
        else
            Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() => registration.Cleanup.WaitAsync(Deadline)));
        Assert.Empty(writer.Written);
        Assert.Equal(1, nats.Disposals);
        Assert.Equal(0, Volatile.Read(ref confirmations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NatsLateSubscriptionIsDisposedBeforeTrackedRegistrationCompletes(bool cancelSetup)
    {
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription { ReleaseSetup = releaseSetup.Task };
        await using var table = NewTable(nats.CreateBackplane());
        using var request = new CancellationTokenSource();
        var confirmations = 0;
        var registration = table.BeginSpaceStreamRegistration(Employee, new RecordingWriter(), request.Token, _ =>
        {
            Interlocked.Increment(ref confirmations);
            return Task.CompletedTask;
        });
        try
        {
            var setupToken = await nats.SetupStarted.Task.WaitAsync(Deadline);
            registration.Close();
            if (cancelSetup) request.Cancel();
            Assert.Equal(cancelSetup, setupToken.IsCancellationRequested);
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(0, nats.Disposals);
        }
        finally
        {
            releaseSetup.TrySetResult();
        }
        if (cancelSetup)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.Cleanup.WaitAsync(Deadline));
        else
            await registration.Cleanup.WaitAsync(Deadline);
        Assert.Equal(1, nats.Disposals);
        Assert.Equal(cancelSetup ? 0 : 1, Volatile.Read(ref confirmations));
    }

    [Fact]
    public async Task NatsObservedDisposalDistinguishesReaderCancellationFromRequestedShutdown()
    {
        using var unexpected = new CancellationTokenSource();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription { Reader = new CanceledNatsReader(unexpected.Token, closed.Task) };
        var subscription = await nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee,
            (_, _) => Task.CompletedTask, default);
        unexpected.Cancel();
        closed.SetResult();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Assert.IsAssignableFrom<IObservedSubscription>(subscription).DisposeObservedAsync().AsTask().WaitAsync(Deadline));
        Assert.Equal(unexpected.Token, error.CancellationToken);
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task NatsObservedDisposalStillUnsubscribesAfterCancellationCallbackThrows()
    {
        var nats = new ReceiverNatsSubscription();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("synthetic cancellation callback failure");
        var subscription = await nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee, async (_, token) =>
        {
            using var registration = token.Register(() =>
            {
                canceling.SetResult();
                throw failure;
            });
            entered.SetResult();
            await release.Task.WaitAsync(Deadline);
        }, default);
        Task disposal;
        try
        {
            nats.Push(Frame("admitted"));
            await entered.Task.WaitAsync(Deadline);
            disposal = Assert.IsAssignableFrom<IObservedSubscription>(subscription).DisposeObservedAsync().AsTask();
            await canceling.Task.WaitAsync(Deadline);
            Assert.Equal(0, nats.Disposals);
        }
        finally
        {
            release.TrySetResult();
        }
        var error = await Assert.ThrowsAsync<AggregateException>(() => disposal.WaitAsync(Deadline));
        Assert.Same(failure, Assert.Single(error.InnerExceptions));
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task NatsObservedSubscribeBoundsSetupWithoutCallerCancellation()
    {
        var nats = new ReceiverNatsSubscription
        {
            Options = NatsOpts.Default with { CommandTimeout = TimeSpan.FromMilliseconds(50) },
            HonorSetupCancellation = true,
            ReleaseSetup = new TaskCompletionSource().Task
        };
        var subscribe = nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee,
            (_, _) => Task.CompletedTask, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribe.WaitAsync(Deadline));
        Assert.True((await nats.SetupStarted.Task.WaitAsync(Deadline)).IsCancellationRequested);
        Assert.Equal(0, nats.Disposals);
    }

    [Fact]
    public async Task NatsObservedInboxClosedDuringConfirmationIsRejected()
    {
        var pong = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription { Confirmation = pong.Task };
        var subscribe = nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee,
            (_, _) => Task.CompletedTask, default);
        await nats.Confirming.Task.WaitAsync(Deadline);
        nats.Messages.Writer.Complete();
        pong.SetResult(TimeSpan.Zero);
        await Assert.ThrowsAsync<InvalidOperationException>(() => subscribe.WaitAsync(Deadline));
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task NatsObservedConfirmationTimeoutAwaitsUnsubscribe()
    {
        var nats = new ReceiverNatsSubscription
        {
            Options = NatsOpts.Default with { CommandTimeout = TimeSpan.FromMilliseconds(250) },
            Confirmation = new TaskCompletionSource<TimeSpan>().Task
        };
        var subscribe = nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee,
            (_, _) => Task.CompletedTask, default);
        await nats.Confirming.Task.WaitAsync(Deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribe.WaitAsync(Deadline));
        Assert.False((await nats.SetupStarted.Task).IsCancellationRequested);
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task NatsObservedConfirmationFailureSurfacesFailedCleanup()
    {
        var cleanup = new InvalidOperationException("synthetic unsubscribe error");
        var nats = new ReceiverNatsSubscription
        {
            Confirmation = Task.FromException<TimeSpan>(new IOException("synthetic ping error")),
            BeforeDispose = () => Task.FromException(cleanup)
        };
        var subscribe = nats.CreateBackplane().SubscribeObservedConnectionAsync(Employee,
            (_, _) => Task.CompletedTask, default);
        Assert.Same(cleanup, await Assert.ThrowsAsync<InvalidOperationException>(() => subscribe.WaitAsync(Deadline)));
        Assert.Equal(1, nats.Disposals);
    }

    [Fact]
    public async Task NatsOrdinarySubscriptionKeepsBestEffortUnsubscribe()
    {
        var confirmed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nats = new ReceiverNatsSubscription
        {
            BeforeDispose = () => Task.FromException(new InvalidOperationException()),
            Confirmation = confirmed.Task,
        };
        var pending = nats.CreateBackplane().SubscribeConnectionAsync(Employee, (_, _) => Task.CompletedTask, default);
        await nats.Confirming.Task.WaitAsync(Deadline);
        Assert.True(nats.SetupStarted.Task.IsCompletedSuccessfully);
        Assert.False(pending.IsCompleted);
        confirmed.SetResult(TimeSpan.Zero);
        var subscription = await pending.WaitAsync(Deadline);
        await subscription.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(1, nats.Disposals);
    }

    private sealed class CanceledNatsReader(CancellationToken token, Task closed) : ChannelReader<NatsMsg<byte[]>>
    {
        public override Task Completion => closed;

        public override bool TryRead(out NatsMsg<byte[]> item)
        {
            item = default;
            return false;
        }

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            await closed.WaitAsync(Deadline);
            throw new OperationCanceledException(token);
        }
    }

    internal sealed class ReceiverNatsSubscription
    {
        internal readonly Channel<NatsMsg<byte[]>> Messages = Channel.CreateUnbounded<NatsMsg<byte[]>>();
        internal readonly TaskCompletionSource<CancellationToken> SetupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ChannelReader<NatsMsg<byte[]>>? Reader { get; init; }
        internal NatsOpts Options { get; init; } = NatsOpts.Default;
        internal bool HonorSetupCancellation { get; init; }
        internal Task ReleaseSetup { get; init; } = Task.CompletedTask;
        internal Func<Task>? BeforeDispose { get; set; }
        internal readonly TaskCompletionSource Confirming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<TimeSpan> Confirmation { get; init; } = Task.FromResult(TimeSpan.Zero);
        internal int Disposals;

        internal void Push(GatewayToNodeMessage message) =>
            Assert.True(Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = message.ToByteArray() }));

        internal void PushTransfer(GatewayToNodeMessage message, Guid attempt)
        {
            // The production wire order is marker, version, network-order attempt ID, frame.
            var bytes = new byte[18 + message.CalculateSize()];
            bytes[1] = 1;
            Assert.True(attempt.TryWriteBytes(bytes.AsSpan(2, 16), bigEndian: true, out _));
            message.WriteTo(bytes.AsSpan(18));
            Assert.True(Messages.Writer.TryWrite(new NatsMsg<byte[]> { Data = bytes }));
        }

        internal NatsRelayBackplane CreateBackplane()
        {
            var sub = Stub<INatsSub<byte[]>>((method, _) => method.Name switch
            {
                "get_Msgs" => Reader ?? Messages.Reader,
                nameof(IAsyncDisposable.DisposeAsync) => DisposeAsync(),
                _ => throw new NotSupportedException(method.Name)
            });
            var connection = Stub<INatsConnection>((method, args) => method.Name switch
            {
                "get_Opts" => Options,
                nameof(INatsConnection.PingAsync) => PingAsync((CancellationToken)args![0]!),
                nameof(INatsConnection.SubscribeCoreAsync) => SubscribeAsync(sub, (CancellationToken)args![4]!),
                _ => throw new NotSupportedException(method.Name)
            });
            return new(connection, NullLogger<NatsRelayBackplane>.Instance);
        }

        private ValueTask<TimeSpan> PingAsync(CancellationToken token)
        {
            Confirming.TrySetResult();
            return new(Confirmation.WaitAsync(token));
        }

        private async ValueTask<INatsSub<byte[]>> SubscribeAsync(INatsSub<byte[]> sub, CancellationToken token)
        {
            SetupStarted.SetResult(token);
            await ReleaseSetup.WaitAsync(Deadline, HonorSetupCancellation ? token : default);
            return sub;
        }

        private async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            if (BeforeDispose is not null) await BeforeDispose();
            Messages.Writer.TryComplete();
        }

        private static T Stub<T>(Func<MethodInfo, object?[]?, object?> invoke) where T : class
        {
            var stub = DispatchProxy.Create<T, SpaceMcpTelemetryTests.InterfaceStub>();
            ((SpaceMcpTelemetryTests.InterfaceStub)(object)stub).Handler = invoke;
            return stub;
        }
    }
}
