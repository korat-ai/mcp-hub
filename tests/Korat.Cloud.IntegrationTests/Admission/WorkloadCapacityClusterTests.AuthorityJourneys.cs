using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Npgsql;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [CapacityPostgresFact]
    public async Task Shared_customer_withdrawal_stops_a_blocked_read_and_preserves_other_handles()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var employeeRoute = policy.Grants[2].Route;
        await using var shop = await SyntheticMerchant.CreateAsync(db, policy.Grants[0].Route);
        using var alice = await shop.ConnectAAsync();
        using var aliceOnRight = await shop.ConnectAAsync();
        using var bob = await shop.ConnectBAsync();
        var a = Link(alice.Identity);
        var b = Link(bob.Identity);
        policy = policy with { Grants = policy.Grants.RemoveAt(0).Add(a).Add(b) };
        Assert.Equal(a.Route.Caller.Workload, b.Route.Caller.Workload);
        Assert.NotEqual(a.Route.Caller.Customer, b.Route.Caller.Customer);

        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();
        await shop.PutOrderForAAsync(orderA, 11);
        await shop.PutOrderForBAsync(orderB, 22);
        var writer = new PostgresWorkloadAuthority(db.Factory);
        Assert.True(await writer.PublishAsync(policy, 0));
        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 1);
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits,
            authority: new PostgresWorkloadAuthority(db.Factory));
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits,
            authority: new PostgresWorkloadAuthority(db.Factory));

        var observedAlice = new ObservedMerchantRead(alice);
        var leftA = await OpenRead(left, observedAlice);
        var rightA = await OpenRead(right, aliceOnRight);
        var rightB = await OpenRead(right, bob);
        var employee = await OpenAuthoritySessionAsync(right, employeeRoute);
        AssertStatus(await right.Admission.ReadCustomerAsync(rightA, a.Route, orderA, 1), 11);
        AssertStatus(await ReadB(), 22);
        AssertSessionPayload(await employee.Run(Call, (target, _) => ReplyTo(target, 33)), 33);

        var withdrawn = policy with { Revision = 2, Grants = policy.Grants.Remove(a) };
        var stopped = await shop.HoldOrderReadAsync(
            () => left.Admission.ReadCustomerAsync(leftA, a.Route, orderA, 1),
            async () =>
            {
                Assert.Equal(0, alice.Reads);
                await using var ledger = new NpgsqlConnection(db.ConnectionString);
                await ledger.OpenAsync();
                await using var active = new NpgsqlCommand("""
                    SELECT count(*) FROM workload_capacity.permits
                    WHERE traffic = @traffic AND customer = @customer AND started AND NOT finished
                    """, ledger);
                active.Parameters.AddWithValue("traffic", (int)WorkloadTraffic.CustomerFacing);
                active.Parameters.AddWithValue("customer", a.Route.Caller.Customer!.Value);
                Assert.Equal(1L, (long)(await active.ExecuteScalarAsync())!);

                // Only durable authority changes while the source read is blocked.
                Assert.True(await writer.PublishAsync(withdrawn, policy.Revision));
            });
        AssertWithheld(Denied, stopped);
        Assert.Equal(0, alice.Reads);
        Assert.False(alice.Revoked.IsCancellationRequested);
        var receipt = observedAlice.Receipt;
        Assert.NotNull(receipt);
        Assert.True(receipt!.Stopped);
        Assert.True(receipt.Identity == alice.Identity && receipt.ResourceId == orderA);
        Assert.True(receipt.Payload.IsEmpty);

        // The real source read returned an acknowledged stop while the shop's
        // lock was held. Its only shared slot must be available to B again.
        // First address A on the other gateway, whose handle was already usable.
        AssertWithheld(Denied, await right.Admission.ReadCustomerAsync(rightA, a.Route, orderA, 1));
        Assert.Equal(1, aliceOnRight.Reads);
        using var freshAlice = await shop.ConnectAAsync();
        var reopened = await right.Local.OpenCustomerReadSessionAsync(a.Route, freshAlice);
        Assert.Equal(Denied, reopened.Decision);
        Assert.Null(reopened.Session);
        Assert.Equal(0, freshAlice.Reads);

        AssertStatus(await ReadB(), 22);
        Assert.Equal(2, bob.Reads);
        AssertSessionPayload(await employee.Run(Call, (target, _) => ReplyTo(target, 34)), 34);

        async Task<WorkloadSession> OpenRead(Gateway gateway, IWorkloadReadSource source)
        {
            var opened = await gateway.Local.OpenCustomerReadSessionAsync(source.Identity.Route, source);
            Assert.Equal(Admitted, opened.Decision);
            Assert.NotNull(opened.Session);
            return opened.Session!;
        }

        Task<WorkloadResult> ReadB() => right.Admission.ReadCustomerAsync(rightB, b.Route, orderB, 1);
    }

    [CapacityPostgresFact]
    public async Task Shared_policy_changes_retire_cached_discovery_and_events_even_after_reapproval()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var grantA = policy.Grants[0];
        var grantC = policy.Grants[1];
        var routeA = grantA.Route;
        var routeC = grantC.Route;
        var employeeRoute = policy.Grants[2].Route;
        var writer = new PostgresWorkloadAuthority(db.Factory);
        Assert.True(await writer.PublishAsync(policy, 0));
        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 2);
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits,
            authority: new PostgresWorkloadAuthority(db.Factory));
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits,
            authority: new PostgresWorkloadAuthority(db.Factory));

        var a = await OpenAuthoritySessionAsync(left, routeA);
        var sibling = await OpenAuthoritySessionAsync(right, routeA);
        var c = await OpenAuthoritySessionAsync(right, routeC);
        var employee = await OpenAuthoritySessionAsync(left, employeeRoute);
        var unexpectedCalls = 0;
        await Establish(a, 10);
        await Establish(sibling, 11);
        await Establish(c, 30);
        await Establish(employee, 40);

        var registrationC = policy.Registrations.Single(r => r.Workload == routeC.Caller.Workload);
        var generation = registrationC.CredentialGeneration + 1;
        var rotatedRouteC = routeC with { Caller = routeC.Caller with { CredentialGeneration = generation } };
        var rotatedGrantC = grantC with
        {
            Route = rotatedRouteC, Generation = grantC.Generation + 1,
            Binding = Guid.NewGuid(), UpstreamPrincipal = Guid.NewGuid()
        };
        var withdrawn = policy with
        {
            Revision = 2,
            Registrations = policy.Registrations.Replace(registrationC, registrationC with
            {
                CredentialGeneration = generation
            }),
            Grants = policy.Grants.Remove(grantA).Replace(grantC, rotatedGrantC)
        };
        Assert.True(await writer.PublishAsync(withdrawn, policy.Revision));
        AssertWithheld(Denied, await a.Run(Discover, Unexpected));
        AssertWithheld(Denied, await a.Run(ReadEvent, Unexpected));
        var denied = await left.Local.OpenSessionAsync(routeA);
        Assert.Equal(Denied, denied.Decision);
        Assert.Null(denied.Session);
        AssertSessionPayload(await employee.Run(ReadEvent, Unexpected), 40, 5);
        AssertSessionPayload(await employee.Run(Call, (target, _) => ReplyTo(target, 40, 6)), 40, 6);

        var reapproved = withdrawn with
        {
            Revision = 3,
            Grants = withdrawn.Grants.Add(grantA with
            {
                Id = GrantId.New(), Generation = grantA.Generation + 1,
                Binding = Guid.NewGuid(), UpstreamPrincipal = Guid.NewGuid()
            })
        };
        // No operation on the other gateway preceded reapproval. It must retire
        // its old recipients even if its next policy read skips revision 2.
        Assert.True(await writer.PublishAsync(reapproved, withdrawn.Revision));
        AssertWithheld(Denied, await sibling.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await sibling.Run(Discover, Unexpected));
        AssertWithheld(Denied, await c.Run(Discover, Unexpected));
        AssertWithheld(Denied, await c.Run(ReadEvent, Unexpected));
        denied = await right.Local.OpenSessionAsync(routeC);
        Assert.Equal(Denied, denied.Decision);
        Assert.Null(denied.Session);

        // The authority reader validates the local snapshot. Only after both
        // stale gateways have denied their old state may the trusted adapter
        // install the new snapshot to enable the newly approved recipients.
        Assert.True(left.Local.Install(reapproved));
        Assert.True(right.Local.Install(reapproved));
        var replacementA = await OpenAuthoritySessionAsync(right, routeA);
        var replacementC = await OpenAuthoritySessionAsync(right, rotatedRouteC);
        Assert.NotEqual(sibling.Handle.Id, replacementA.Handle.Id);
        Assert.NotEqual(c.Handle.Id, replacementC.Handle.Id);
        AssertWithheld(Denied, await replacementA.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await replacementC.Run(ReadEvent, Unexpected));
        AssertSessionPayload(await replacementA.Run(Discover, (target, _) => ReplyTo(target, 12, 1)), 12, 1);
        AssertSessionPayload(await replacementC.Run(Discover, (target, _) => ReplyTo(target, 31, 1)), 31, 1);
        AssertWithheld(Denied, await a.Run(Discover, Unexpected));
        AssertWithheld(Denied, await a.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await sibling.Run(Discover, Unexpected));
        AssertWithheld(Denied, await sibling.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await c.Run(Discover, Unexpected));
        AssertWithheld(Denied, await c.Run(ReadEvent, Unexpected));
        AssertSessionPayload(await employee.Run(Call, (target, _) => ReplyTo(target, 40, 7)), 40, 7);
        Assert.Equal(0, Volatile.Read(ref unexpectedCalls));

        async Task Establish(SessionConnection connection, byte marker)
        {
            AssertSessionPayload(await connection.Run(Discover, (target, _) => ReplyTo(target, marker, 1)), marker, 1);
            AssertSessionPayload(await connection.Run(Discover, Unexpected), marker, 1);
            AssertSessionPayload(await connection.Run(Subscribe, (target, _) => ReplyTo(target, marker, 3)), marker, 3);
            AssertSessionPayload(await connection.Run(Notify, (target, _) => ReplyTo(target, marker, 4)));
            AssertSessionPayload(await connection.Run(ReadEvent, Unexpected), marker, 4);
            AssertSessionPayload(await connection.Run(Notify, (target, _) => ReplyTo(target, marker, 5)));
        }

        Task<WorkloadSessionResponse> Unexpected(WorkloadSessionTarget recipient, CancellationToken _)
        {
            Interlocked.Increment(ref unexpectedCalls);
            return ReplyTo(recipient, 0);
        }
    }

    private static async Task<SessionConnection> OpenAuthoritySessionAsync(Gateway gateway, WorkloadRoute route)
    {
        var opened = await gateway.Local.OpenSessionAsync(route);
        Assert.Equal(Admitted, opened.Decision);
        Assert.NotNull(opened.Session);
        return new(gateway, opened.Session!, route);
    }

    private sealed class ObservedMerchantRead(SyntheticMerchant.Source source) : IWorkloadReadSource
    {
        public WorkloadSourceIdentity Identity => source.Identity;
        public CancellationToken Revoked => source.Revoked;
        public WorkloadSourceReply? Receipt { get; private set; }

        public async Task<WorkloadSourceReply> ReadAsync(Guid resourceId, int responseLimit, CancellationToken ct)
        {
            var reply = await source.ReadAsync(resourceId, responseLimit, ct);
            Receipt = reply;
            return reply;
        }
    }
}
