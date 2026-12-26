using System.Reflection;
using System.Runtime.CompilerServices;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using Orleans.Timers;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    private const string OpeningHandle = "01ABCDEF1234567801ABCDEF12345678";
    private static SpaceMcpSessionContext OpeningContext => new(ConsumerId, SpaceId, new(OwnerId));

    [Fact]
    public async Task InitializationWaitsForHandleReservationBeforeRegistering()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var reservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var policy = new Policy(pin, target)
        {
            Reserve = (_, _, _, _) =>
            {
                calls.Add("reserve");
                return reservation.Task.WaitAsync(TestTimeout);
            },
        };
        await using var routing = OpeningRoutingTable(connection =>
        {
            Assert.Equal(SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle), connection);
            calls.Add("delivery");
        });
        var grain = OpeningFixture(policy, OpeningHandle, routing, handle =>
        {
            Assert.Equal(OpeningHandle, handle);
            calls.Add("register");
            return Task.CompletedTask;
        });

        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        Assert.Equal((pin, ConsumerId, SpaceId, target.Server.Id), Assert.Single(policy.Calls));
        Assert.Equal((pin, ConsumerId, OpeningHandle), Assert.Single(policy.Reservations));
        Assert.Equal(["reserve"], calls);
        Assert.False(initializing.IsCompleted);

        reservation.SetResult(true);
        Assert.Equal(MemberInitialize("2025-06-18"), await initializing.WaitAsync(TestTimeout));
        Assert.Equal(["reserve", "register", "delivery"], calls);
    }

    [Fact]
    public async Task InvalidPinSkipsHandleReservation()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var registrations = 0;
        await using var routing = OpeningRoutingTable(_ => registrations++);
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            registrations++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grain.InitializeMemberAsync(OpeningContext, pin with { Stamp = "obsolete" }, "{}").WaitAsync(TestTimeout));
        Assert.Single(policy.Calls);
        Assert.Empty(policy.Reservations);
        Assert.Equal(0, registrations);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("error")]
    [InlineData("cancelled")]
    public async Task UnsuccessfulHandleReservationNeverRegisters(string outcome)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var reservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var policy = new Policy(pin, target)
        {
            Reserve = (_, _, _, ct) =>
            {
                Assert.Equal(cancellation.Token, ct);
                return reservation.Task.WaitAsync(TestTimeout);
            },
        };
        var registrations = 0;
        await using var routing = OpeningRoutingTable(_ => registrations++);
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            registrations++;
            return Task.CompletedTask;
        });

        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}", cancellation.Token);
        Assert.Single(policy.Reservations);
        if (outcome == "cancelled")
        {
            cancellation.Cancel();
            // Simulate a commit that acknowledged success after the caller abandoned it.
            reservation.SetResult(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initializing.WaitAsync(TestTimeout));
        }
        else
        {
            if (outcome == "error")
                reservation.SetException(new InvalidOperationException("private storage error"));
            else
                reservation.SetResult(false);
            var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
            Assert.Equal("Session authority is unavailable.", fault.Message);
        }

        Assert.Equal(0, registrations);
        Assert.Null(await grain.GetBindingAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
        Assert.Single(policy.Reservations);
        Assert.Equal(0, registrations);
    }

    [Theory]
    [InlineData("terminate")]
    [InlineData("deactivate")]
    [InlineData("invalidate")]
    public async Task TeardownDuringHandleReservationPreventsLateRegistration(string teardown)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var reservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => reservation.Task.WaitAsync(TestTimeout) };
        var registrations = 0;
        await using var routing = OpeningRoutingTable(_ => registrations++);
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            registrations++;
            return Task.CompletedTask;
        });

        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        Assert.Single(policy.Reservations);
        if (teardown == "terminate")
            await grain.TerminateAsync().WaitAsync(TestTimeout);
        else if (teardown == "deactivate")
            await grain.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);
        else
            Invalidate(grain);

        reservation.SetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
        Assert.Equal(0, registrations);
        Assert.False(Initialized(grain));
        Assert.Null(await grain.GetBindingAsync());
    }

    [Fact]
    public async Task ReinitializationSharesOneHandleReservation()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var reservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => reservation.Task.WaitAsync(TestTimeout) };
        var registrations = 0;
        var deliveries = 0;
        await using var routing = OpeningRoutingTable(_ => deliveries++);
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            registrations++;
            return Task.CompletedTask;
        });

        var first = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        var concurrent = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grain.InitializeMemberAsync(OpeningContext, pin with { Stamp = "replacement" }, "{}").WaitAsync(TestTimeout));
        Assert.Single(policy.Reservations);
        Assert.Equal(0, registrations);
        Assert.False(concurrent.IsCompleted);

        reservation.SetResult(true);
        var results = await Task.WhenAll(first, concurrent).WaitAsync(TestTimeout);
        Assert.Equal(MemberInitialize("2025-06-18"), results[0]);
        Assert.Equal(results[0], results[1]);
        Assert.Equal(results[0], await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
        Assert.Single(policy.Reservations);
        Assert.Equal(1, registrations);
        Assert.Equal(1, deliveries);
    }

    [Fact]
    public async Task MemberAdmissionUsesAggregatorHandle()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var admissionCalls = new List<(McpServerId Server, ConsumerPrincipal Principal)>();
        var admission = OpeningStub<ISessionAdmission>((method, args) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            admissionCalls.Add((Assert.IsType<McpServerId>(args![0]), Assert.IsType<ConsumerPrincipal>(args[1])));
            return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic-test"));
        });
        await using var routing = OpeningRoutingTable();
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission);

        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);

        var (server, principal) = Assert.Single(admissionCalls);
        Assert.Equal(target.Server.Id, server);
        Assert.Equal(pin, principal.Member);
        Assert.Equal(OpeningHandle, principal.MemberHandle);
        Assert.Equal((pin, ConsumerId, OpeningHandle), Assert.Single(policy.Reservations));
        Assert.Equal(SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle), principal.AgentConnectionId);
    }

    // Observe the first successful read of the durable registration. Keep the real
    // policy, receiver callbacks and admission behavior underneath the observation.
    private class ObservedOpening(IMemberReceiverPolicy inner,
        Func<string, Task> observed, Func<string, Task>? closed) : IMemberReceiverPolicy
    {
        public Task<MemberServiceTarget?> ResolveAsync(MemberServicePin pin, ConsumerId consumer,
            SpaceId space, McpServerId server, CancellationToken ct) =>
            inner.ResolveAsync(pin, consumer, space, server, ct);

        public Task<bool> ReserveBackendAsync(MemberServicePin pin, ConsumerId consumer, string handle,
            SessionId sessionId, NodeId publisher, string transport, string digest, CancellationToken ct) =>
            inner.ReserveBackendAsync(pin, consumer, handle, sessionId, publisher, transport, digest, ct);

        public async Task<MemberReceiverReservation?> ReserveReceiverAsync(MemberServicePin pin,
            ConsumerId consumer, string handle, CancellationToken ct)
        {
            var original = await inner.ReserveReceiverAsync(pin, consumer, handle, ct);
            if (original is null) return null;
            var seen = 0;
            return original with
            {
                IsIndexedAsync = async token =>
                {
                    if (!await original.IsIndexedAsync(token)) return false;
                    if (Interlocked.Exchange(ref seen, 1) == 0) await observed(handle);
                    return true;
                },
                CloseIndexAsync = async token =>
                {
                    await original.CloseIndexAsync(token);
                    if (closed != null) await closed(handle);
                }
            };
        }
    }

    private sealed class ObservedActionOpening(IMemberReceiverPolicy inner, IMemberActionAccess actions,
        Func<string, Task> observed, Func<string, Task>? closed) : ObservedOpening(inner, observed, closed), IMemberActionAccess
    {
        public Task<MemberActionCatalog> ListAsync(MemberActionContext context, CancellationToken ct) => actions.ListAsync(context, ct);
        public Task<MemberActionCall> SelectAsync(MemberActionContext context, string name, CancellationToken ct) =>
            actions.SelectAsync(context, name, ct);
        public Task<MemberActionCall> RecheckAsync(MemberActionContext context, string name, MemberActionTicket ticket,
            CancellationToken ct) => actions.RecheckAsync(context, name, ticket, ct);
        public Task<MemberActionReopen?> AllowReopenAsync(MemberActionContext context, CancellationToken ct) =>
            actions.AllowReopenAsync(context, ct);
    }

    // Real initialization on a synthetic Orleans activation. The legacy
    // registry double remains available to owner tests.
    internal static SpaceMcpAggregatorGrain OpeningFixture(
        IMemberServicePolicy? policy, string handle, SessionRoutingTable routingTable, Func<string, Task> register,
        ISessionAdmission? admission = null, Func<string, Task>? unregister = null,
        SessionTerminator? terminator = null, IClusterClient? cluster = null, IMetadataRepository? repository = null)
    {
        var registry = OpeningStub<ISpaceMcpConsumerSessionsGrain>((method, args) => method.Name switch
        {
            nameof(ISpaceMcpConsumerSessionsGrain.RegisterAsync) => register(Assert.IsType<string>(args![0])),
            nameof(ISpaceMcpConsumerSessionsGrain.UnregisterAsync) =>
                unregister?.Invoke(Assert.IsType<string>(args![0])) ?? Task.CompletedTask,
            _ => throw new NotSupportedException(method.Name),
        });
        SpaceMcpAggregatorGrain? grain = null;
        var factory = OpeningStub<IGrainFactory>((method, args) =>
        {
            if (method.Name != nameof(IGrainFactory.GetGrain)) throw new NotSupportedException(method.Name);
            if (method.GetGenericArguments().SingleOrDefault() == typeof(ISpaceMcpAggregatorGrain))
            {
                Assert.Equal(handle, Assert.IsType<string>(args![0]));
                return grain;
            }
            return registry;
        });
        var timer = OpeningStub<IGrainTimer>((method, _) =>
            method.Name == nameof(IDisposable.Dispose) ? null : throw new NotSupportedException(method.Name));
        var timers = OpeningStub<ITimerRegistry>((method, _) =>
            method.Name == nameof(ITimerRegistry.RegisterGrainTimer) ? timer : throw new NotSupportedException(method.Name));
        var runtime = OpeningStub<IGrainRuntime>((method, _) => method.Name switch
        {
            "get_GrainFactory" => factory,
            "get_TimerRegistry" => timers,
            nameof(IGrainRuntime.DeactivateOnIdle) => null,
            _ => throw new NotSupportedException(method.Name),
        });
        var context = OpeningStub<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("space-mcp-aggregator", handle)
            : throw new NotSupportedException(method.Name));
        admission ??= OpeningStub<ISessionAdmission>((method, _) => method.Name == nameof(ISessionAdmission.AdmitAsync)
            ? Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic-test"))
            : throw new NotSupportedException(method.Name));
        if (policy is IMemberReceiverPolicy tracked)
            policy = tracked is IMemberActionAccess actions
                ? new ObservedActionOpening(tracked, actions, register, unregister)
                : new ObservedOpening(tracked, register, unregister);
        grain = new SpaceMcpAggregatorGrain(admission, routingTable, cluster!, repository!, factory, terminator!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance, policy);
        SetOpeningGrainContext(grain, context);
        OpeningRuntime(grain) = runtime;
        return grain;
    }

    internal static SessionRoutingTable OpeningRoutingTable(Action<ConnectionId>? subscribed = null,
        Func<Func<GatewayToNodeMessage, CancellationToken, Task>, Task<IAsyncDisposable>>? subscribe = null)
    {
        var inner = new NullRelayBackplane();
        var backplane = OpeningStub<IRelayBackplane>((method, args) =>
        {
            var connection = Assert.IsType<ConnectionId>(args![0]);
            if (method.Name == nameof(IRelayBackplane.PublishToConnectionAsync))
                return inner.PublishToConnectionAsync(connection, Assert.IsType<GatewayToNodeMessage>(args[1]),
                    Assert.IsType<CancellationToken>(args[2]));

            Assert.Equal(nameof(IRelayBackplane.SubscribeConnectionAsync), method.Name);
            subscribed?.Invoke(connection);
            var callback = Assert.IsType<Func<GatewayToNodeMessage, CancellationToken, Task>>(args[1]);
            return subscribe?.Invoke(callback) ??
                inner.SubscribeConnectionAsync(connection, callback, Assert.IsType<CancellationToken>(args[2]));
        });
        var inspector = new McpToolCallInspector(OpeningStub<IMcpToolCallSink>((_, _) => null),
            NullLogger<McpToolCallInspector>.Instance);
        return new SessionRoutingTable(backplane, null!, inspector, null!, null!, NullLogger<SessionRoutingTable>.Instance);
    }

    private static T OpeningStub<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, SpaceMcpTelemetryTests.InterfaceStub>();
        ((SpaceMcpTelemetryTests.InterfaceStub)(object)proxy).Handler = handler;
        return proxy;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_GrainContext")]
    private static extern void SetOpeningGrainContext(Orleans.Grain grain, IGrainContext context);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Runtime>k__BackingField")]
    private static extern ref IGrainRuntime OpeningRuntime(Orleans.Grain grain);
}
