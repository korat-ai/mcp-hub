using System.Runtime.CompilerServices;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    // Reuse the production read, grant check and PublishTools without the Orleans
    // admission loop. Only the session is registered during the first listing.
    internal static async Task<MemberToolWitness> InstallFirstActionsAsync(SpaceMcpAggregatorGrain grain,
        SpaceBackendSession backend, CancellationToken ct)
    {
        Assert.Same(backend, Backends(grain)[backend.SessionId]);
        Assert.Empty(BySlug(grain));
        Assert.Null(DispatchWitness(grain));
        await Refresh(grain, backend, ct);
        Assert.DoesNotContain(backend.SessionId, InstalledDirty(grain));
        Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
        var witness = Assert.IsType<MemberToolWitness>(DispatchWitness(grain));
        var key = InstalledKey(witness);
        Assert.Empty(BySlug(grain));
        Assert.Null(await grain.ReadMemberToolWitnessAsync(key, ct));
        var admission = new MemberActionAdmission(key.Pin, witness.Scope.Consumer, key.Handle, key.ReceiverId,
            key.SessionId, key.ConnectionId, MemberActionEnrollment.Restricted);
        var early = grain.BindMemberActionLive(admission);
        Assert.False(early.IsActive(admission));
        BySlug(grain).Add(backend.Slug, backend);
        Assert.False(early.IsActive(admission));
        Assert.Null(early.ReadLocal(key));
        Assert.True(grain.BindMemberActionLive(admission).IsActive(admission));
        Assert.Equal(witness.Stamp, await grain.ReadMemberToolWitnessAsync(key, ct));
        return witness;
    }

    internal static MemberToolWitnessKey InstalledKey(MemberToolWitness witness)
    {
        var scope = witness.Scope;
        var receiver = witness.Receiver!;
        return new(scope.Pin, scope.Consumer.Value, receiver.Handle, receiver.ReceiverId, scope.SessionId,
            witness.ConnectionId!, scope.ObserverId, witness.Revision, witness.SnapshotId, witness.Stamp.StreamId);
    }

    internal static async Task<MemberToolWitness?> RefreshInstalledAsync(SpaceMcpAggregatorGrain grain,
        SpaceBackendSession backend, CancellationToken ct)
    {
        // Consume the dirty bit like StartDirtyCatalogRefreshes, but await the
        // actual refresh to avoid polling or racing its database completion.
        InstalledDirty(grain).Remove(backend.SessionId);
        await Refresh(grain, backend, ct);
        return DispatchWitness(grain);
    }

    internal static void AssertInstalledNotification(SpaceMcpAggregatorGrain grain, SpaceBackendSession backend)
    {
        Assert.Contains(backend.SessionId, InstalledDirty(grain));
        Assert.Null(DispatchWitness(grain));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dirtyCatalogs")]
    private static extern ref HashSet<string> InstalledDirty(SpaceMcpAggregatorGrain grain);
}
