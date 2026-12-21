using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using static Korat.Cloud.Gateways.Admission.WorkloadDecision;
using static Korat.Cloud.Gateways.Admission.WorkloadSessionOperation;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    private static readonly WorkloadSessionLimits SessionLimits =
        new(16, 8, 8, 2, 8, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));

    [CapacityPostgresFact]
    public async Task Private_sessions_isolate_customer_catalogs_calls_and_events_through_policy_changes()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var grantA = policy.Grants[0];
        var routeA = grantA.Route;
        var routeB = routeA with { Caller = routeA.Caller with { Customer = Guid.NewGuid() } };
        var grantB = new WorkloadGrant(routeB, GrantId.New(), 1, Guid.NewGuid(), Guid.NewGuid());
        var grantC = policy.Grants[1];
        var routeC = grantC.Route;
        var staffRoute = policy.Grants[2].Route;
        policy = policy with { Grants = policy.Grants.Add(grantB) };

        Assert.Equal(routeA.Caller.Workload, routeB.Caller.Workload);
        Assert.NotEqual(routeA.Caller.Customer, routeB.Caller.Customer);
        Assert.NotEqual(routeA.Caller.Workload, routeC.Caller.Workload);
        Assert.All(new[] { routeB, routeC, staffRoute }, route => Assert.Equal(routeA.Service, route.Service));

        await ProvisionAsync(db, policy, WorkloadTraffic.CustomerFacing, 2);
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 1);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits);
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits);

        // A and B share a gateway, a service and a workload. C and staff use the other silo.
        var a = Open(left, routeA);
        var b = Open(left, routeB);
        var c = Open(right, routeC);
        var staff = Open(right, staffRoute);
        var sibling = Open(left, routeA);
        Assert.Equal(5, new[] { a, b, c, staff, sibling }.Select(connection => connection.Handle.Id).Distinct().Count());
        var unexpectedCalls = 0;
        var wrongRecipientCalls = 0;

        var targetA = await Establish(a, 10);
        var targetB = await Establish(b, 20);
        var targetC = await Establish(c, 30);
        var targetStaff = await Establish(staff, 40);
        var siblingTarget = await Establish(sibling, 50);
        Assert.Equal(targetA.Partition, siblingTarget.Partition);
        Assert.NotEqual(targetA.SessionId, siblingTarget.SessionId);

        AssertWithheld(Denied, await left.Admission.RunSessionAsync(a.Handle, routeB, Call, 1, 8, Unexpected));
        AssertWithheld(Denied, await a.Run(Call, (_, _) => WrongRecipient(siblingTarget)));
        AssertWithheld(Denied, await a.Run(Notify, (_, _) => WrongRecipient(siblingTarget)));
        AssertSessionPayload(await sibling.Run(ReadEvent, Unexpected), 50, 4);
        AssertWithheld(Denied, await sibling.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await b.Run(Subscribe, Unexpected));

        // One event is already queued. Charge the next, but never overwrite either on overflow.
        var queued = new byte[] { 20, 5 };
        AssertSessionPayload(await b.Run(Notify, (_, _) => ReplyTo(targetB, queued)));
        queued[1] = 0;
        AssertWithheld(Overloaded, await b.Run(Notify, Unexpected));
        AssertWithheld(Denied, await b.Run(ReadEvent, Unexpected, responseLimit: 1));
        AssertWithheld(Denied, await b.Run(Discover, Unexpected, responseLimit: 1));
        AssertSessionPayload(await b.Run(Discover, Unexpected), 20, 1);

        // Two real shared slots are in use on different silos. B's second session has
        // a cold catalog. A loses its grant while that authorized discovery is in flight.
        var coldB = Open(right, routeB);
        Assert.NotEqual(b.Handle.Id, coldB.Handle.Id);
        var enterA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enterB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenA = CancellationToken.None;
        var tokenB = CancellationToken.None;
        WorkloadSessionTarget? coldTarget = null;
        var revoked = policy with { Revision = 2, Grants = policy.Grants.RemoveAt(0) };
        var pendingA = a.Run(Call, async (target, token) =>
        {
            tokenA = token;
            enterA.TrySetResult();
            await release.Task;
            return new(target, new byte[] { 10, 7 });
        });
        Task<WorkloadResult>? pendingB = null;
        try
        {
            await AssertEnteredAsync(enterA, pendingA);
            pendingB = coldB.Run(Discover, async (target, token) =>
            {
                coldTarget = target;
                tokenB = token;
                enterB.TrySetResult();
                await release.Task;
                return new(target, new byte[] { 21, 1 });
            });
            await AssertEnteredAsync(enterB, pendingB);
            AssertWithheld(Overloaded, await c.Run(Call, Unexpected));

            Assert.True(left.Local.Install(revoked));
            Assert.True(right.Local.Install(revoked));
            Assert.True(tokenA.IsCancellationRequested);
            Assert.False(tokenB.IsCancellationRequested);
            AssertWithheld(Denied, await a.Run(ReadEvent, Unexpected));
            AssertWithheld(Denied, await sibling.Run(Discover, Unexpected));
            AssertWithheld(Overloaded, await c.Run(Call, Unexpected));
            AssertSessionPayload(await staff.Run(Call, (_, _) => ReplyTo(targetStaff, 40, 8)), 40, 8);
            Assert.False(pendingA.IsCompleted);
            Assert.False(pendingB.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await pendingA.WaitAsync(Watchdog);
            if (pendingB is not null) await pendingB.WaitAsync(Watchdog);
        }

        AssertWithheld(Denied, await pendingA);
        AssertSessionPayload(await pendingB!, 21, 1);
        Assert.NotNull(coldTarget);
        var targetColdB = coldTarget!;
        Assert.Equal(coldB.Handle.Id, targetColdB.SessionId);
        Assert.Equal(policy.Index()![routeB], targetColdB.Partition);
        // The old discovery was deliverable to the unchanged recipient. It must
        // not fill the cache for the new policy revision.
        AssertSessionPayload(await coldB.Run(Discover, (_, _) => ReplyTo(targetColdB, 21, 2)), 21, 2);
        AssertSessionPayload(await coldB.Run(Discover, Unexpected), 21, 2);
        AssertWithheld(Denied, await a.Run(Discover, Unexpected));
        AssertWithheld(Denied, await a.Run(Notify, Unexpected));
        AssertSessionPayload(await b.Run(Discover, (_, _) => ReplyTo(targetB, 20, 9)), 20, 9);
        AssertSessionPayload(await b.Run(Call, (_, _) => ReplyTo(targetB, 20, 8)), 20, 8);
        AssertSessionPayload(await b.Run(ReadEvent, Unexpected), 20, 4);
        AssertSessionPayload(await b.Run(ReadEvent, Unexpected), 20, 5);
        AssertWithheld(Denied, await b.Run(ReadEvent, Unexpected));
        AssertSessionPayload(await c.Run(ReadEvent, Unexpected), 30, 4);
        AssertSessionPayload(await staff.Run(ReadEvent, Unexpected), 40, 4);

        // Rotate a different public workload, including its independently resolved route.
        var registrationC = policy.Registrations.Single(registration => registration.Workload == routeC.Caller.Workload);
        var generation = registrationC.CredentialGeneration + 1;
        var newRouteC = routeC with { Caller = routeC.Caller with { CredentialGeneration = generation } };
        var newGrantC = grantC with
        {
            Route = newRouteC, Generation = grantC.Generation + 1,
            Binding = Guid.NewGuid(), UpstreamPrincipal = Guid.NewGuid()
        };
        var rotated = revoked with
        {
            Revision = 3,
            Registrations = revoked.Registrations.Replace(registrationC,
                registrationC with { CredentialGeneration = generation }),
            Grants = revoked.Grants.Replace(grantC, newGrantC)
        };
        AssertSessionPayload(await b.Run(Notify, (_, _) => ReplyTo(targetB, 20, 7)));
        AssertSessionPayload(await staff.Run(Notify, (_, _) => ReplyTo(targetStaff, 40, 7)));
        AssertSessionPayload(await c.Run(Notify, (_, _) => ReplyTo(targetC, 30, 7)));
        var enterC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenC = CancellationToken.None;
        var pendingC = c.Run(Call, async (target, token) =>
        {
            tokenC = token;
            enterC.TrySetResult();
            await releaseC.Task;
            return new(target, new byte[] { 30, 8 });
        });
        try
        {
            await AssertEnteredAsync(enterC, pendingC);
            Assert.True(left.Local.Install(rotated));
            Assert.True(right.Local.Install(rotated));
            Assert.True(tokenC.IsCancellationRequested);
            Assert.False(pendingC.IsCompleted);
            AssertWithheld(Denied, await c.Run(ReadEvent, Unexpected));
            AssertWithheld(Denied, await c.Run(Discover, Unexpected));
            AssertSessionPayload(await b.Run(Call, (_, _) => ReplyTo(targetB, 20, 8)), 20, 8);
            AssertSessionPayload(await staff.Run(Call, (_, _) => ReplyTo(targetStaff, 40, 8)), 40, 8);
        }
        finally
        {
            releaseC.TrySetResult();
            await pendingC.WaitAsync(Watchdog);
        }
        AssertWithheld(Denied, await pendingC);
        AssertSessionPayload(await b.Run(ReadEvent, Unexpected), 20, 7);
        AssertSessionPayload(await staff.Run(ReadEvent, Unexpected), 40, 7);
        AssertSessionPayload(await b.Run(Discover, (_, _) => ReplyTo(targetB, 20, 10)), 20, 10);
        AssertSessionPayload(await staff.Run(Discover, (_, _) => ReplyTo(targetStaff, 40, 10)), 40, 10);

        var replacementC = Open(right, newRouteC);
        Assert.NotEqual(c.Handle.Id, replacementC.Handle.Id);
        AssertWithheld(Denied, await replacementC.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await replacementC.Run(Notify, Unexpected));
        AssertSessionPayload(await replacementC.Run(Subscribe, (target, _) => ReplyTo(target, 31, 3)), 31, 3);
        AssertWithheld(Denied, await c.Run(Notify, Unexpected));
        AssertWithheld(Denied, await right.Admission.RunSessionAsync(c.Handle, newRouteC, Notify, 1, 8, Unexpected));
        AssertWithheld(Denied, await replacementC.Run(Notify, (_, _) => WrongRecipient(targetC)));
        AssertWithheld(Denied, await replacementC.Run(ReadEvent, Unexpected));
        AssertSessionPayload(await replacementC.Run(Discover, (target, _) => ReplyTo(target, 31, 1)), 31, 1);
        AssertSessionPayload(await replacementC.Run(Notify, (target, _) => ReplyTo(target, 31, 4)));
        AssertSessionPayload(await replacementC.Run(ReadEvent, Unexpected), 31, 4);

        // Unknown policy closes the local sessions. The identical snapshot at the
        // old watermark may not restore authority, and refreshing it cannot revive handles.
        AssertSessionPayload(await b.Run(Notify, (_, _) => ReplyTo(targetB, 20, 11)));
        left.Local.Invalidate();
        var invalid = await b.Run(Discover, Unexpected);
        Assert.Contains(invalid.Decision, new[] { Denied, Unavailable });
        Assert.True(invalid.Response.IsEmpty);
        Assert.False(left.Local.Install(rotated));
        invalid = await b.Run(ReadEvent, Unexpected);
        Assert.Contains(invalid.Decision, new[] { Denied, Unavailable });
        Assert.True(invalid.Response.IsEmpty);
        var recovered = rotated with { Revision = 4 };
        Assert.True(left.Local.Install(recovered));
        AssertWithheld(Denied, await b.Run(Discover, Unexpected));
        AssertWithheld(Denied, await b.Run(ReadEvent, Unexpected));
        var freshB = Open(left, routeB);
        AssertWithheld(Denied, await freshB.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await freshB.Run(Notify, Unexpected));
        AssertSessionPayload(await freshB.Run(Discover, (target, _) => ReplyTo(target, 22, 1)), 22, 1);

        // Reapproval restores the exact old grant, but only a fresh connection can use it.
        Assert.True(left.Local.Install(recovered with { Revision = 5, Grants = recovered.Grants.Add(grantA) }));
        AssertWithheld(Denied, await a.Run(Call, Unexpected));
        AssertWithheld(Denied, await a.Run(ReadEvent, Unexpected));
        var freshA = Open(left, routeA);
        AssertWithheld(Denied, await freshA.Run(ReadEvent, Unexpected));
        AssertWithheld(Denied, await freshA.Run(Notify, Unexpected));
        AssertSessionPayload(await freshA.Run(Discover, (target, _) => ReplyTo(target, 11, 1)), 11, 1);
        AssertSessionPayload(await freshA.Run(Subscribe, (target, _) => ReplyTo(target, 11, 3)), 11, 3);
        AssertWithheld(Denied, await freshA.Run(ReadEvent, Unexpected));
        Assert.Equal(0, Volatile.Read(ref unexpectedCalls));
        Assert.Equal(3, Volatile.Read(ref wrongRecipientCalls));

        async Task<WorkloadSessionTarget> Establish(SessionConnection connection, byte marker)
        {
            WorkloadSessionTarget? address = null;
            var catalog = new byte[] { marker, 1 };
            var discovery = await connection.Run(Discover, (target, _) =>
            {
                address = target;
                return ReplyTo(target, catalog);
            });
            Assert.NotNull(address);
            var original = address!;
            Assert.Equal(connection.Handle.Id, original.SessionId);
            Assert.Equal(policy.Index()![connection.Route], original.Partition);
            catalog[0] = 0;
            AssertSessionPayload(discovery, marker, 1);
            var hit = await connection.Run(Discover, Unexpected);
            AssertSessionPayload(hit, marker, 1);
            Assert.False(discovery.Response.Equals(hit.Response));

            var reply = new byte[] { marker, 2 };
            var call = await connection.Run(Call, (_, _) => ReplyTo(original, reply));
            reply[0] = 0;
            AssertSessionPayload(call, marker, 2);
            AssertSessionPayload(await connection.Run(Subscribe, (_, _) => ReplyTo(original, marker, 3)), marker, 3);
            var notification = new byte[] { marker, 4 };
            AssertSessionPayload(await connection.Run(Notify, (_, _) => ReplyTo(original, notification)));
            notification[0] = 0;
            return original;
        }

        Task<WorkloadSessionResponse> Unexpected(WorkloadSessionTarget recipient, CancellationToken _)
        {
            Interlocked.Increment(ref unexpectedCalls);
            return ReplyTo(recipient, 0);
        }

        Task<WorkloadSessionResponse> WrongRecipient(WorkloadSessionTarget recipient)
        {
            Interlocked.Increment(ref wrongRecipientCalls);
            return ReplyTo(recipient, 0);
        }
    }

    [CapacityPostgresFact]
    public async Task Session_cache_and_subscription_require_confirmed_shared_capacity()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var policy = CreatePolicy();
        var publicPool = new CapacityPool(policy.Organization.Value, WorkloadTraffic.CustomerFacing);
        await db.ProvisionAsync(publicPool, LocalBudget with { Total = new WorkloadLimit(2, 3, 100) },
            windowMs: 300_000, leaseMs: 120_000);
        // Two uncertain finishes below leave their central slots charged. A third
        // still lets us observe the original live session after storage returns.
        await ProvisionAsync(db, policy, WorkloadTraffic.Internal, 3);
        await using var cluster = BuildCluster(db);
        await cluster.DeployAsync();
        var factories = GetFactories(cluster, db);
        var left = CreateGateway(policy, factories[0], sessionLimits: SessionLimits);
        var right = CreateGateway(policy, factories[1], sessionLimits: SessionLimits);
        var customer = Open(left, policy.Grants[0].Route);
        var otherCustomer = Open(right, policy.Grants[1].Route);
        var staff = Open(left, policy.Grants[2].Route);
        var unexpectedCalls = 0;
        var lostFinishes = 0;
        var offline = false;

        try
        {
            AssertSessionPayload(await customer.Run(Discover, (target, _) => ReplyTo(target, 10, 1)), 10, 1);
            await TakeOffline();
            AssertWithheld(Unavailable, await customer.Run(Discover, Unexpected));
            await Restore();
            AssertSessionPayload(await customer.Run(Discover, Unexpected), 10, 1);
            AssertSessionPayload(await otherCustomer.Run(Call, (target, _) => ReplyTo(target, 20, 2)), 20, 2);
            // The catalog hit and the call on the other silo both consumed the
            // same shared window. No local cache shortcut may grant a fourth operation.
            AssertWithheld(Overloaded, await customer.Run(Discover, Unexpected));

            AssertWithheld(Indeterminate, await staff.Run(Discover, LoseFinish));
            await Restore();
            AssertSessionPayload(await staff.Run(Discover, (target, _) => ReplyTo(target, 40, 1)), 40, 1);
            AssertSessionPayload(await staff.Run(Discover, Unexpected), 40, 1);

            WorkloadSessionTarget? attempted = null;
            AssertWithheld(Indeterminate, await staff.Run(Subscribe, (recipient, token) =>
            {
                attempted = recipient;
                return LoseFinish(recipient, token);
            }));
            await Restore();
            AssertWithheld(Denied, await staff.Run(Notify, Unexpected));
            AssertWithheld(Denied, await staff.Run(ReadEvent, Unexpected));
            // A lost confirmation cannot tell us whether the source is already
            // sending events. The same recipient cannot safely subscribe twice.
            AssertWithheld(Denied, await staff.Run(Subscribe, Unexpected));
            Assert.True(left.Local.CloseSession(staff.Handle));
            staff = Open(left, staff.Route);
            AssertSessionPayload(await staff.Run(Subscribe, (target, _) => ReplyTo(target, 40, 3)), 40, 3);
            Assert.NotNull(attempted);
            AssertWithheld(Denied, await staff.Run(Notify, (_, _) => ReplyTo(attempted!, 40, 0)));
            AssertWithheld(Denied, await staff.Run(ReadEvent, Unexpected));
            AssertSessionPayload(await staff.Run(Notify, (target, _) => ReplyTo(target, 40, 4)));
            AssertSessionPayload(await staff.Run(ReadEvent, Unexpected), 40, 4);
        }
        finally
        {
            if (offline) await Restore();
        }

        Assert.Equal(2, Volatile.Read(ref lostFinishes));
        Assert.Equal(0, Volatile.Read(ref unexpectedCalls));

        Task<WorkloadSessionResponse> Unexpected(WorkloadSessionTarget recipient, CancellationToken _)
        {
            Interlocked.Increment(ref unexpectedCalls);
            return ReplyTo(recipient, 0);
        }

        async Task<WorkloadSessionResponse> LoseFinish(WorkloadSessionTarget recipient, CancellationToken _)
        {
            await TakeOffline();
            Interlocked.Increment(ref lostFinishes);
            return new(recipient, new byte[] { 40, 0 });
        }

        async Task TakeOffline()
        {
            // CapacityDatabase always creates a fresh disposable test database.
            await db.ExecuteAsync("ALTER SCHEMA workload_capacity RENAME TO offline_capacity");
            offline = true;
        }

        async Task Restore()
        {
            await db.ExecuteAsync("ALTER SCHEMA offline_capacity RENAME TO workload_capacity");
            offline = false;
        }
    }

    private sealed record SessionConnection(Gateway Gateway, WorkloadSession Handle, WorkloadRoute Route)
    {
        public Task<WorkloadResult> Run(WorkloadSessionOperation operation,
            Func<WorkloadSessionTarget, CancellationToken, Task<WorkloadSessionResponse>> dispatch, int responseLimit = 8) =>
            Gateway.Admission.RunSessionAsync(Handle, Route, operation, 1, responseLimit, dispatch);
    }

    private static SessionConnection Open(Gateway gateway, WorkloadRoute route)
    {
        Assert.Equal(Admitted, gateway.Local.OpenSession(route, out var session));
        Assert.NotNull(session);
        return new(gateway, session!, route);
    }

    private static Task<WorkloadSessionResponse> ReplyTo(WorkloadSessionTarget recipient, params byte[] payload) =>
        Task.FromResult(new WorkloadSessionResponse(recipient, payload));

    private static void AssertSessionPayload(WorkloadResult result, params byte[] payload)
    {
        Assert.Equal(Admitted, result.Decision);
        Assert.Equal(payload, result.Response.ToArray());
    }
}
