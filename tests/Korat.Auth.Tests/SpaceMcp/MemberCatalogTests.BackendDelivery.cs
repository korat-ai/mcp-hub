using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData("close")]
    [InlineData("limit")]
    [InlineData("bad-encoding")]
    [InlineData("handshake-failure")]
    public async Task BackendRepliesRequireSuccessfulAdmissionAndStopOnRemoval(string removal)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        await using var routing = OpeningRoutingTable();
        var admit = new TaskCompletionSource<AdmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = OpeningStub<ISessionAdmission>((_, _) => admit.Task.WaitAsync(TestTimeout));
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission);
        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}");
        Assert.True(Initialized(grain));
        Assert.Empty(Backends(grain));
        Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));

        // Replace only the outbound publisher transport at the first post-admission send.
        // Handshake replies still pass through the real receiver, writer and OnDeliveryAsync.
        var sent = new List<string?>();
        policy.Read = () =>
        {
            if (Backends(grain).TryGetValue(OpeningBackendSession, out var opening))
                Forward(opening) = SendAsync;
            return Task.FromResult<MemberServiceTarget?>(target);
        };
        admit.SetResult(new AdmissionResult.Opened(new(OpeningBackendSession), new("gateway"), false));
        await initializing.WaitAsync(TestTimeout);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list"], sent);
        if (removal != "handshake-failure")
        {
            Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
            var current = Assert.Single(Backends(grain)).Value;
            var duplicate = new SpaceBackendSession(routing, SessionAdmission.AggregatorSentinelNodeId,
                "another-service", "another-slug", current.SessionId);
            Assert.False(BindOpeningBackend(grain, Delivery(grain)!, duplicate));
            Assert.Same(current, Assert.Single(Backends(grain)).Value);

            var message = OpeningReplyFrame();
            if (removal == "close")
                message.CloseSession = new CloseSession { SessionId = current.SessionId, Reason = "Completed" };
            else if (removal == "limit")
                message.PayloadLimitExceeded = new PayloadLimitExceeded { SessionId = current.SessionId, LimitName = "per_message_limit" };
            else
                message.Frame.Enc = 1;
            Assert.True(await routing.SendToConnectionAsync(connection, message, default).WaitAsync(TestTimeout));
        }
        Assert.Empty(Backends(grain));
        Assert.Empty(BySlug(grain));
        Assert.True(Delivery(grain)!.IsActive);
        Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));

        async Task<FrameForwardOutcome> SendAsync(NodeId _, RelayFrame frame, CancellationToken token)
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            sent.Add(request.Method);
            if (request.Method == "notifications/initialized") return FrameForwardOutcome.Delivered;
            if (request.Method == "tools/list" && removal == "handshake-failure") return FrameForwardOutcome.Rejected;
            var result = request.Method == "initialize" ? """{"capabilities":{"tools":{}}}""" : SyntheticRunbooks.ToolList;
            var response = OpeningReplyFrame();
            response.Frame.Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n");
            return await routing.SendToConnectionAsync(connection, response, token)
                ? FrameForwardOutcome.Delivered : FrameForwardOutcome.Rejected;
        }
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("cancel")]
    [InlineData("withdraw")]
    public async Task LateAdmissionClosesOnlyTheOriginalRelayAndCannotJoinTheReplacement(string interruption)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        await using var routing = OpeningRoutingTable();
        using var cancellation = new CancellationTokenSource();
        var admit = new TaskCompletionSource<AdmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = OpeningStub<ISessionAdmission>((_, _) => admit.Task.WaitAsync(TestTimeout));
        var id = new SessionId("late-admission");
        var session = new RelaySession { Id = id, Status = SessionStatus.Active, AgentConnectionId = connection };
        var repository = OpeningStub<IMetadataRepository>((method, args) =>
            method.Name == nameof(IMetadataRepository.GetSessionAsync) && id.Equals(args![0])
                ? Task.FromResult<RelaySession?>(session) : throw new NotSupportedException(method.Name));
        var closed = new List<(string, SessionCloseReason)>();
        var terminator = new SessionTerminator(routing, repository, key =>
            OpeningStub<ISessionGrain>((method, args) =>
            {
                if (method.Name != nameof(ISessionGrain.CloseAsync)) throw new NotSupportedException(method.Name);
                closed.Add((key, Assert.IsType<SessionCloseReason>(args![0])));
                return Task.CompletedTask;
            }), NullLogger<SessionTerminator>.Instance);
        var original = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission, terminator: terminator);
        var initializing = original.InitializeMemberAsync(OpeningContext, pin, "{}", cancellation.Token);
        Assert.True(Initialized(original));
        routing.OpenSession(id, SessionAdmission.AggregatorSentinelNodeId, default, target.Server.Id, SpaceId, connection);
        var replacement = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask);
        if (interruption == "replace")
            await replacement.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        else if (interruption == "cancel") cancellation.Cancel();
        else Invalidate(original);

        admit.SetResult(new AdmissionResult.Opened(id, new("gateway"), false));
        if (interruption == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initializing.WaitAsync(TestTimeout));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
        Assert.Equal((id.Value, SessionCloseReason.ServerUnavailable), Assert.Single(closed));
        Assert.Null(routing.GetParticipants(id));
        Assert.Empty(Backends(original));
        if (interruption != "replace")
            await replacement.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);

        var pending = AddOpeningPendingReply(replacement, pin.ServerId);
        var old = OpeningReplyFrame();
        old.Frame.SessionId = id.Value;
        Assert.False(await routing.SendToConnectionAsync(connection, old, default).WaitAsync(TestTimeout));
        Assert.False(pending.Task.IsCompleted);
        Assert.True(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));
        Assert.Equal("1", (await pending.Task.WaitAsync(TestTimeout)).IdAsString);
    }

    [Fact]
    public async Task FaultedOwnerDisposalStillDropsTheIndexAndReportsFailedCleanup()
    {
        var target = Target("service", "Runbooks");
        var fault = new InvalidOperationException("synthetic disposal failure");
        await using var routing = OpeningRoutingTable(subscribe: receive =>
            Task.FromResult<IAsyncDisposable>(new OpeningInbox(receive) { BeforeDisposeCompletes = Task.FromException(fault) }));
        var removals = 0;
        var owner = OpeningFixture(new Policy(Pin(target), target), OpeningHandle, routing, _ => Task.CompletedTask,
            unregister: _ => { removals++; return Task.CompletedTask; }, cluster: EmptyOwnerCluster());
        await owner.InitializeAsync(OpeningContext, "{}").WaitAsync(TestTimeout);
        var delivery = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(Delivery(owner));
        await owner.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);
        Assert.Equal(1, removals);
        Assert.False(delivery.IsActive);
        Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.Cleanup.WaitAsync(TestTimeout)));
    }

    internal static IClusterClient EmptyOwnerCluster()
    {
        var space = OpeningStub<ISpaceGrain>((method, _) => method.Name == nameof(ISpaceGrain.ListMcpServersAsync)
            ? Task.FromResult<IReadOnlyList<McpServer>>([]) : throw new NotSupportedException(method.Name));
        return OpeningStub<IClusterClient>((method, _) => method.Name == nameof(IGrainFactory.GetGrain)
            ? space : throw new NotSupportedException(method.Name));
    }

    [Theory]
    [InlineData("registered")]
    [InlineData("registering")]
    [InlineData("subscribe-failed")]
    public async Task OwnerTeardownCompensatesOnceAndLeavesMemberReplacementIntact(string phase)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptions = 0;
        await using var routing = OpeningRoutingTable(subscribe: receive =>
        {
            if (++subscriptions == 1 && phase == "subscribe-failed")
                throw new InvalidOperationException("synthetic subscription failure");
            return Task.FromResult<IAsyncDisposable>(new OpeningInbox(receive));
        });
        var removals = 0;
        var owner = OpeningFixture(policy, OpeningHandle, routing, _ => registered.Task.WaitAsync(TestTimeout),
            unregister: _ => { removals++; return Task.CompletedTask; }, cluster: EmptyOwnerCluster());
        if (phase != "registering") registered.SetResult();
        var initializing = owner.InitializeAsync(OpeningContext, "{}");
        if (phase == "registered")
        {
            await initializing.WaitAsync(TestTimeout);
            Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));
        }
        else if (phase == "subscribe-failed")
            await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));

        var replacement = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask);
        await replacement.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        var pending = AddOpeningPendingReply(replacement, pin.ServerId);
        await owner.TerminateAsync().WaitAsync(TestTimeout);
        if (phase == "registering")
        {
            registered.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
        }
        await owner.OnDeactivateAsync(default, default).WaitAsync(TestTimeout);
        Assert.Equal(1, removals);
        Assert.True(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));
        Assert.Equal("1", (await pending.Task.WaitAsync(TestTimeout)).IdAsString);
    }
}
