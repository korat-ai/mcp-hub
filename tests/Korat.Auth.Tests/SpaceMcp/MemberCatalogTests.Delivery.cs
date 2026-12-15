using System.Runtime.CompilerServices;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LateDeliveryRegistrationCannotReplaceOrCloseTheNewActivation(bool subscribeFails, bool tearDownEarly)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inboxes = new List<OpeningInbox>();
        await using var routing = OpeningRoutingTable(subscribed: id => Assert.Equal(connection, id),
            subscribe: async receive =>
            {
                var inbox = new OpeningInbox(receive);
                inboxes.Add(inbox);
                if (inboxes.Count == 1) await release.Task.WaitAsync(TestTimeout);
                return inbox;
            });
        var admissionCalls = 0;
        var admission = OpeningStub<ISessionAdmission>((method, _) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            admissionCalls++;
            return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic-test"));
        });
        var originalIndexed = false;
        var original = OpeningFixture(policy, OpeningHandle, routing,
            _ => { originalIndexed = true; return Task.CompletedTask; }, admission,
            _ => { originalIndexed = false; return Task.CompletedTask; });
        var replacement = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask);
        var initializing = original.InitializeMemberAsync(OpeningContext, pin, "{}");
        var reply = OpeningReplyFrame();

        try
        {
            Assert.Single(inboxes);
            Assert.False(initializing.IsCompleted);
            Assert.False(Initialized(original));
            Assert.True(originalIndexed);
            Assert.Equal(0, admissionCalls);
            Assert.False(await routing.SendToConnectionAsync(connection, reply, default).WaitAsync(TestTimeout));

            Assert.Equal(MemberInitialize("2025-06-18"),
                await replacement.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
            Assert.Equal(2, inboxes.Count);
            if (tearDownEarly)
            {
                await original.TerminateAsync().WaitAsync(TestTimeout);
                await original.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);
                Assert.False(initializing.IsCompleted);
            }

            if (subscribeFails) release.SetException(new InvalidOperationException("synthetic subscription failure"));
            else release.SetResult();

            await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
            Assert.False(Initialized(original));
            Assert.False(originalIndexed);
            Assert.Equal(0, admissionCalls);
            Assert.Empty(Backends(original));
            Assert.Null(await original.GetBindingAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                original.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
            await original.TerminateAsync().WaitAsync(TestTimeout);
            await original.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);

            if (!subscribeFails) await inboxes[0].Disposed.WaitAsync(TestTimeout);
            Assert.Equal(subscribeFails ? 0 : 1, inboxes[0].Disposals);
            Assert.Equal(0, inboxes[1].Disposals);
            Assert.NotNull(await replacement.GetBindingAsync());
            Assert.Equal(2, inboxes.Count);

            var pending = AddOpeningPendingReply(replacement, pin.ServerId);
            Assert.True(await routing.SendToConnectionAsync(connection, reply, default).WaitAsync(TestTimeout));
            var delivered = await pending.Task.WaitAsync(TestTimeout);
            Assert.Equal("1", delivered.IdAsString);
            Assert.Equal(reply.Frame.Ciphertext.ToStringUtf8().TrimEnd(), delivered.Raw());
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidationOrCancellationWhileSubscribingDisposesLateInbox(bool cancel)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OpeningInbox? inbox = null;
        await using var routing = OpeningRoutingTable(subscribe: async receive =>
        {
            var next = new OpeningInbox(receive);
            inbox = next;
            // Simulate a subscription that can report success even after caller cancellation.
            await release.Task.WaitAsync(TestTimeout);
            return next;
        });
        var indexed = false;
        var grain = OpeningFixture(policy, OpeningHandle, routing,
            _ => { indexed = true; return Task.CompletedTask; },
            unregister: _ => { indexed = false; return Task.CompletedTask; });
        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}", cancellation.Token);
        try
        {
            var subscription = Assert.IsType<OpeningInbox>(inbox);
            Assert.True(indexed);
            Assert.False(initializing.IsCompleted);
            var checks = policy.Calls.Count;
            if (cancel) cancellation.Cancel();
            else Invalidate(grain);
            release.SetResult();

            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initializing.WaitAsync(TestTimeout));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
            await subscription.Disposed.WaitAsync(TestTimeout);
            Assert.Equal(1, subscription.Disposals);
            Assert.False(indexed);
            Assert.False(Initialized(grain));
            Assert.Empty(Backends(grain));
            Assert.Null(await grain.GetBindingAsync());
            Assert.Equal(checks, policy.Calls.Count);
            Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task DeniedInboxFrameInvalidatesTheActivationWithoutWaitingForItsOwnDisposal()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OpeningInbox? inbox = null;
        await using var routing = OpeningRoutingTable(subscribe: receive =>
        {
            var next = new OpeningInbox(receive) { BeforeDisposeCompletes = callbackReturned.Task };
            inbox = next;
            return Task.FromResult<IAsyncDisposable>(next);
        });
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask);
        try
        {
            await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
            var subscription = Assert.IsType<OpeningInbox>(inbox);
            var pending = AddOpeningPendingReply(grain, pin.ServerId);
            policy.Current = pin with { Stamp = "withdrawn" };

            // Like a connection inbox that waits for its callback, this subscription cannot
            // finish disposal until delivery returns through the routing table and callback writer.
            await subscription.DeliverAsync(OpeningReplyFrame()).WaitAsync(TestTimeout);
            Assert.Null(await grain.GetBindingAsync());
            Assert.Empty(Backends(grain));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending.Task.WaitAsync(TestTimeout));
            Assert.False(subscription.Disposed.IsCompleted);
            Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));
        }
        finally
        {
            callbackReturned.TrySetResult();
        }

        var disposed = Assert.IsType<OpeningInbox>(inbox);
        await disposed.Disposed.WaitAsync(TestTimeout);
        Assert.Equal(1, disposed.Disposals);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_delivery")]
    private static extern ref SessionRoutingTable.AgentStreamRegistration? Delivery(SpaceMcpAggregatorGrain grain);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryBindBackend")]
    private static extern bool BindOpeningBackend(SpaceMcpAggregatorGrain grain,
        SessionRoutingTable.AgentStreamRegistration delivery, SpaceBackendSession backend);

    private const string OpeningBackendSession = "synthetic-delivery-backend";

    private static TaskCompletionSource<JsonRpcMessage> AddOpeningPendingReply(SpaceMcpAggregatorGrain grain, string serverId)
    {
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId, serverId, "runbooks",
            OpeningBackendSession);
        Assert.True(BindOpeningBackend(grain, Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(Delivery(grain)), backend));
        BySlug(grain).Add(backend.Slug, backend);
        var pending = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending(backend)["1"] = pending;
        return pending;
    }

    private static GatewayToNodeMessage OpeningReplyFrame()
    {
        const string reply = """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}}""";
        var envelope = new GatewayToNodeMessage
        {
            Frame = new RelayFrame { SessionId = OpeningBackendSession, Ciphertext = ByteString.CopyFromUtf8(reply + "\n") },
        };
        return GatewayToNodeMessage.Parser.ParseFrom(envelope.ToByteArray());
    }

    private sealed class OpeningInbox(Func<GatewayToNodeMessage, CancellationToken, Task> receive) : IAsyncDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposals;

        public Task BeforeDisposeCompletes { get; init; } = Task.CompletedTask;
        public Task Disposed => _disposed.Task;
        public int Disposals => Volatile.Read(ref _disposals);

        public Task DeliverAsync(GatewayToNodeMessage frame) => receive(frame, default);

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            await BeforeDisposeCompletes;
            _disposed.TrySetResult();
        }
    }
}
