using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Fact]
    public async Task CurrentMemberSubscriptionFailureRemovesTheDeliverySlotAndRetiresTheActivation()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var subscription = new TaskCompletionSource<IAsyncDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptions = 0;
        var publications = 0;
        var backplane = OpeningStub<IRelayBackplane>((method, args) =>
        {
            Assert.Equal(connection, Assert.IsType<ConnectionId>(args![0]));
            Assert.False(Assert.IsType<CancellationToken>(args[2]).CanBeCanceled);
            switch (method.Name)
            {
                case nameof(IRelayBackplane.SubscribeConnectionAsync):
                    Interlocked.Increment(ref subscriptions);
                    subscriptionStarted.SetResult();
                    return subscription.Task;
                case nameof(IRelayBackplane.PublishToConnectionAsync):
                    Interlocked.Increment(ref publications);
                    return Task.FromResult(false);
                default:
                    throw new NotSupportedException(method.Name);
            }
        });
        var inspector = new McpToolCallInspector(OpeningStub<IMcpToolCallSink>((_, _) => null),
            NullLogger<McpToolCallInspector>.Instance);
        await using var routing = new SessionRoutingTable(backplane, null!, inspector, null!, null!,
            NullLogger<SessionRoutingTable>.Instance);
        var admissionCalls = 0;
        var admission = OpeningStub<ISessionAdmission>((method, _) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            Interlocked.Increment(ref admissionCalls);
            return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic-test"));
        });
        var consumerIndex = new HashSet<string>(StringComparer.Ordinal);
        var removedHandles = new List<string>();
        var grain = OpeningFixture(policy, OpeningHandle, routing, handle =>
        {
            Assert.True(consumerIndex.Add(handle));
            return Task.CompletedTask;
        }, admission, handle =>
        {
            removedHandles.Add(handle);
            consumerIndex.Remove(handle);
            return Task.CompletedTask;
        });
        var frame = new GatewayToNodeMessage();
        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        try
        {
            await subscriptionStarted.Task.WaitAsync(TestTimeout);
            var delivery = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(Delivery(grain));
            Assert.False(initializing.IsCompleted);
            Assert.False(delivery.Registered.IsCompleted);
            Assert.Equal(OpeningHandle, Assert.Single(consumerIndex));
            Assert.Empty(removedHandles);
            Assert.Equal(pin, (await grain.GetBindingAsync())!.Member);
            Assert.False(await routing.SendToConnectionAsync(connection, frame, default).WaitAsync(TestTimeout));
            Assert.Equal(0, Volatile.Read(ref publications));

            var fault = new InvalidOperationException("synthetic delayed subscription failure");
            subscription.SetException(fault);
            Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout)));
            Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.Cleanup.WaitAsync(TestTimeout)));
            Assert.False(delivery.IsActive);
            Assert.False(delivery.TryBindBackend("synthetic-backend"));
            Assert.False(Initialized(grain));
            Assert.Empty(consumerIndex);
            Assert.Equal(OpeningHandle, Assert.Single(removedHandles));
            Assert.Null(await grain.GetBindingAsync());
            Assert.Empty(Backends(grain));
            Assert.Empty(BySlug(grain));

            // A pending local entry also returns false. The fallback count identifies a missing local entry.
            Assert.False(await routing.SendToConnectionAsync(connection, frame, default).WaitAsync(TestTimeout));
            Assert.Equal(1, Volatile.Read(ref publications));

            var policyChecks = policy.Calls.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
            Assert.Equal(policyChecks, policy.Calls.Count);
            Assert.Single(policy.Reservations);
            Assert.Equal(1, Volatile.Read(ref subscriptions));
            Assert.Equal(0, Volatile.Read(ref admissionCalls));

            await grain.TerminateAsync().WaitAsync(TestTimeout);
            await grain.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);
            Assert.Equal(OpeningHandle, Assert.Single(removedHandles));
            Assert.Empty(consumerIndex);
        }
        finally
        {
            subscription.TrySetCanceled();
        }
    }
}
