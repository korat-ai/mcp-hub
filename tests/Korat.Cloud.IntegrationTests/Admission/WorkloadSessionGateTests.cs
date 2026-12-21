using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed class WorkloadSessionGateTests
{
    private readonly AdmissionClock _clock = new();
    private readonly WorkloadSessionLimits _limits = new(2, 1, 1, 2, 16,
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(3));
    private readonly WorkloadPolicy _policy;
    private readonly WorkloadRoute _route;
    private readonly LocalWorkloadAdmission _gate;

    public WorkloadSessionGateTests()
    {
        var org = OrganizationId.New();
        var space = SpaceId.New();
        var service = McpServerId.New();
        var consumer = ConsumerId.New();
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();
        var x = Register();
        var y = Register();
        var z = Register();
        var staff = Register(WorkloadTraffic.Internal);
        _policy = new(org, 1, [x, y, z, staff],
            [Grant(x, customerA), Grant(x, customerB), Grant(y, customerA), Grant(y, customerB),
                Grant(z, Guid.NewGuid()), Grant(staff, null)]);
        _route = _policy.Grants[0].Route;
        _gate = Create(_limits);

        WorkloadRegistration Register(WorkloadTraffic traffic = WorkloadTraffic.CustomerFacing) =>
            new(org, space, Guid.NewGuid(), 1, traffic.ToString(), UserId.New(), traffic);

        WorkloadGrant Grant(WorkloadRegistration bot, Guid? customer) =>
            new(new(new(org, space, bot.Workload, 1, bot.Audience, consumer, customer, null), service, 1),
                GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
    }

    [Fact]
    public void Session_limits_apply_per_customer_across_bots_and_preserve_the_other_class()
    {
        var otherBuyer = _policy.Grants[1].Route;
        var otherBot = _policy.Grants[2].Route;
        var independent = _policy.Grants[3].Route;
        var otherPair = _policy.Grants[4].Route;
        var staff = _policy.Grants[5].Route;
        var a = Open();
        Assert.Equal(Overloaded, _gate.OpenSession(otherBuyer, out _));
        Assert.Equal(Overloaded, _gate.OpenSession(otherBot, out _));
        Assert.Equal(Admitted, _gate.OpenSession(independent, out _));
        Assert.Equal(Overloaded, _gate.OpenSession(otherPair, out _));
        Assert.Equal(Admitted, _gate.OpenSession(staff, out _));
        Assert.True(_gate.CloseSession(a));
        Assert.Equal(Admitted, _gate.OpenSession(otherPair, out _));
        Assert.False(_gate.CloseSession(a));
        Assert.Equal(Overloaded, _gate.OpenSession(_route, out _));
    }

    [Fact]
    public void A_late_permit_only_shortens_a_live_lease_and_cannot_restore_a_closed_connection()
    {
        var session = Open();
        Assert.Equal(Admitted, _gate.AdmitSession(session, _route, Call, 1, 1, out var first));
        Assert.Equal(Admitted, _gate.AdmitSession(session, _route, Call, 1, 1, out var second));
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        Assert.True(_gate.TryBind(first!, a));
        Assert.True(_gate.TryBind(second!, b));
        _clock.AdvanceTo(2);
        Assert.True(_gate.TryApplyPermit(first!, TimeSpan.FromSeconds(3)));
        Assert.True(_gate.TryApplyPermit(first!, TimeSpan.FromSeconds(30)));
        _clock.AdvanceTo(4);
        Assert.False(a.IsCancellationRequested);
        _clock.AdvanceTo(5);
        Assert.True(a.IsCancellationRequested);
        Assert.False(_gate.TryDispatch(first!, Deadline(), default, out _, out _));
        Assert.False(b.IsCancellationRequested);
        Assert.True(_gate.CloseSession(session));
        Assert.True(b.IsCancellationRequested);
        Assert.NotEqual(session.Id, Open().Id);
        Assert.False(_gate.TryApplyPermit(second!, TimeSpan.FromSeconds(5)));
        Assert.False(_gate.TryDispatch(second!, Deadline(), default, out _, out _));
    }

    [Fact]
    public void Session_expiry_stops_active_work_even_after_policy_renewal_and_frees_the_slot()
    {
        var session = Open();
        _clock.AdvanceTo(8);
        using var pending = Start(session, Call);
        _clock.AdvanceTo(9);
        Assert.True(_gate.Install(_policy with { Revision = 2 }));
        _clock.AdvanceTo(10);
        Assert.False(pending.Stop.IsCancellationRequested);
        _clock.AdvanceTo(14);
        Assert.False(pending.Stop.IsCancellationRequested);
        _clock.AdvanceTo(15);
        Assert.True(pending.Stop.IsCancellationRequested);
        Assert.Equal(Denied, Finish(pending, 1).Decision);
        var fresh = Open();
        Assert.NotEqual(session.Id, fresh.Id);
        Assert.Equal(Denied, Admit(session, Call));
        // The policy expires at 19, before this second session. A fresh
        // snapshot must discard the idle handle even if nobody read at 19.
        _clock.AdvanceTo(20);
        Assert.True(_gate.Install(_policy with { Revision = 3 }));
        Assert.Equal(Denied, Admit(fresh, Call));
        Assert.NotEqual(fresh.Id, Open().Id);
    }

    [Fact]
    public void Expired_cache_hits_are_withheld_and_an_old_discovery_cannot_fill_a_new_revision()
    {
        var session = Open();
        using var first = Start(session, Discover);
        Assert.Equal(Admitted, Finish(first, 1).Decision);
        _clock.AdvanceTo(2);
        using var hit = Start(session, Discover, localRead: true);
        _clock.AdvanceTo(3);
        Assert.Equal(Denied, Finish(hit).Decision);
        using var late = Start(session, Discover);
        Assert.True(_gate.Install(_policy with { Revision = 2 }));
        Assert.Equal(Admitted, Finish(late, 2).Decision);
        using var fresh = Start(session, Discover);
        Assert.Equal(Admitted, Finish(fresh, 3).Decision);
        using var current = Start(session, Discover, localRead: true);
        Assert.Equal(new byte[] { 3 }, Finish(current).Response.ToArray());
        using var crossing = Start(session, Discover, localRead: true);
        Assert.True(_gate.Install(_policy with { Revision = 3, Grants = _policy.Grants.RemoveAt(1) }));
        Assert.Equal(new byte[] { 3 }, Finish(crossing).Response.ToArray());
        // No new read may hit the previous revision's catalog.
        using var refill = Start(session, Discover);
        Assert.Equal(Admitted, Finish(refill, 4).Decision);
        using var revoked = Start(session, Discover, localRead: true);
        Assert.True(_gate.Install(_policy with { Revision = 4, Grants = [] }));
        Assert.True(revoked.Stop.IsCancellationRequested);
        Assert.Equal(Denied, Finish(revoked).Decision);
    }

    [Fact]
    public void A_delayed_discovery_cannot_overwrite_the_more_recent_catalog_or_extend_its_lifetime()
    {
        var session = Open();
        using var delayed = Start(session, Discover);
        using var newer = Start(session, Discover);
        Assert.Equal(new byte[] { 2 }, Finish(newer, 2).Response.ToArray());
        _clock.AdvanceTo(2);
        // Each request still receives its own answer. Future reads must not
        // regress when the earlier request finally returns.
        Assert.Equal(new byte[] { 1 }, Finish(delayed, 1).Response.ToArray());
        using var read = Start(session, Discover, localRead: true);
        Assert.Equal(new byte[] { 2 }, Finish(read).Response.ToArray());
        _clock.AdvanceTo(3);
        using var afterExpiry = Start(session, Discover);
        Assert.Equal(new byte[] { 3 }, Finish(afterExpiry, 3).Response.ToArray());
    }

    [Fact]
    public void Duplicate_subscribe_and_cancelled_reads_do_not_duplicate_or_consume_notifications()
    {
        var session = Open();
        using var first = Start(session, Subscribe);
        Assert.NotEqual(Admitted, Admit(session, Subscribe));
        Assert.Equal(Denied, Admit(session, Notify));
        Assert.Equal(Admitted, Finish(first, 1).Decision);
        using var push = Start(session, Notify);
        Assert.Equal(Admitted, Finish(push, 7, 8).Decision);
        using var cancelled = Start(session, ReadEvent, localRead: true);
        cancelled.Stop.Cancel();
        Assert.Equal(Denied, Finish(cancelled).Decision);
        using var read = Start(session, ReadEvent, localRead: true);
        Assert.Equal(new byte[] { 7, 8 }, Finish(read).Response.ToArray());
        Assert.Equal(Denied, Finish(read).Decision);
        Assert.Equal(Denied, Admit(session, ReadEvent));
    }

    [Fact]
    public void Replaced_or_closed_sessions_cannot_finish_or_reuse_a_pending_lease()
    {
        var original = Open();
        using var running = Start(original, Call);
        Assert.Equal(Admitted, _gate.AdmitSession(original, _route, Call, 1, 1, out var waiting));
        Assert.True(_gate.CloseSession(original));
        Assert.True(running.Stop.IsCancellationRequested);
        var replacement = Open();
        using var stop = new CancellationTokenSource();
        Assert.False(_gate.TryBind(waiting!, stop, TimeSpan.FromMinutes(1)));
        Assert.Equal(Denied, Finish(running, 1).Decision);
        using var current = Start(replacement, Discover);
        Assert.False(_gate.TryComplete(current.Lease, current.Lease.Partition, 1));
        Assert.True(_gate.Install(_policy with { Revision = 2,
            Grants = _policy.Grants.SetItem(0, _policy.Grants[0] with { UpstreamPrincipal = Guid.NewGuid() }) }));
        Assert.Equal(Denied, Admit(replacement, Call));
        Assert.NotEqual(replacement.Id, Open().Id);
    }

    [Fact]
    public void Sessions_require_explicit_limits_and_a_known_bounded_operation()
    {
        var off = Create(null);
        Assert.NotEqual(Admitted, off.OpenSession(_route, out var disabled));
        Assert.Null(disabled);
        Assert.ThrowsAny<ArgumentException>(() => Create(_limits with { MaxPayloadBytes = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Create(_limits with { Lifetime = TimeSpan.Zero }));
        var session = Open();
        Assert.Equal(Denied, Admit(session, (WorkloadSessionOperation)99));
        Assert.Equal(Denied, _gate.AdmitSession(session, _route, Call, 0, 17, out _));
        using var accepted = Start(session, Call);
        Assert.Equal(Admitted, Finish(accepted, 1).Decision);
    }

    private LocalWorkloadAdmission Create(WorkloadSessionLimits? limits)
    {
        WorkloadLimit limit = new(10, 100, 10000);
        WorkloadBudget budget = new(limit, limit, limit);
        var gate = new LocalWorkloadAdmission(_policy.Organization, budget, budget, TimeSpan.FromMinutes(1),
            TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(10), _clock, limits);
        Assert.True(gate.Install(_policy));
        return gate;
    }

    private WorkloadSession Open()
    {
        Assert.Equal(Admitted, _gate.OpenSession(_route, out var session));
        return Assert.IsType<WorkloadSession>(session);
    }

    private WorkloadDecision Admit(WorkloadSession session, WorkloadSessionOperation op) =>
        _gate.AdmitSession(session, _route, op, 1, 16, out _);

    private sealed record Pending(LocalWorkloadAdmission.Lease Lease, CancellationTokenSource Stop,
        WorkloadSessionTarget Target) : IDisposable
    {
        public void Dispose() => Stop.Dispose();
    }

    private WorkloadDeadline Deadline() =>
        new(_clock, _clock.GetTimestamp(), _clock.GetUtcNow(), TimeSpan.FromSeconds(10));

    private Pending Start(WorkloadSession session, WorkloadSessionOperation op, bool localRead = false)
    {
        Assert.Equal(Admitted, _gate.AdmitSession(session, _route, op, 1, 16, out var lease));
        var stop = new CancellationTokenSource();
        Assert.True(_gate.TryBind(lease!, stop, TimeSpan.FromMinutes(1)));
        Assert.True(_gate.TryDispatch(lease!, Deadline(), default, out var target, out var skipDispatch));
        Assert.Equal(localRead, skipDispatch);
        Assert.Equal(session.Id, target!.SessionId);
        return new(lease!, stop, target);
    }

    private WorkloadResult Finish(Pending request, params byte[] payload) =>
        _gate.CompleteSession(request.Lease, request.Target, payload);
}
