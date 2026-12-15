using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public partial class SessionRoutingTableTests
{
    private static readonly ConnectionId Employee = new("employee-connection");
    private static readonly ConnectionId Owner = new("owner-connection");
    private static readonly ConnectionId Colleague = new("colleague-connection");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DelayedConnectionMessages_DoNotFollowReusedConnectionId()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var original = new RecordingWriter();
        var replacement = new RecordingWriter();
        var owner = new RecordingWriter();
        var colleague = new RecordingWriter();
        await receiver.RegisterAgentStreamAsync(Employee, original, default);
        await receiver.RegisterAgentStreamAsync(Owner, owner, default);
        await receiver.RegisterAgentStreamAsync(Colleague, colleague, default);

        var oldFrame = await PublishAsync(sender, backplane, Employee, Frame("old notification"));
        var oldError = await PublishAsync(sender, backplane, Employee, new GatewayToNodeMessage
        {
            PayloadLimitExceeded = new PayloadLimitExceeded
            {
                SessionId = "backend-session", LimitName = "per_message_limit", LimitBytes = 1024
            }
        });
        var oldClose = await PublishAsync(sender, backplane, Employee,
            new GatewayToNodeMessage { CloseSession = new CloseSession { SessionId = "backend-session", Reason = "Revoked" } });

        await receiver.UnregisterAgentStreamAsync(Employee);
        await receiver.RegisterAgentStreamAsync(Employee, replacement, default);

        await oldFrame.DeliverAsync();
        await oldError.DeliverAsync();
        await oldClose.DeliverAsync();
        await oldFrame.DeliverAsync();
        await oldError.DeliverAsync();

        var newFrame = await PublishAsync(sender, backplane, Employee, Frame("current notification"));
        var ownerFrame = await PublishAsync(sender, backplane, Owner, Frame("owner response"));
        var colleagueFrame = await PublishAsync(sender, backplane, Colleague, Frame("colleague response"));
        await newFrame.DeliverAsync();
        await ownerFrame.DeliverAsync();
        await colleagueFrame.DeliverAsync();

        Assert.Empty(original.Written);
        Assert.Equal(Frame("current notification"), Assert.Single(replacement.Written));
        Assert.Equal(Frame("owner response"), Assert.Single(owner.Written));
        Assert.Equal(Frame("colleague response"), Assert.Single(colleague.Written));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedConnectionMessage_IsDroppedAfterRemoval_WhileStartedWriteCompletes(bool remote)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var enteredWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new RecordingWriter
        {
            BeforeWrite = async _ =>
            {
                enteredWriter.TrySetResult();
                await releaseWriter.Task.WaitAsync(Deadline);
            }
        };
        var replacement = new RecordingWriter();
        await receiver.RegisterAgentStreamAsync(Employee, original, default);

        var first = Frame("already writing");
        var queued = Frame("waiting for writer");
        // A backplane callback can queue behind a direct write even when the broker
        // invokes its own subscription callbacks one at a time.
        var admittedWrite = receiver.SendToConnectionAsync(Employee, first, default);
        await enteredWriter.Task.WaitAsync(Deadline);

        Task? removal = null;
        Task? waitingWrite = null;
        try
        {
            if (remote)
            {
                var nextDelivery = await PublishAsync(sender, backplane, Employee, queued);
                waitingWrite = nextDelivery.DeliverAsync();
            }
            else
            {
                waitingWrite = receiver.SendToConnectionAsync(Employee, queued, default);
            }
            Assert.False(waitingWrite.IsCompleted);

            removal = receiver.UnregisterAgentStreamAsync(Employee);
            await receiver.RegisterAgentStreamAsync(Employee, replacement, default).WaitAsync(Deadline);
            Assert.True(await receiver.SendToConnectionAsync(Employee, Frame("replacement"), default).WaitAsync(Deadline));
        }
        finally
        {
            releaseWriter.TrySetResult();
            Assert.True(await admittedWrite.WaitAsync(Deadline));
            if (waitingWrite is not null) await waitingWrite.WaitAsync(Deadline);
            if (removal is not null) await removal.WaitAsync(Deadline);
        }

        if (waitingWrite is Task<bool> localWrite) Assert.False(await localWrite);
        Assert.Equal(first, Assert.Single(original.Written));
        Assert.Equal(Frame("replacement"), Assert.Single(replacement.Written));
        Assert.Empty(backplane.PendingDeliveries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateSubscriptionSuccess_DisposesOnlyOriginalRegistration(bool replace)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var originalWriter = new RecordingWriter();
        var replacement = new RecordingWriter();
        var completion = backplane.DelayNextRegistration();
        var registration = receiver.RegisterAgentStreamAsync(Employee, originalWriter, default);
        var original = Assert.Single(backplane.Subscriptions);
        Assert.False(registration.IsCompleted);

        var removal = receiver.UnregisterAgentStreamAsync(Employee);
        if (replace) await receiver.RegisterAgentStreamAsync(Employee, replacement, default).WaitAsync(Deadline);

        completion.SetResult();
        await registration.WaitAsync(Deadline);
        await removal.WaitAsync(Deadline);
        Assert.Equal(1, original.Disposals);
        await original.DeliverAsync(Frame("expired registration").ToByteArray());
        Assert.Empty(originalWriter.Written);
        Assert.Empty(replacement.Written);

        if (replace)
        {
            var current = backplane.Subscriptions[1];
            Assert.Equal(0, current.Disposals);
            var delivery = await PublishAsync(sender, backplane, Employee, Frame("active registration"));
            await delivery.DeliverAsync();
            await receiver.UnregisterAgentStreamAsync(Employee);
            Assert.Equal(1, current.Disposals);
            Assert.Equal(Frame("active registration"), Assert.Single(replacement.Written));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSubscription_LeavesNoWriter_AndCannotRemoveReplacement(bool replace)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        var failed = new RecordingWriter();
        var replacement = new RecordingWriter();
        var completion = backplane.DelayNextRegistration();
        var registration = receiver.RegisterAgentStreamAsync(Employee, failed, default);
        var failedSubscription = Assert.Single(backplane.Subscriptions);

        if (replace) await receiver.RegisterAgentStreamAsync(Employee, replacement, default).WaitAsync(Deadline);
        completion.SetException(new InvalidOperationException("subscription setup failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.WaitAsync(Deadline));

        await failedSubscription.DeliverAsync(Frame("failed registration").ToByteArray());
        Assert.Equal(replace,
            await receiver.SendToConnectionAsync(Employee, Frame("direct after failure"), default));
        Assert.Empty(failed.Written);
        if (replace)
            Assert.Equal(Frame("direct after failure"), Assert.Single(replacement.Written));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExactCleanup_ObservesAdmittedWriterAfterCancellation(bool remote, bool writerFails)
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        using var writeCancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new RecordingWriter
        {
            BeforeWrite = async cancellationToken =>
            {
                entered.SetResult(cancellationToken);
                await release.Task.WaitAsync(Deadline);
                if (writerFails) throw new InvalidOperationException("late writer failure");
            }
        };
        var registration = receiver.BeginAgentStreamRegistration(Employee, original, default);
        await registration.Registered;
        var message = Frame("original write");
        Task admitted;
        if (remote)
        {
            var delivery = await PublishAsync(sender, backplane, Employee, message);
            admitted = delivery.DeliverAsync(writeCancellation.Token);
        }
        else
        {
            admitted = receiver.SendToConnectionAsync(Employee, message, writeCancellation.Token);
        }

        var replacement = new RecordingWriter();
        SessionRoutingTable.AgentStreamRegistration current;
        try
        {
            Assert.Equal(writeCancellation.Token, await entered.Task.WaitAsync(Deadline));
            registration.Close();
            await writeCancellation.CancelAsync();
            Assert.False(registration.Cleanup.IsCompleted);

            current = receiver.BeginAgentStreamRegistration(Employee, replacement, default);
            await current.Registered.WaitAsync(Deadline);
            registration.Close();
            Assert.False(current.Cleanup.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await admitted.WaitAsync(Deadline);
            await registration.Cleanup.WaitAsync(Deadline);
        }

        if (writerFails)
            Assert.Empty(original.Written);
        else
            Assert.Equal(message, Assert.Single(original.Written));
        Assert.Equal(1, backplane.Subscriptions[0].Disposals);
        Assert.Equal(0, backplane.Subscriptions[1].Disposals);
        Assert.True(await receiver.SendToConnectionAsync(Employee, Frame("current write"), default));
        Assert.Equal(Frame("current write"), Assert.Single(replacement.Written));
        current.Close();
        await current.Cleanup.WaitAsync(Deadline);
    }

    [Fact]
    public async Task ExactCleanup_ObservesSubscriptionThatReturnsAfterReplacement()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        var completion = backplane.DelayNextRegistration();
        var original = receiver.BeginAgentStreamRegistration(Employee, new RecordingWriter(), default);
        Assert.False(original.IsActive);
        var replacement = new RecordingWriter();
        var current = receiver.BeginAgentStreamRegistration(Employee, replacement, default);
        await current.Registered.WaitAsync(Deadline);

        original.Close();
        Assert.False(original.Cleanup.IsCompleted);
        completion.SetResult();
        await original.Registered.WaitAsync(Deadline);
        await original.Cleanup.WaitAsync(Deadline);
        Assert.False(original.IsActive);
        Assert.True(current.IsActive);

        Assert.Equal(1, backplane.Subscriptions[0].Disposals);
        Assert.Equal(0, backplane.Subscriptions[1].Disposals);
        Assert.True(await receiver.SendToConnectionAsync(Employee, Frame("current write"), default));
        Assert.Equal(Frame("current write"), Assert.Single(replacement.Written));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TableShutdown_WaitsForRetiredRegistration(bool pendingSubscription)
    {
        var backplane = new SerializedConnectionBackplane();
        var receiver = NewTable(backplane);
        var release = pendingSubscription
            ? backplane.DelayNextRegistration()
            : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = receiver.BeginAgentStreamRegistration(Employee, new RecordingWriter
        {
            BeforeWrite = _ =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(Deadline);
            }
        }, default);
        Task? write = null;
        Task? shutdown = null;
        try
        {
            if (!pendingSubscription)
            {
                await original.Registered.WaitAsync(Deadline);
                write = receiver.SendToConnectionAsync(Employee, Frame("in flight"), default);
                await entered.Task.WaitAsync(Deadline);
            }
            var next = receiver.BeginAgentStreamRegistration(Employee, new RecordingWriter(), default);
            await next.Registered.WaitAsync(Deadline);
            Assert.False(original.IsActive);
            Assert.True(next.IsActive);
            shutdown = receiver.DisposeAsync().AsTask();
            await next.Cleanup.WaitAsync(Deadline);
            Assert.False(original.Cleanup.IsCompleted);
            Assert.False(shutdown.IsCompleted);
            Assert.Throws<ObjectDisposedException>(() =>
                receiver.BeginAgentStreamRegistration(Employee, new RecordingWriter(), default));
        }
        finally
        {
            release.TrySetResult();
            await (shutdown ?? receiver.DisposeAsync().AsTask()).WaitAsync(Deadline);
        }
        Assert.True(original.Cleanup.IsCompletedSuccessfully);
        if (write is not null) await write.WaitAsync(Deadline);
        Assert.Equal(2, backplane.Subscriptions.Count);
        Assert.All(backplane.Subscriptions, subscription => Assert.Equal(1, subscription.Disposals));
    }

    [Fact]
    public async Task FailedWriter_DoesNotFallThroughOrRetireAnotherRegistration()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        var attempts = 0;
        var failed = receiver.BeginAgentStreamRegistration(Employee, new RecordingWriter
        {
            BeforeWrite = _ =>
            {
                attempts++;
                throw new InvalidOperationException("writer closed");
            }
        }, default);
        await failed.Registered.WaitAsync(Deadline);
        Assert.True(failed.IsActive);
        Assert.False(await receiver.SendToConnectionAsync(Employee, Frame("failed"), default));
        Assert.False(failed.IsActive);
        Assert.False(await receiver.SendToConnectionAsync(Employee, Frame("repeat"), default));
        Assert.Empty(backplane.PendingDeliveries);
        Assert.Equal(1, attempts);

        var nextWriter = new RecordingWriter();
        var next = receiver.BeginAgentStreamRegistration(Employee, nextWriter, default);
        await next.Registered.WaitAsync(Deadline);
        failed.Close();
        await failed.Cleanup.WaitAsync(Deadline);
        Assert.Equal(1, backplane.Subscriptions[0].Disposals);
        Assert.True(next.IsActive);
        Assert.True(await receiver.SendToConnectionAsync(Employee, Frame("next"), default));
        Assert.Equal(Frame("next"), Assert.Single(nextWriter.Written));
        next.Close();
        Assert.False(next.IsActive);
        await next.Cleanup.WaitAsync(Deadline);
    }

    [Fact]
    public async Task AlreadyCanceledRegistration_DoesNotDisplaceCurrentWriter()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        var writer = new RecordingWriter();
        await receiver.RegisterAgentStreamAsync(Employee, writer, default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            receiver.RegisterAgentStreamAsync(Employee, new RecordingWriter(), new CancellationToken(true)));

        Assert.Equal(0, Assert.Single(backplane.Subscriptions).Disposals);
        Assert.True(await receiver.SendToConnectionAsync(Employee, Frame("current write"), default));
        Assert.Equal(Frame("current write"), Assert.Single(writer.Written));
    }

    [Fact]
    public async Task CanceledPendingRegistration_DisposesLateSubscriptionAndNeverAdmitsWrites()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var receiver = NewTable(backplane);
        using var cancellation = new CancellationTokenSource();
        var writer = new RecordingWriter();
        var completion = backplane.DelayNextRegistration();
        var registration = receiver.BeginAgentStreamRegistration(Employee, writer, cancellation.Token);
        var subscription = Assert.Single(backplane.Subscriptions);

        await subscription.DeliverAsync(Frame("pending callback").ToByteArray());
        Assert.False(await receiver.SendToConnectionAsync(Employee, Frame("pending direct write"), default));
        await cancellation.CancelAsync();
        completion.SetResult();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => registration.Registered.WaitAsync(Deadline));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.Cleanup.WaitAsync(Deadline));
        Assert.Equal(1, subscription.Disposals);
        Assert.Empty(writer.Written);
    }

    [Fact]
    public async Task UnregisterFromItsOwnCallback_DoesNotWaitForSubscriptionDisposal()
    {
        var backplane = new SerializedConnectionBackplane();
        await using var sender = NewTable(backplane);
        await using var receiver = NewTable(backplane);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unregisterReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingWriter
        {
            BeforeWrite = async _ =>
            {
                await release.Task.WaitAsync(Deadline);
                await receiver.UnregisterAgentStreamAsync(Employee).WaitAsync(Deadline);
                unregisterReturned.SetResult();
            }
        };
        var registration = receiver.BeginAgentStreamRegistration(Employee, writer, default);
        await registration.Registered;
        var subscription = Assert.Single(backplane.Subscriptions);
        var delivery = await PublishAsync(sender, backplane, Employee, Frame("closing"));
        var callback = delivery.DeliverAsync();
        subscription.WaitBeforeDispose = callback;
        release.SetResult();

        await unregisterReturned.Task.WaitAsync(Deadline);
        await registration.Cleanup.WaitAsync(Deadline);
        Assert.Equal(1, subscription.Disposals);
        Assert.Equal(Frame("closing"), Assert.Single(writer.Written));
    }

    private static async Task<SerializedConnectionBackplane.Delivery> PublishAsync(
        SessionRoutingTable sender, SerializedConnectionBackplane backplane, ConnectionId target,
        GatewayToNodeMessage message)
    {
        Assert.True(await sender.SendToConnectionAsync(target, message, default).WaitAsync(Deadline));
        Assert.True(backplane.PendingDeliveries.TryDequeue(out var delivery));
        return Assert.IsType<SerializedConnectionBackplane.Delivery>(delivery);
    }

    private static GatewayToNodeMessage Frame(string payload) => new()
    {
        Frame = new RelayFrame { SessionId = "backend-session", Ciphertext = ByteString.CopyFromUtf8(payload) }
    };

    private static SessionRoutingTable NewTable(IRelayBackplane backplane) =>
        new(backplane, new UnusedRouteResolver(), NoopInspector(),
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            NullLogger<SessionRoutingTable>.Instance);

    private sealed class UnusedRouteResolver : ISessionRouteResolver
    {
        public Task<SessionRouteInfo?> ResolveAsync(SessionId sessionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingWriter : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public List<GatewayToNodeMessage> Written { get; } = [];
        public Func<CancellationToken, Task>? BeforeWrite { get; init; }
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);

        public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken)
        {
            if (BeforeWrite is not null) await BeforeWrite(cancellationToken);
            Written.Add(message);
        }
    }

    private sealed class SerializedConnectionBackplane : IRelayBackplane
    {
        public List<Subscription> Subscriptions { get; } = [];
        public Queue<Delivery> PendingDeliveries { get; } = [];
        private TaskCompletionSource? _nextRegistration;

        public TaskCompletionSource DelayNextRegistration()
        {
            _nextRegistration = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextRegistration;
        }

        public Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message,
            CancellationToken cancellationToken)
        {
            var recipients = Subscriptions.Where(sub => sub.Connection == target && sub.IsActive).ToArray();
            if (recipients.Length == 0) return Task.FromResult(false);
            PendingDeliveries.Enqueue(new Delivery(message.ToByteArray(), recipients));
            return Task.FromResult(true);
        }

        public async Task<IAsyncDisposable> SubscribeConnectionAsync(ConnectionId connection,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage, CancellationToken cancellationToken)
        {
            var subscription = new Subscription(connection, onMessage);
            Subscriptions.Add(subscription);
            var completion = _nextRegistration;
            _nextRegistration = null;
            if (completion is not null) await completion.Task.WaitAsync(Deadline);
            subscription.IsReady = true;
            return subscription;
        }

        public Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IAsyncDisposable> SubscribeNodeAsync(NodeId nodeId,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public sealed class Delivery(byte[] bytes, Subscription[] recipients)
        {
            public Task DeliverAsync(CancellationToken cancellationToken = default) =>
                Task.WhenAll(recipients.Select(sub => sub.DeliverAsync(bytes, cancellationToken)));
        }

        public sealed class Subscription(ConnectionId connection,
            Func<GatewayToNodeMessage, CancellationToken, Task> onMessage) : IAsyncDisposable
        {
            public ConnectionId Connection { get; } = connection;
            public bool IsReady { get; set; }
            public int Disposals { get; private set; }
            public Task? WaitBeforeDispose { get; set; }
            public bool IsActive => IsReady && Disposals == 0;

            public Task DeliverAsync(byte[] bytes, CancellationToken cancellationToken = default) =>
                onMessage(GatewayToNodeMessage.Parser.ParseFrom(bytes), cancellationToken);

            public async ValueTask DisposeAsync()
            {
                Disposals++;
                if (WaitBeforeDispose is { } callback) await callback;
            }
        }
    }
}
