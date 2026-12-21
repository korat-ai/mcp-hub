using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [Fact]
    public void Customer_reads_require_a_live_connection_matching_the_verified_route_and_account()
    {
        var h = new SessionTimingHarness();
        var grant = h.Policy.Grants[0];
        using var revoked = new CancellationTokenSource();
        var identity = SourceFor(grant);
        foreach (var other in DifferentAuthorities(identity))
            Reject(grant.Route, other, revoked.Token);
        Reject(grant.Route, identity with { ConnectionId = Guid.Empty }, revoked.Token);
        Reject(grant.Route, identity with { ExpiresAt = h.LocalClock.GetUtcNow() }, revoked.Token);
        Reject(grant.Route, identity, CancellationToken.None);
        var staff = h.Policy.Grants[2];
        Reject(staff.Route, SourceFor(staff), revoked.Token);
        var session = OpenSource(h, new(identity, revoked.Token));
        Reject(grant.Route, identity, revoked.Token);
        revoked.Cancel();
        Reject(grant.Route, identity, revoked.Token);
        using var replacement = new CancellationTokenSource();
        Assert.NotEqual(session.Id, OpenSource(h, new(SourceFor(grant), replacement.Token)).Id);

        void Reject(WorkloadRoute route, WorkloadSourceIdentity actual, CancellationToken signal)
        {
            Assert.NotEqual(Admitted, h.Local.OpenCustomerReadSession(route, new ControlledSource(actual, signal), out var handle));
            Assert.Null(handle);
        }
    }

    [Fact]
    public async Task Customer_reads_cannot_change_modes_or_choose_a_different_connection_and_account()
    {
        var h = new SessionTimingHarness();
        using var revoked = new CancellationTokenSource();
        var bytes = new byte[] { 7, 4 };
        var identity = SourceFor(h.Policy.Grants[0]);
        var source = new ControlledSource(identity, revoked.Token)
        {
            Read = (id, _) => Task.FromResult(new WorkloadSourceReply(identity, id, bytes))
        };
        var session = OpenSource(h, source);
        var key = Guid.NewGuid();
        var callbacks = 0;
        foreach (var op in Enum.GetValues<WorkloadSessionOperation>())
        {
            var result = await h.Admission.RunSessionAsync(session, h.Route, op, 1, 2, (target, _) =>
            {
                callbacks++;
                return ReplyTo(target, 5);
            });
            AssertWithheld(Denied, result);
        }
        AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(h.Session, h.Route, key, 2));
        AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Policy.Grants[1].Route, key, 2));
        AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, Guid.Empty, 2));
        Assert.Equal(0, callbacks);
        Assert.Empty(h.Reserves);
        h.OnReserve = _ => Task.FromResult(new CapacityReply(Overloaded));
        AssertWithheld(Overloaded, await h.Admission.ReadCustomerAsync(session, h.Route, key, 2));
        Assert.Empty(h.Starts);
        Assert.Empty(source.Calls);

        h.OnReserve = _ => Task.FromResult(h.Reserved());
        h.OnFinish = _ =>
        {
            bytes[0] = 9;
            return Task.FromResult(true);
        };
        AssertSessionPayload(await h.Admission.ReadCustomerAsync(session, h.Route, key, 2), 7, 4);
        var call = Assert.Single(source.Calls);
        Assert.True(call.Resource == key && call.Limit == 2, "Incorrect resource or response limit.");
        Assert.Single(h.Starts);
        Assert.Single(h.Finishes);
        Assert.Equal(2, h.Reserves.Count);
        Assert.All(h.Reserves, entry =>
        {
            Assert.Equal(16 + 2, entry.Request.Bytes);
            Assert.True(h.Route.Caller.Customer == entry.Request.Customer, "Incorrect customer budget.");
            Assert.Equal(h.Route.Caller.Workload, entry.Request.Workload);
        });
    }

    [Fact]
    public async Task Customer_read_receipt_must_match_the_bound_source_and_requested_resource()
    {
        var h = new SessionTimingHarness();
        var identity = SourceFor(h.Policy.Grants[0]);
        var key = Guid.NewGuid();
        var correct = new WorkloadSourceReply(identity, key, new byte[] { 7 });
        var invalid = DifferentAuthorities(identity)
            .Select(other => correct with { Identity = other })
            .Append(correct with { Identity = identity with { ConnectionId = Guid.NewGuid() } })
            .Append(correct with { Identity = identity with { ExpiresAt = identity.ExpiresAt.AddSeconds(1) } })
            .Append(correct with { ResourceId = Guid.NewGuid() })
            .Append(correct with { Payload = new byte[3] })
            .Append(correct with { Stopped = true });
        foreach (var receipt in invalid)
        {
            using var revoked = new CancellationTokenSource();
            var source = new ControlledSource(identity, revoked.Token) { Read = (_, _) => Task.FromResult(receipt) };
            var session = OpenSource(h, source);
            AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, key, 2));
            Assert.Single(source.Calls);
            h.Local.CloseSession(session);
        }
        Assert.Equal(h.Reserves.Count, h.Finishes.Count);
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("source")]
    [InlineData("expiry")]
    public async Task Customer_read_withdrawal_stops_running_work_without_freeing_its_permit_early(string reason)
    {
        var h = new SessionTimingHarness();
        using var revoked = new CancellationTokenSource();
        var now = h.LocalClock.GetUtcNow();
        h.LocalClock.FixedUtc = now;
        var identity = SourceFor(h.Policy.Grants[0]) with { ExpiresAt = now.AddSeconds(3) };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ControlledSource(identity, revoked.Token)
        {
            Read = async (id, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                return new(identity, id, new byte[] { 7 });
            }
        };
        var session = OpenSource(h, source);
        var key = Guid.NewGuid();
        var pending = h.Admission.ReadCustomerAsync(session, h.Route, key, 2);
        try
        {
            await AssertEnteredAsync(entered, pending);
            switch (reason)
            {
                case "grant": h.Retire(withdraw: true); break;
                case "source": revoked.Cancel(); break;
                case "expiry": h.Clock.AdvanceTo(3); break;
                default: Assert.Fail(reason); break;
            }
            await cancelled.Task.WaitAsync(Watchdog);
            Assert.False(pending.IsCompleted);
            Assert.Empty(h.Finishes);
            AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, key, 2));
            Assert.Single(source.Calls);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(Watchdog);
        }
        AssertWithheld(Denied, await pending);
        AssertTimingCleanup(h);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("wall")]
    [InlineData("elapsed")]
    public async Task Customer_read_authority_must_stay_current_through_shared_confirmation(string cutoff)
    {
        var h = new SessionTimingHarness();
        var now = h.LocalClock.GetUtcNow();
        h.LocalClock.FixedUtc = now;
        h.LocalClock.DelayTimerCallbacks = true;
        using var revoked = new CancellationTokenSource();
        var identity = SourceFor(h.Policy.Grants[0]) with { ExpiresAt = now.AddSeconds(3) };
        var source = new ControlledSource(identity, revoked.Token);
        var session = OpenSource(h, source);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnFinish = _ =>
        {
            entered.TrySetResult();
            return confirmation.Task;
        };
        var pending = h.Admission.ReadCustomerAsync(session, h.Route, Guid.NewGuid(), 2);
        try
        {
            await AssertEnteredAsync(entered, pending);
            Assert.Single(source.Calls);
            switch (cutoff)
            {
                case "source": revoked.Cancel(); break;
                case "wall": h.LocalClock.FixedUtc = identity.ExpiresAt; break;
                case "elapsed": h.Clock.AdvanceTo(3); break;
                default: Assert.Fail(cutoff); break;
            }
        }
        finally
        {
            confirmation.TrySetResult(true);
            await pending.WaitAsync(Watchdog);
        }
        AssertWithheld(Denied, await pending);
        AssertTimingCleanup(h);
    }

    [Fact]
    public async Task Customer_read_cannot_start_after_the_source_expires_during_admission()
    {
        var h = new SessionTimingHarness();
        using var revoked = new CancellationTokenSource();
        var now = h.LocalClock.GetUtcNow();
        h.LocalClock.FixedUtc = now;
        var source = new ControlledSource(SourceFor(h.Policy.Grants[0]) with { ExpiresAt = now.AddSeconds(2) }, revoked.Token);
        var session = OpenSource(h, source);
        h.OnStart = _ =>
        {
            // The coordinator starts in time but the absolute source deadline
            // expires while the gateway waits to select the recipient.
            h.LocalClock.BeforeNextTimestamp = () => h.LocalClock.FixedUtc = source.Identity.ExpiresAt;
            return Task.FromResult(true);
        };
        AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, Guid.NewGuid(), 2));
        Assert.Empty(source.Calls);
        AssertTimingCleanup(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_reads_never_replay_a_lost_reply_or_release_a_worker_with_unknown_status(bool returned)
    {
        var h = new SessionTimingHarness();
        using var revoked = new CancellationTokenSource();
        var identity = SourceFor(h.Policy.Grants[0]);
        var source = new ControlledSource(identity, revoked.Token)
        {
            Read = (id, _) => returned
                ? Task.FromResult(new WorkloadSourceReply(identity, id, new byte[] { 7 }))
                : Task.FromException<WorkloadSourceReply>(new IOException())
        };
        h.OnFinish = _ => Task.FromResult(false);
        var session = OpenSource(h, source);
        AssertWithheld(Indeterminate, await h.Admission.ReadCustomerAsync(session, h.Route, Guid.NewGuid(), 2));
        Assert.Single(source.Calls);
        Assert.Single(h.Starts);
        if (returned) AssertTimingCleanup(h);
        else Assert.Empty(h.Finishes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_read_with_a_conflicting_receipt_retires_other_reads_on_that_connection(bool wrongAccount)
    {
        var h = new SessionTimingHarness();
        var original = SourceFor(h.Policy.Grants[0]);
        var slow = Guid.NewGuid();
        using var revoked = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ControlledSource(original, revoked.Token)
        {
            Read = async (id, _) =>
            {
                if (id != slow)
                    return new(wrongAccount ? original with { UpstreamPrincipal = Guid.NewGuid() } : original,
                        wrongAccount ? id : Guid.NewGuid(), new byte[] { 3 });
                entered.TrySetResult();
                await release.Task;
                return new(original, id, new byte[] { 7 });
            }
        };

        var session = OpenSource(h, source);
        var pending = h.Admission.ReadCustomerAsync(session, h.Route, slow, 1);
        try
        {
            await AssertEnteredAsync(entered, pending);
            AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, Guid.NewGuid(), 1));
            Assert.Single(h.Finishes);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(Watchdog);
        }

        // A matching late reply cannot restore confidence in this connection.
        AssertWithheld(Denied, await pending);
        AssertWithheld(Denied, await h.Admission.ReadCustomerAsync(session, h.Route, slow, 1));
        Assert.Equal(2, source.Calls.Count);
        Assert.Equal(2, h.Finishes.Count);
        Assert.Equal(Denied, h.Local.OpenCustomerReadSession(h.Route, source, out var reused));
        Assert.Null(reused);
        using var fresh = new CancellationTokenSource();
        var replacement = OpenSource(h, new(SourceFor(h.Policy.Grants[0]), fresh.Token));
        AssertDelivered(await h.Admission.ReadCustomerAsync(replacement, h.Route, slow, 1));
    }

    [Fact]
    public async Task Customer_read_cancellation_without_source_confirmation_keeps_the_permit_charged()
    {
        var h = new SessionTimingHarness();
        using var revoked = new CancellationTokenSource();
        var source = new ControlledSource(SourceFor(h.Policy.Grants[0]), revoked.Token)
        {
            Read = (_, ct) =>
            {
                revoked.Cancel();
                return Task.FromCanceled<WorkloadSourceReply>(ct);
            }
        };
        var session = OpenSource(h, source);
        AssertWithheld(Indeterminate, await h.Admission.ReadCustomerAsync(session, h.Route, Guid.NewGuid(), 1));
        Assert.Single(source.Calls);
        Assert.Single(h.Starts);
        Assert.Empty(h.Finishes);
    }

    private static WorkloadSourceIdentity SourceFor(WorkloadGrant grant) =>
        new(grant.Route, grant.Binding, grant.UpstreamPrincipal, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1));

    private static IEnumerable<WorkloadSourceIdentity> DifferentAuthorities(WorkloadSourceIdentity identity)
    {
        var route = identity.Route;
        var caller = route.Caller;
        foreach (var other in new[]
        {
            caller with { Organization = OrganizationId.New() },
            caller with { Space = SpaceId.New() },
            caller with { Workload = Guid.NewGuid() },
            caller with { CredentialGeneration = caller.CredentialGeneration + 1 },
            caller with { Audience = caller.Audience + ".other" },
            caller with { Consumer = ConsumerId.New() },
            caller with { Customer = Guid.NewGuid() },
            caller with { DelegatedUser = UserId.New() }
        })
            yield return identity with { Route = route with { Caller = other } };
        yield return identity with { Route = route with { Service = McpServerId.New() } };
        yield return identity with { Route = route with { ServiceRevision = route.ServiceRevision + 1 } };
        yield return identity with { Binding = Guid.NewGuid() };
        yield return identity with { UpstreamPrincipal = Guid.NewGuid() };
    }

    private static WorkloadSession OpenSource(SessionTimingHarness h, ControlledSource source)
    {
        Assert.Equal(Admitted, h.Local.OpenCustomerReadSession(h.Route, source, out var handle));
        Assert.NotNull(handle);
        return handle!;
    }

    private sealed class ControlledSource(WorkloadSourceIdentity identity, CancellationToken signal) : IWorkloadReadSource
    {
        public WorkloadSourceIdentity Identity => identity;
        public CancellationToken Revoked => signal;
        public List<(Guid Resource, int Limit)> Calls { get; } = [];
        public Func<Guid, CancellationToken, Task<WorkloadSourceReply>> Read { get; init; } =
            (id, _) => Task.FromResult(new WorkloadSourceReply(identity, id, new byte[] { 7 }));

        public Task<WorkloadSourceReply> ReadAsync(Guid resourceId, int responseLimit, CancellationToken ct)
        {
            Calls.Add((resourceId, responseLimit));
            return Read(resourceId, ct);
        }
    }
}
