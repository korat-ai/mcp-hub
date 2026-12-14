using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using static Korat.Cloud.Gateways.Admission.LocalWorkloadAdmission;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;

namespace Korat.Auth.Tests.Admission;

public sealed class LocalWorkloadAdmissionTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private readonly Clock _clock = new();
    private readonly OrganizationId _org = OrganizationId.New();
    private readonly WorkloadRegistration _staff, _public;
    private readonly WorkloadGrant _internal, _a, _b;
    private readonly WorkloadPolicy _policy;
    private readonly LocalWorkloadAdmission _gate;

    public LocalWorkloadAdmissionTests()
    {
        var space = SpaceId.New();
        var service = McpServerId.New();
        var consumer = ConsumerId.New();
        _staff = new(_org, space, Guid.NewGuid(), 1, "staff", UserId.New(), WorkloadTraffic.Internal);
        _public = new(_org, space, Guid.NewGuid(), 1, "web", UserId.New(), WorkloadTraffic.CustomerFacing);
        _internal = Grant(_staff, null);
        _a = Grant(_public, Guid.NewGuid());
        _b = Grant(_public, Guid.NewGuid());
        _policy = new(_org, 1, [_staff, _public], [_internal, _a, _b]);
        _gate = Create(new(2, 4, 100), customer: new(1, 3, 80));

        WorkloadGrant Grant(WorkloadRegistration registration, Guid? customer)
        {
            var caller = new VerifiedWorkload(_org, space, registration.Workload, 1,
                registration.Audience, consumer, customer, null);
            return new(new(caller, service, 1), GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
        }
    }

    private LocalWorkloadAdmission Create(WorkloadLimit total, WorkloadLimit? workload = null,
        WorkloadLimit? customer = null)
    {
        WorkloadBudget budget = new(total, workload ?? total, customer ?? total);
        var gate = new LocalWorkloadAdmission(_org, budget, budget, TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60), _clock);
        Assert.True(gate.Install(_policy));
        return gate;
    }

    private static Lease Acquire(LocalWorkloadAdmission gate, WorkloadGrant grant, int bytes = 1, int response = 4)
    {
        Assert.Equal(Admitted, gate.Admit(grant.Route, bytes, response, out var lease));
        return Assert.IsType<Lease>(lease);
    }

    [Fact]
    public void Same_service_and_consumer_are_partitioned_by_customer_and_effective_grant()
    {
        var first = Acquire(_gate, _a);
        var second = Acquire(_gate, _b);
        Assert.Equal(_a.UpstreamPrincipal, first.Partition.Grant.UpstreamPrincipal);
        Assert.Equal(_b.Binding, second.Partition.Grant.Binding);
        var cache = new Dictionary<WorkloadPartition, string> { [first.Partition] = "private" };
        Assert.False(cache.ContainsKey(second.Partition));
        Assert.False(_gate.TryComplete(first, second.Partition, 1));
        Assert.False(_gate.TryComplete(first, first.Partition, 1));
        Assert.True(_gate.TryComplete(second, second.Partition, 4));
        Assert.False(_gate.TryComplete(second, second.Partition, 4));

        // Equalize all fields except the customer to ensure the partition actually includes it.
        var otherCustomer = _a with { Route = _b.Route };
        Assert.False(cache.ContainsKey(new(1, _public, otherCustomer)));
    }

    [Fact]
    public void No_fallback_for_unknown_or_inconsistent_verified_context()
    {
        var caller = _a.Route.Caller;
        VerifiedWorkload[] others = [
            caller with { Organization = OrganizationId.New() }, caller with { Space = SpaceId.New() },
            caller with { Consumer = ConsumerId.New() }, caller with { Customer = null },
            caller with { Customer = Guid.NewGuid() }, caller with { Audience = "staff" },
            caller with { Workload = _staff.Workload }, caller with { DelegatedUser = _staff.Owner },
            caller with { CredentialGeneration = 2 }
        ];
        foreach (var other in others)
            Assert.Equal(Denied, _gate.Admit(_a.Route with { Caller = other }, 1, 1, out _));
        Assert.Equal(Denied, _gate.Admit(_a.Route with { ServiceRevision = 2 }, 1, 1, out _));
        Assert.Equal(Denied, _gate.Admit(_a.Route with { Service = McpServerId.New() }, 1, 1, out _));
        Assert.Equal(Denied, _gate.Admit(_a.Route, -1, 2, out _));
        Assert.Equal(Denied, _gate.Admit(_a.Route, 2, -1, out _));
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, int.MaxValue, int.MaxValue, out _));
    }

    [Fact]
    public void Ambiguous_or_malformed_authority_fences_existing_and_future_calls()
    {
        var active = Acquire(_gate, _a);
        var ambiguous = _a with { Id = GrantId.New(), Binding = Guid.NewGuid() };
        Assert.False(_gate.Install(_policy with { Revision = 2, Grants = [_a, ambiguous] }));
        Assert.False(_gate.TryComplete(active, active.Partition, 1));
        Assert.Equal(Unavailable, _gate.Admit(_a.Route, 1, 1, out _));
        Assert.False(_gate.Install(_policy));
        Assert.False(_gate.Install(_policy with { Revision = 3, Registrations = [_staff, _public, _public] }));
        Assert.False(_gate.Install(_policy with { Revision = 4, Grants = [_a with { UpstreamPrincipal = default }] }));
        Assert.False(_gate.Install(_policy with { Revision = 5, Registrations = [_staff, _public with { Traffic = WorkloadTraffic.Internal }] }));
        Assert.False(_gate.Install(_policy with { Revision = 6, Registrations = [_staff, _public with { Traffic = (WorkloadTraffic)99 }] }));
        Assert.True(_gate.Install(_policy with { Revision = 7 }));
        Acquire(_gate, _a);
    }

    [Fact]
    public void Neither_upstream_nor_binding_can_bridge_trust_boundaries()
    {
        var sameAccount = _a with { UpstreamPrincipal = _internal.UpstreamPrincipal };
        Assert.False(_gate.Install(_policy with { Revision = 2, Grants = [_internal, sameAccount] }));
        var sameBinding = _b with { Binding = _a.Binding };
        Assert.False(_gate.Install(_policy with { Revision = 3, Grants = [_a, sameBinding] }));
    }

    [Fact]
    public void Aggregate_capacity_cannot_be_multiplied_by_registering_more_workloads()
    {
        var other = _public with { Workload = Guid.NewGuid() };
        var grant = _b with { Route = _b.Route with { Caller = _b.Route.Caller with { Workload = other.Workload } } };
        var gate = Create(new(1, 10, 100), workload: new(5, 10, 100));
        Assert.True(gate.Install(_policy with {
            Revision = 2, Registrations = [_public, other, _staff], Grants = [_a, grant, _internal]
        }));
        var lease = Acquire(gate, grant);
        Assert.Equal(Overloaded, gate.Admit(_a.Route, 1, 1, out _));
        Acquire(gate, _internal);
        gate.Cancel(lease);
        Acquire(gate, _a);
    }

    [Fact]
    public void A_reissued_grant_does_not_restore_access_to_a_cached_result_or_pending_delivery()
    {
        var old = Acquire(_gate, _a);
        Assert.True(_gate.Install(_policy with { Revision = 2, Grants = [] }));
        Assert.True(_gate.Install(_policy with { Revision = 3 }));
        var fresh = Acquire(_gate, _a);
        Assert.NotEqual(old.Partition, fresh.Partition);
        Assert.False(_gate.TryComplete(old, old.Partition, 0));
        Assert.True(_gate.TryComplete(fresh, fresh.Partition, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Saturation_never_borrows_from_the_other_class(bool publicPressure)
    {
        var gate = Create(new(2, 100, 1000));
        var hot = publicPressure ? _a : _internal;
        var cold = publicPressure ? _internal : _a;
        var results = new WorkloadDecision[64];
        Parallel.For(0, results.Length, i => results[i] = gate.Admit(hot.Route, 1, 1, out _));
        Assert.Equal(2, results.Count(x => x == Admitted));
        Assert.Equal(62, results.Count(x => x == Overloaded));
        Acquire(gate, cold);
        Acquire(gate, cold);
    }

    [Fact]
    public void Tenant_and_workload_limits_precede_total_without_charging_rejections()
    {
        Acquire(_gate, _a);
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, 1, 1, out _));
        Acquire(_gate, _b);
        var gate = Create(new(3, 5, 100), workload: new(1, 5, 100));
        Acquire(gate, _a);
        Assert.Equal(Overloaded, gate.Admit(_b.Route, 1, 1, out _));
        Acquire(gate, _internal);
    }

    [Fact]
    public void Byte_and_request_charges_survive_cancel_oversized_reply_and_policy_refresh()
    {
        var lease = Acquire(_gate, _a, 50, 30);
        Assert.False(_gate.TryComplete(lease, lease.Partition, 31));
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, 1, 0, out _));
        _gate.Cancel(Acquire(_gate, _b, 10, 10));
        Assert.True(_gate.Install(_policy with { Revision = 2 }));
        Assert.Equal(Overloaded, _gate.Admit(_b.Route, 0, 1, out _));
        Acquire(_gate, _internal, 50, 50);
        _clock.Seconds = 10;
        for (var i = 0; i < 4; ++i) _gate.Cancel(Acquire(_gate, i % 2 == 0 ? _a : _b));
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, 1, 0, out _));
    }

    [Fact]
    public void Credential_rotation_and_grant_withdrawal_do_not_fence_unrelated_calls()
    {
        var staff = Acquire(_gate, _internal);
        var first = Acquire(_gate, _a);
        var second = Acquire(_gate, _b);
        Assert.True(_gate.Install(_policy with { Revision = 2, Grants = [_internal, _b] }));
        Assert.False(_gate.TryComplete(first, first.Partition, 1));
        Assert.True(_gate.TryComplete(second, second.Partition, 1));
        var old = Acquire(_gate, _b);
        var replacement = _b with { Route = _b.Route with { Caller = _b.Route.Caller with { CredentialGeneration = 2 } } };
        Assert.True(_gate.Install(_policy with {
            Revision = 3, Registrations = [_staff, _public with { CredentialGeneration = 2 }],
            Grants = [_internal, replacement]
        }));
        Assert.False(_gate.Install(_policy));
        Assert.Equal(Denied, _gate.Admit(_b.Route, 1, 1, out _));
        Assert.False(_gate.TryComplete(old, old.Partition, 1));
        Acquire(_gate, replacement);
        Assert.True(_gate.TryComplete(staff, staff.Partition, 1));
    }

    [Fact]
    public void Lost_reservation_expires_at_deadline_not_at_window_reset()
    {
        var lost = Acquire(_gate, _a);
        _clock.Seconds = 10;
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, 1, 1, out _));
        _clock.Seconds = 15;
        var current = Acquire(_gate, _a);
        _gate.Cancel(lost);
        Assert.False(_gate.TryComplete(lost, current.Partition, 1));
        Assert.Equal(Overloaded, _gate.Admit(_a.Route, 1, 1, out _));
        Assert.True(_gate.TryComplete(current, current.Partition, 1));
    }

    [Fact]
    public void Policy_outage_and_expiry_require_fresh_authority_and_never_revive_pending_work()
    {
        var old = Acquire(_gate, _a);
        _gate.Invalidate();
        Assert.Equal(Unavailable, _gate.Admit(_a.Route, 1, 1, out _));
        Assert.False(_gate.Install(_policy));
        Assert.True(_gate.Install(_policy with { Revision = 2 }));
        Assert.False(_gate.TryComplete(old, old.Partition, 1));
        _clock.Seconds = 59;
        var active = Acquire(_gate, _b);
        _clock.Seconds = 60;
        Assert.False(_gate.TryComplete(active, active.Partition, 1));
        Assert.Equal(Unavailable, _gate.Admit(_b.Route, 1, 1, out _));
        Assert.True(_gate.Install(_policy with { Revision = 3 }));
        Acquire(_gate, _b);
    }
}
