using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Npgsql;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [CapacityPostgresFact]
    public async Task Merchant_enforces_order_ownership_for_two_customers_on_the_same_bot()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var bot = policy.Grants[0].Route;
        var employee = policy.Grants[2].Route;
        await using var shop = await SyntheticMerchant.CreateAsync(db, bot);
        using var alice = await shop.ConnectAAsync();
        using var bob = await shop.ConnectBAsync();
        var a = Link(alice.Identity);
        var b = Link(bob.Identity);
        var routeB = b.Route;
        policy = policy with { Grants = policy.Grants.RemoveAt(0).Add(a).Add(b) };
        Assert.Equal(bot.Service, employee.Service);
        Assert.True(a.Route == (bot with { Caller = bot.Caller with { Customer = a.Route.Caller.Customer } }));
        Assert.True(b.Route == (bot with { Caller = bot.Caller with { Customer = b.Route.Caller.Customer } }));
        Assert.True(a.Route.Caller.Customer != b.Route.Caller.Customer);
        Assert.True(a.UpstreamPrincipal != b.UpstreamPrincipal);
        Assert.NotEqual(a.Binding, b.Binding);
        Assert.NotEqual(alice.Identity.ConnectionId, bob.Identity.ConnectionId);

        var firstOrder = Guid.NewGuid();
        var secondOrder = Guid.NewGuid();
        var missing = Guid.NewGuid();
        await shop.PutOrderForAAsync(firstOrder, 11);
        await shop.PutOrderForBAsync(secondOrder, 22);

        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 2);
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits);
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits);

        Assert.Equal(Denied, left.Local.OpenCustomerReadSession(a.Route, bob, out var wrong));
        Assert.Null(wrong);
        Assert.Equal(Denied, right.Local.OpenCustomerReadSession(employee, bob, out wrong));
        Assert.Null(wrong);

        Assert.Equal(Admitted, left.Local.OpenCustomerReadSession(a.Route, alice, out var sessionA));
        Assert.NotNull(sessionA);
        Assert.Equal(Admitted, right.Local.OpenCustomerReadSession(routeB, bob, out var sessionB));
        Assert.NotNull(sessionB);
        AssertWithheld(Denied, await left.Admission.ReadCustomerAsync(sessionA!, routeB, secondOrder, 1));
        Assert.Equal(0, alice.Reads);
        Assert.Equal(0, bob.Reads);

        AssertStatus(await ReadA(firstOrder), 11);
        AssertStatus(await ReadA(secondOrder), 0);
        AssertStatus(await ReadA(missing), 0);
        Assert.Equal(3, alice.Reads);
        Assert.True(a.UpstreamPrincipal == alice.LastAccount, "Unexpected effective merchant account.");
        Assert.Equal(0, bob.Reads);

        AssertStatus(await ReadB(secondOrder), 22);
        AssertStatus(await ReadB(firstOrder), 0);
        AssertStatus(await ReadB(missing), 0);
        Assert.Equal(3, bob.Reads);
        Assert.True(b.UpstreamPrincipal == bob.LastAccount, "Unexpected effective merchant account.");
        Assert.Equal(3, alice.Reads);

        await shop.PutOrderForAAsync(firstOrder, 33);
        AssertStatus(await ReadA(firstOrder), 33);
        await shop.PutOrderForBAsync(firstOrder, 44);
        AssertStatus(await ReadA(firstOrder), 0);
        AssertStatus(await ReadB(firstOrder), 44);

        // The source now uses B's account for A's role. The shop can see B's order;
        // the gateway must withhold that reply and reject opening the mismatched approval.
        await shop.ReassignAccountAtoBAsync();
        AssertWithheld(Denied, await ReadA(secondOrder));
        AssertWithheld(Denied, await ReadA(firstOrder));
        Assert.Equal(6, alice.Reads);
        Assert.True(b.UpstreamPrincipal == alice.LastAccount, "Expected the remapped merchant account.");
        using var changed = await shop.ConnectAAsync();
        Assert.Equal(Denied, right.Local.OpenCustomerReadSession(a.Route, changed, out wrong));
        Assert.Null(wrong);
        AssertStatus(await ReadB(secondOrder), 22);

        // The source can lose its approval while the gateway's policy is still
        // current. A completed denial must retire the handle and finish the slot.
        await shop.RemoveApprovalBAsync();
        AssertWithheld(Denied, await ReadB(secondOrder));
        Assert.Null(bob.LastAccount);
        AssertWithheld(Denied, await ReadB(missing));
        Assert.Equal(6, bob.Reads);

        // Staff use the shared service on the internal path and never invoke a customer source.
        AssertDelivered(await right.Admission.RunAsync(employee, 1, 1, Reply));
        Assert.Equal(6, alice.Reads);
        Assert.Equal(6, bob.Reads);
        Assert.Equal(0, changed.Reads);

        // Independently compare actual shop reads with the shared ledger.
        // A completed denial still consumes bytes, but holds no running slot.
        await using var ledger = new NpgsqlConnection(db.ConnectionString);
        await ledger.OpenAsync();
        await using var charges = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE customer = @a),
                   count(*) FILTER (WHERE customer = @b),
                   bool_and(started AND finished AND bytes = 17 AND workload = @bot AND customer IN (@a, @b))
            FROM workload_capacity.permits WHERE traffic = @traffic
            """, ledger);
        charges.Parameters.AddWithValue("a", a.Route.Caller.Customer!.Value);
        charges.Parameters.AddWithValue("b", b.Route.Caller.Customer!.Value);
        charges.Parameters.AddWithValue("bot", bot.Caller.Workload);
        charges.Parameters.AddWithValue("traffic", (int)WorkloadTraffic.CustomerFacing);
        await using var rows = await charges.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(alice.Reads, rows.GetInt64(0));
        Assert.Equal(bob.Reads, rows.GetInt64(1));
        Assert.True(rows.GetBoolean(2), "Unexpected customer charge or unfinished source read.");

        Task<WorkloadResult> ReadA(Guid order) => left.Admission.ReadCustomerAsync(sessionA!, a.Route, order, 1);
        Task<WorkloadResult> ReadB(Guid order) => right.Admission.ReadCustomerAsync(sessionB!, routeB, order, 1);
    }

    [CapacityPostgresFact]
    public async Task Merchant_confirmed_cancellation_releases_the_only_slot_for_another_customer()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        await using var shop = await SyntheticMerchant.CreateAsync(db, policy.Grants[0].Route);
        using var alice = await shop.ConnectAAsync();
        using var bob = await shop.ConnectBAsync();
        var a = Link(alice.Identity);
        var b = Link(bob.Identity);
        policy = policy with { Grants = policy.Grants.RemoveAt(0).Add(a).Add(b) };
        var order = Guid.NewGuid();
        await shop.PutOrderForBAsync(order, 42);
        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits);
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits);
        Assert.Equal(Admitted, left.Local.OpenCustomerReadSession(a.Route, alice, out var sessionA));
        Assert.Equal(Admitted, right.Local.OpenCustomerReadSession(b.Route, bob, out var sessionB));

        var first = await shop.HoldOrderReadAsync(
            () => left.Admission.ReadCustomerAsync(sessionA!, a.Route, order, 1),
            async () =>
            {
                AssertWithheld(Overloaded, await ReadB());
                Assert.Equal(0, bob.Reads);
                Assert.True(left.Local.CloseSession(sessionA!));
            });
        var next = await ReadB();
        AssertWithheld(Denied, first);
        AssertStatus(next, 42);
        Assert.Equal(1, bob.Reads);
        Assert.Equal(0, alice.Reads);

        Task<WorkloadResult> ReadB() => right.Admission.ReadCustomerAsync(sessionB!, b.Route, order, 1);
    }

    private static void AssertStatus(WorkloadResult result, byte expected)
    {
        Assert.Equal(Admitted, result.Decision);
        Assert.True(result.Response.Length == 1 && result.Response.Span[0] == expected, "Unexpected order status.");
    }

    private static WorkloadGrant Link(WorkloadSourceIdentity source) =>
        new(source.Route, GrantId.New(), 1, source.Binding, source.UpstreamPrincipal);
}
