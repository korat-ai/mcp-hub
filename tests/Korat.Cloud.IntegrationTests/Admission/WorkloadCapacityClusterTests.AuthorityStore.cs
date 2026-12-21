using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed partial class WorkloadCapacityClusterTests
{
    [CapacityPostgresFact]
    public async Task Authority_writers_cas_the_whole_snapshot_including_concurrent_bootstrap()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var writer = new PostgresWorkloadAuthority(db.Factory);
        var peer = new PostgresWorkloadAuthority(db.Factory);
        var policy = CreatePolicy() with { Revision = 5 };
        var first = AuthorityPartition(policy, 0);
        var second = AuthorityPartition(policy, 1);
        Assert.False(await peer.IsCurrentAsync(first, default));
        Assert.False(await writer.PublishAsync(policy, 1));
        var bootstrap = await Task.WhenAll(writer.PublishAsync(policy, 0), peer.PublishAsync(policy, 0));
        Assert.Single(bootstrap, won => won);
        Assert.False(await writer.PublishAsync(policy, 5));

        var a = policy with { Revision = 11, Grants = policy.Grants.RemoveAt(0) };
        var b = policy with { Revision = 11, Grants = policy.Grants.RemoveAt(1) };
        var winners = await Task.WhenAll(writer.PublishAsync(a, 5), peer.PublishAsync(b, 5));
        Assert.Single(winners, won => won);
        Assert.Equal(winners[1], await peer.IsCurrentAsync(first, default));
        Assert.Equal(winners[0], await writer.IsCurrentAsync(second, default));
        Assert.True(await peer.IsCurrentAsync(AuthorityPartition(policy, 3), default));
        Assert.False(await peer.IsCurrentAsync(AuthorityPartition(policy, 3) with { PolicyRevision = 12 }, default));
        Assert.False(await writer.PublishAsync(policy with { Revision = 17, Grants = policy.Grants.Add(policy.Grants[0]) }, 11));
        Assert.True(await writer.PublishAsync((winners[0] ? a : b) with { Revision = 17 }, 11));
    }

    [CapacityPostgresFact]
    public async Task Authority_keeps_generation_history_across_removal_rotation_and_new_store_instances()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var store = new PostgresWorkloadAuthority(db.Factory);
        var first = CreatePolicy();
        var original = AuthorityPartition(first, 0);
        var unaffected = AuthorityPartition(first, 1);
        Assert.True(await store.PublishAsync(first, 0));

        // Keep the registration initially, then retire it too. Persistent watermarks protect
        // registrations without grants and grants absent from intervening snapshots.
        var revoked = first with { Revision = 5, Grants = first.Grants.RemoveAt(0) };
        Assert.True(await store.PublishAsync(revoked, 1));
        var removed = revoked with { Revision = 12, Registrations = revoked.Registrations.RemoveAt(0) };
        Assert.True(await store.PublishAsync(removed, 5));
        var restarted = new PostgresWorkloadAuthority(db.Factory);
        Assert.False(await restarted.IsCurrentAsync(original, default));
        Assert.True(await restarted.IsCurrentAsync(unaffected, default));
        Assert.False(await restarted.PublishAsync(revoked with { Revision = 17 }, 12));

        var rotated = original.Registration with { CredentialGeneration = 3, Owner = UserId.New() };
        var route = original.Grant.Route with
        {
            Caller = original.Grant.Route.Caller with { CredentialGeneration = rotated.CredentialGeneration }
        };
        var grant = original.Grant with { Route = route, Binding = Guid.NewGuid() };
        var proposed = first with
        {
            Revision = 17, Registrations = first.Registrations.SetItem(0, rotated), Grants = first.Grants.SetItem(0, grant)
        };
        Assert.False(await restarted.PublishAsync(proposed, 12));
        var renewed = proposed with { Grants = proposed.Grants.SetItem(0, grant with { Generation = 4 }) };
        Assert.True(await restarted.PublishAsync(renewed, 12));
        Assert.False(await store.IsCurrentAsync(original, default));
        Assert.True(await store.IsCurrentAsync(AuthorityPartition(renewed, 0), default));

        // A newer revision by itself cannot legitimize an in-place reassignment or a rollback.
        var rebound = renewed.Grants[0] with { UpstreamPrincipal = Guid.NewGuid() };
        Assert.False(await store.PublishAsync(renewed with { Revision = 20, Grants = renewed.Grants.SetItem(0, rebound) }, 17));
        Assert.False(await store.PublishAsync(first with { Revision = 20 }, 17));
        var changed = renewed with { Revision = 20, Grants = renewed.Grants.SetItem(0, rebound with { Generation = 5 }) };
        Assert.True(await store.PublishAsync(changed, 17));
        Assert.False(await store.IsCurrentAsync(AuthorityPartition(renewed, 0), default));
        Assert.True(await store.IsCurrentAsync(AuthorityPartition(changed, 0), default));
        Assert.True(await store.IsCurrentAsync(unaffected, default));
    }

    [CapacityPostgresFact]
    public async Task Authority_checks_exact_identity_and_isolates_identical_ids_across_organizations()
    {
        await using var db = await CapacityDatabase.CreateAsync();
        var store = new PostgresWorkloadAuthority(db.Factory);
        var policy = CreatePolicy();
        var org = OrganizationId.New();
        var sibling = policy with
        {
            Organization = org,
            Registrations = [.. policy.Registrations.Select(r => r with { Organization = org })],
            Grants = [.. policy.Grants.Select(g => g with
            {
                Route = g.Route with { Caller = g.Route.Caller with { Organization = org } }
            })]
        };
        Assert.True(await store.PublishAsync(policy, 0));
        Assert.True(await store.PublishAsync(sibling, 0));
        var p = AuthorityPartition(policy, 0);
        var grant = p.Grant;
        var route = grant.Route;
        var caller = route.Caller;
        WorkloadPartition[] mismatches =
        [
            p with { Registration = policy.Registrations[1] },
            p with { Registration = p.Registration with { Owner = UserId.New() } },
            p with { Grant = grant with { UpstreamPrincipal = Guid.NewGuid() } },
            p with { Grant = grant with { Route = route with { Service = McpServerId.New() } } },
            p with { Grant = grant with { Route = route with { ServiceRevision = 2 } } },
            p with { Grant = grant with { Route = route with { Caller = caller with { Consumer = ConsumerId.New() } } } },
            p with { Grant = grant with { Route = route with { Caller = caller with { Customer = Guid.NewGuid() } } } },
            p with { Grant = grant with { Route = route with { Caller = caller with { DelegatedUser = UserId.New() } } } },
            p with { Grant = sibling.Grants[0] }
        ];
        foreach (var mismatch in mismatches)
            Assert.False(await store.IsCurrentAsync(mismatch, default));

        Assert.False(await store.PublishAsync(policy with
        {
            Revision = 2, Registrations = policy.Registrations.SetItem(0, p.Registration with { Owner = UserId.New() }),
            Grants = policy.Grants.RemoveAt(0)
        }, 1));
        Assert.True(await store.IsCurrentAsync(p, default));
        Assert.True(await store.PublishAsync(policy with { Revision = 2, Grants = [] }, 1));
        Assert.False(await store.IsCurrentAsync(p, default));
        var siblingPartition = AuthorityPartition(sibling, 0);
        Assert.True(await store.IsCurrentAsync(siblingPartition, default));

        // A grant alone is insufficient if registration storage diverges or disappears.
        var key = ("id", (object)p.Registration.Workload.ToString("D"));
        var tenant = ("org", (object)org.Value);
        await db.ExecuteAsync("""
            UPDATE workload_authority.entries SET identity = '{}'::jsonb
            WHERE organization = @org AND kind = 'registration' AND id = @id
            """, tenant, key);
        Assert.False(await store.IsCurrentAsync(siblingPartition, default));
        await db.ExecuteAsync("""
            DELETE FROM workload_authority.entries WHERE organization = @org AND kind = 'registration' AND id = @id
            """, tenant, key);
        Assert.False(await store.IsCurrentAsync(siblingPartition, default));
        Assert.True(await store.IsCurrentAsync(AuthorityPartition(sibling, 1), default));
    }

    private static WorkloadPartition AuthorityPartition(WorkloadPolicy policy, int index) =>
        policy.Index()![policy.Grants[index].Route];
}
