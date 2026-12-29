using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WitnessedDispatchForwardsOnlyTheSelectedActionAndKeepsEvidenceInternal(bool attributed)
    {
        var source = await ContinuitySource.CreateAsync();
        var backend = Assert.Single(Backends(source.Grain)).Value;
        var connection = new ConnectionId("synthetic-action-connection");
        var worker = DispatchWorker();
        var witness = InstallSyntheticDispatchObservation(source.Grain, backend, connection, worker,
            _ => Task.FromResult<MemberToolWorkerStamp?>(worker));
        var stamps = new List<MemberToolDispatchStamp>();
        var ordinary = Forward(backend);
        ForwardWitnessed(backend) = (sender, frame, stamp, ct) =>
        {
            stamps.Add(stamp);
            var request = JsonNode.Parse(frame.Ciphertext.ToStringUtf8())!;
            Assert.Equal(["arguments", "name"], request["params"]!.AsObject().Select(p => p.Key).Order());
            Assert.DoesNotContain(worker.ExecutionId.ToString(), request.ToJsonString());
            return ordinary(sender, frame, ct);
        };

        var unknown = await source.CallAsync(attributed, "missing");
        var error = JsonNode.Parse(unknown.Response!)!;
        Assert.Equal(1, error["id"]!.GetValue<int>());
        Assert.Equal(-32601, error["error"]!["code"]!.GetValue<int>());
        if (attributed) Assert.Equal(SpaceMcpToolCallReason.UnresolvedTool, unknown.Reason);
        Assert.Empty(stamps);
        Assert.Empty(source.Calls);

        var answer = await source.CallAsync(attributed, "get_runbook");
        AssertContinuitySuccess(answer, attributed);
        var pin = witness.Scope.Pin;
        Assert.Equal(new MemberToolDispatchStamp(pin.ServerId, backend.SessionId, connection.Value,
            witness.Scope.Consumer.Value, pin.ActivationId, pin.GrantId, "get_runbook", worker), Assert.Single(stamps));
        Assert.DoesNotContain(worker.ExecutionId.ToString(), answer.Response!);

        // A new unobserved request on this unchanged service-wide grant keeps its existing path.
        DispatchWitness(source.Grain) = null;
        AssertContinuitySuccess(await source.CallAsync(attributed, "get_runbook"), attributed);
        Assert.Single(stamps);
        Assert.Equal(["get_runbook", "get_runbook"], source.Calls.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait(bool attributed, bool replace)
    {
        var source = await ContinuitySource.CreateAsync();
        var grain = source.Grain;
        var backend = Assert.Single(Backends(grain)).Value;
        var connection = new ConnectionId("synthetic-action-connection");
        var worker = DispatchWorker();
        Task<MemberToolWorkerStamp?> Read(CancellationToken _) => Task.FromResult<MemberToolWorkerStamp?>(worker);
        InstallSyntheticDispatchObservation(grain, backend, connection, worker, Read);
        var stamped = 0;
        ForwardWitnessed(backend) = (sender, frame, _, ct) =>
        {
            stamped++;
            return Forward(backend)(sender, frame, ct);
        };

        var queued = source.HoldBeforePolicy(attributed, "get_runbook");
        // A complete replacement with the same worker and the same definitions still
        // has a different observation. A lost witness cannot downgrade an earlier call.
        if (replace) InstallSyntheticDispatchObservation(grain, backend, connection, worker, Read);
        else DispatchWitness(grain) = null;
        queued.Release();
        AssertContinuityRejected(await queued.Result.WaitAsync(TestTimeout), attributed);
        Assert.Equal(0, stamped);
        Assert.Empty(source.Calls);
        AssertContinuitySuccess(await source.CallAsync(attributed, "get_runbook"), attributed);
        Assert.Equal(replace ? 1 : 0, stamped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WitnessedDispatchRechecksAfterWaitingForAnEarlierHandoff(bool attributed)
    {
        var source = await ContinuitySource.CreateAsync();
        var backend = Assert.Single(Backends(source.Grain)).Value;
        var worker = DispatchWorker();
        var witness = InstallSyntheticDispatchObservation(source.Grain, backend, new("synthetic-action-connection"), worker,
            _ => Task.FromResult<MemberToolWorkerStamp?>(worker));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ForwardWitnessed(backend) = (sender, frame, _, ct) => Forward(backend)(sender, frame, ct);
        source.ToolReplyAsync = async _ =>
        {
            held.TrySetResult();
            await release.Task.WaitAsync(TestTimeout);
            return ContinuityAnswer;
        };
        var first = source.CallAsync(attributed, "list_runbooks");
        try
        {
            await held.Task.WaitAsync(TestTimeout);
            var second = source.CallAsync(attributed, "get_runbook");
            Assert.False(second.IsCompleted);
            witness.Scope.Forget();
            release.TrySetResult();
            AssertContinuityRejected(await first, attributed);
            AssertContinuityRejected(await second, attributed);
            Assert.Equal(["list_runbooks"], source.Calls.ToArray());
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false, "worker")]
    [InlineData(true, "worker")]
    [InlineData(false, "observer")]
    [InlineData(true, "observer")]
    [InlineData(false, "receiver")]
    [InlineData(true, "receiver")]
    public async Task WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(bool attributed, string change)
    {
        var source = await ContinuitySource.CreateAsync();
        var backend = Assert.Single(Backends(source.Grain)).Value;
        var worker = DispatchWorker();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MemberToolWorkerStamp?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var witness = InstallSyntheticDispatchObservation(source.Grain, backend, new("synthetic-action-connection"), worker, _ =>
        {
            reading.SetResult();
            return release.Task;
        });
        ForwardWitnessed(backend) = (sender, frame, _, ct) => Forward(backend)(sender, frame, ct);
        var answer = source.CallAsync(attributed, "get_runbook");
        try
        {
            await reading.Task.WaitAsync(TestTimeout);
            Assert.Equal(["get_runbook"], source.Calls.ToArray());
            if (change == "observer") witness.Scope.Forget();
            if (change == "receiver")
                DispatchRegistration(source.Grain) = DispatchRegistration(source.Grain)! with { IsIndexedAsync = _ => Task.FromResult(false) };
            release.SetResult(change == "worker" ? worker with { ChangeVersion = Guid.NewGuid() } : worker);
            var result = await answer;
            AssertContinuityRejected(result, attributed);
            Assert.DoesNotContain("Synthetic release rollback runbook", result.Response!);
            Assert.Equal(["get_runbook"], source.Calls.ToArray());
        }
        finally { release.TrySetResult(null); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WitnessedDispatchDoesNotReopenOnNonDelivery(bool attributed)
    {
        var source = await ContinuitySource.CreateAsync();
        var grain = source.Grain;
        var backend = Assert.Single(Backends(grain)).Value;
        var worker = DispatchWorker();
        InstallSyntheticDispatchObservation(grain, backend, new("synthetic-action-connection"), worker,
            _ => Task.FromResult<MemberToolWorkerStamp?>(worker));
        var offers = 0;
        ForwardWitnessed(backend) = (_, _, _, _) =>
        {
            offers++;
            return Task.FromResult(FrameForwardOutcome.PeerUnavailable);
        };
        AssertContinuityRejected(await source.CallAsync(attributed, "get_runbook"), attributed);
        Assert.Equal(1, offers);
        Assert.Empty(source.Calls);
        Assert.Empty(Backends(grain));
    }

    // The opening, receiver index, policy and worker are supplied by the approved employee fixture.
    // Substitute only the in-process delivery registration and ordinary initialize/list transport.
    internal static (SpaceMcpAggregatorGrain Grain, SpaceBackendSession Backend) ObservedDispatchSource(
        MemberServicePin pin, ConsumerId consumer, IMemberServicePolicy policy, MemberReceiverReservation receiver,
        SessionId session, ConnectionId connection, SessionRoutingTable table, MemberToolObserver observer,
        Func<CancellationToken, Task<MemberToolWorkerStamp?>> readWorker, bool cold = false,
        ILogger<SpaceMcpAggregatorGrain>? logger = null, IHostApplicationLifetime? hub = null)
    {
        var grain = Grain(pin, policy, logger, hub);
        Space(grain) = new(pin.SpaceId);
        Owner(grain) = new(pin.OwnerId);
        Consumer(grain) = consumer;
        Binding(grain) = new(consumer.Value, pin.SpaceId) { Member = pin };
        DispatchRegistration(grain) = receiver;
        DispatchConnection(grain) = connection;
        Delivery(grain) = new(() => Task.CompletedTask, () => true, Task.CompletedTask, Task.CompletedTask, _ => true, _ => { });
        var backend = new SpaceBackendSession(table, new(WellKnownNodeIds.AggregatorSentinelNodeId),
            pin.ServerId, "runbooks", session.Value,
            (method, args, token) => AuthorizeSend(grain, pin.ServerId, method, args, token))
        {
            ReadWorkerStamp = readWorker,
            ToolWatch = new MemberToolWatch(observer, new(pin, consumer, session.Value, Guid.NewGuid()), readWorker)
        };
        Slugs(grain)[pin.ServerId] = backend.Slug;
        Backends(grain)[backend.SessionId] = backend;
        if (cold)
            backend.Notification += (method, parameters) => ContinuityNotification(grain, backend, method, parameters);
        else
            BySlug(grain)[backend.Slug] = backend;
        return (grain, backend);
    }

    internal static async Task PublishObservedDispatchAsync(SpaceMcpAggregatorGrain grain,
        SpaceBackendSession backend, CancellationToken ct)
    {
        await Refresh(grain, backend, ct);
        Assert.NotNull(DispatchWitness(grain));
        Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
    }

    // Seed only the already completed observation and receiver for these aggregate call tests.
    // Tests with a real observation store cover how the complete reading and worker stamp are issued.
    internal static MemberToolWitness InstallSyntheticDispatchObservation(SpaceMcpAggregatorGrain grain,
        SpaceBackendSession backend, ConnectionId connection, MemberToolWorkerStamp worker,
        Func<CancellationToken, Task<MemberToolWorkerStamp?>> readWorkerStamp, bool preserveRegistration = false)
    {
        var pin = Assert.IsType<MemberServicePin>(Binding(grain)!.Member);
        var registration = DispatchRegistration(grain) ?? new MemberReceiverReservation(_ => Task.FromResult(true), _ => Task.CompletedTask,
            _ => Task.FromResult(true), _ => Task.CompletedTask, (_, _) => Task.FromResult(true));
        var receiver = registration.TransferTarget ?? new MemberTransferTarget("synthetic-action-handle", Guid.NewGuid());
        if (preserveRegistration)
        {
            Assert.Same(registration, DispatchRegistration(grain));
            Assert.Same(receiver, registration.TransferTarget);
            Assert.NotNull(Delivery(grain));
            Assert.Equal(connection, DispatchConnection(grain));
        }
        else
        {
            DispatchRegistration(grain) = registration with { TransferTarget = receiver };
            Delivery(grain) ??= new(() => Task.CompletedTask, () => true, Task.CompletedTask, Task.CompletedTask, _ => true, _ => { });
            DispatchConnection(grain) = connection;
        }
        var scope = new MemberToolScope(pin, Consumer(grain), backend.SessionId, Guid.NewGuid());
        var reading = new MemberToolReading(MemberToolStatus.Current, Guid.NewGuid(), Guid.NewGuid());
        var (ticket, _) = scope.Start();
        scope.Started(ticket, reading.Revision);
        scope.Finish(reading.Revision, true);
        var watch = new MemberToolWatch(new MemberToolObserver(null!), scope, readWorkerStamp);
        DispatchReading(watch) = Task.FromResult(reading);
        var point = new MemberToolReadStamp(scope, reading.Revision, worker);
        var witness = Assert.IsType<MemberToolWitness>(watch.CreateWitness(reading, point, point)) with
            { ConnectionId = connection.Value, Receiver = receiver };
        DispatchWatch(backend) = watch;
        DispatchWorkerReader(backend) = readWorkerStamp;
        DispatchWitness(grain) = witness;
        return witness;
    }

    private static MemberToolWorkerStamp DispatchWorker() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_forwardMemberToolFrame")]
    internal static extern ref Func<NodeId, RelayFrame, MemberToolDispatchStamp, CancellationToken, Task<FrameForwardOutcome>>
        ForwardWitnessed(SpaceBackendSession backend);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref Task<MemberToolReading> DispatchReading(MemberToolWatch watch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ToolWatch>k__BackingField")]
    private static extern ref MemberToolWatch? DispatchWatch(SpaceBackendSession backend);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<ReadWorkerStamp>k__BackingField")]
    private static extern ref Func<CancellationToken, Task<MemberToolWorkerStamp?>>? DispatchWorkerReader(SpaceBackendSession backend);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_memberToolWitness")]
    private static extern ref MemberToolWitness? DispatchWitness(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_memberRegistration")]
    private static extern ref MemberReceiverReservation? DispatchRegistration(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_syntheticConn")]
    private static extern ref ConnectionId DispatchConnection(SpaceMcpAggregatorGrain grain);
}
