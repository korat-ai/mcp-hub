using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Fact]
    public async Task LegacyHandleReservationCannotInstallAMemberReceiver()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var calls = new List<string>();
        var policy = OpeningStub<IMemberServicePolicy>((method, _) =>
        {
            calls.Add(method.Name);
            return method.Name == nameof(IMemberServicePolicy.ResolveAsync)
                ? Task.FromResult<MemberServiceTarget?>(target)
                : Task.FromResult(true);
        });
        await using var routing = OpeningRoutingTable(_ => calls.Add("subscribe"));
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            calls.Add("index");
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
        Assert.Equal([nameof(IMemberServicePolicy.ResolveAsync)], calls);
        Assert.Null(await grain.GetBindingAsync());
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("lost")]
    [InlineData("cancelled")]
    [InlineData("invalidated")]
    [InlineData("withdrawn")]
    [InlineData("index-closed")]
    [InlineData("terminated")]
    public async Task MemberStartIsSingleUseAndRecheckedBeforeSubscribe(string outcome)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        using var request = new CancellationTokenSource();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var confirmations = new List<CancellationToken>();
        var indexed = true;
        var policy = new Policy(pin, target)
        {
            Reserve = (_, _, _, _) => Task.FromResult(true),
            Receiver = new(token =>
            {
                calls.Add("start");
                Assert.Equal(request.Token, token);
                return start.Task.WaitAsync(TestTimeout);
            }, token =>
            {
                confirmations.Add(token);
                return Task.CompletedTask;
            }, _ => Task.FromResult(indexed), _ => Task.CompletedTask, (_, _) => Task.FromResult(true))
        };
        await using var routing = OpeningRoutingTable(_ => calls.Add("subscribe"));
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ =>
        {
            calls.Add("index");
            return Task.CompletedTask;
        }, unregister: _ =>
        {
            calls.Add("remove");
            return Task.CompletedTask;
        });
        var initializing = grain.InitializeMemberAsync(OpeningContext, pin, "{}", request.Token);
        Assert.Equal(["index", "start"], calls);
        Assert.False(initializing.IsCompleted);
        switch (outcome)
        {
            case "cancelled": request.Cancel(); break;
            case "invalidated": Invalidate(grain); break;
            case "withdrawn": policy.Current = pin with { Stamp = "withdrawn" }; break;
            case "index-closed": indexed = false; break;
            case "terminated": await grain.TerminateAsync().WaitAsync(TestTimeout); break;
        }
        if (outcome == "lost") start.SetException(new InvalidOperationException("private start error"));
        else start.SetResult(outcome != "denied");

        if (outcome == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initializing.WaitAsync(TestTimeout));
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(TestTimeout));
            Assert.DoesNotContain("private", error.Message);
        }
        Assert.Null(await grain.GetBindingAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout));
        Assert.Single(policy.Reservations);
        Assert.Equal(["index", "start", "remove"], calls);
        Assert.Empty(confirmations);
    }

    [Fact]
    public async Task MemberInvalidationInsideCallbackConfirmsAfterSubscriptionDisposal()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var starts = 0;
        var confirmations = 0;
        var policy = new Policy(pin, target)
        {
            Reserve = (_, _, _, _) => Task.FromResult(true),
            Receiver = new(_ => Task.FromResult(++starts == 1), _ =>
            {
                Interlocked.Increment(ref confirmations);
                return Task.CompletedTask;
            }, _ => Task.FromResult(true), _ => Task.CompletedTask, (_, _) => Task.FromResult(true))
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OpeningInbox? inbox = null;
        await using var routing = OpeningRoutingTable(subscribe: receive =>
        {
            inbox = new OpeningInbox(receive) { BeforeDisposeCompletes = release.Task };
            return Task.FromResult<IAsyncDisposable>(inbox);
        });
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask);
        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        Assert.Equal(1, starts);
        var registration = Assert.IsType<SessionRoutingTable.AgentStreamRegistration>(Delivery(grain));
        var subscription = Assert.IsType<OpeningInbox>(inbox);
        try
        {
            var pending = AddOpeningPendingReply(grain, pin.ServerId);
            await subscription.DeliverAsync(OpeningReplyFrame()).WaitAsync(TestTimeout);
            Assert.Equal("1", (await pending.Task.WaitAsync(TestTimeout)).IdAsString);
            policy.Current = pin with { Stamp = "withdrawn" };
            await subscription.DeliverAsync(OpeningReplyFrame()).WaitAsync(TestTimeout);
            Assert.Null(await grain.GetBindingAsync());
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(1, subscription.Disposals);
            Assert.Equal(0, Volatile.Read(ref confirmations));
        }
        finally
        {
            release.TrySetResult();
        }
        await registration.Cleanup.WaitAsync(TestTimeout);
        Assert.True(subscription.Disposed.IsCompletedSuccessfully);
        await grain.TerminateAsync().WaitAsync(TestTimeout);
        Assert.Equal(1, Volatile.Read(ref confirmations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedGrainCallRemainsUnconfirmedAfterSuccessAndReplacement(bool cancelled)
    {
        var calls = 0;
        var grain = OpeningStub<ISpaceMcpAggregatorGrain>((method, _) =>
        {
            Assert.Equal(nameof(ISpaceMcpAggregatorGrain.OnDeliveryAsync), method.Name);
            if (++calls > 1) return Task.CompletedTask;
            return cancelled ? Task.FromCanceled(new CancellationToken(true))
                : Task.FromException(new InvalidOperationException("lost grain reply"));
        });
        var factory = OpeningStub<IGrainFactory>((_, _) => grain);
        var writer = new CallbackServerStreamWriter(factory, OpeningHandle, NullLogger.Instance);
        await using var routing = OpeningRoutingTable();
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var confirmations = new List<string>();
        SessionRoutingTable.AgentStreamRegistration Register(string id) =>
            routing.BeginSpaceStreamRegistration(connection, writer, default, _ =>
            {
                confirmations.Add(id);
                return Task.CompletedTask;
            });

        var original = Register("original");
        await original.Registered.WaitAsync(TestTimeout);
        Assert.True(original.TryBindBackend(OpeningBackendSession));
        Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default));
        Assert.True(original.IsActive);
        Assert.True(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default));
        var replacement = Register("replacement");
        await replacement.Registered.WaitAsync(TestTimeout);
        await original.Cleanup.WaitAsync(TestTimeout);
        Assert.Empty(confirmations);
        Assert.True(replacement.TryBindBackend(OpeningBackendSession));
        Assert.True(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default));
        replacement.Close();
        await replacement.Cleanup.WaitAsync(TestTimeout);
        Assert.Equal(3, calls);
        Assert.Equal(["replacement"], confirmations);
    }
}
