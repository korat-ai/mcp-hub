using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ToolObservationReservationInterruptedChange() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var scope = card.Scope;
            var observer = card.Observer;
            var definitions = ObserveDefinitions(EmployeeListDefinition);
            var initial = await ReadToolObservationCompletionAsync(db, scope);
            Assert.NotNull(initial.StreamId);
            Assert.True(scope.Confirms(initial.Revision));

            // A change on the same continuous stream normally allows the next
            // discovery to inherit an unchanged definition's generation.
            var change = await observer.ChangedAsync(scope, initial.Revision);
            Assert.Equal(MemberToolStatus.Unavailable, change.Status);
            Assert.NotEqual(Guid.Empty, change.Revision);
            Assert.Equal(change.Revision, (await ReadToolObservationCompletionAsync(db, scope)).Revision);
            var refresh = await observer.RefreshAsync(scope, change.Revision, default);
            Assert.Equal(MemberToolStatus.Pending, refresh.Status);
            Assert.True((await ReadToolObservationCompletionAsync(db, scope)).CanCompare);
            var before = await AssertToolObservationCompletionAsync(db, observer, scope, refresh.Revision, definitions);
            Assert.Equal(initial.SnapshotId, before.SnapshotId);
            Assert.True(scope.Confirms(before.Revision));
            await SeedUnfinishedReadHeadAsync(db, scope);

            var interrupted = await observer.ChangedAsync(scope, before.Revision);
            Assert.Equal(MemberToolStatus.Unavailable, interrupted.Status);
            Assert.Equal(Guid.Empty, interrupted.Revision);
            var retired = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal("unavailable", retired.Status);
            Assert.False(retired.CanCompare);
            Assert.NotEqual(before.Revision, retired.Revision);
            AssertToolObservationReviewAgeSlots(before, retired);
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(scope, default)).Status);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == scope.Pin.ActivationId));
        });

    [Fact]
    public Task ToolObservationReservationInterruptedBegin() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var scope = card.Scope;
            var observer = card.Observer;
            var definitions = ObserveDefinitions(EmployeeListDefinition);
            var initial = await ReadToolObservationCompletionAsync(db, scope);
            Assert.NotNull(initial.StreamId);
            Assert.True(scope.Confirms(initial.Revision));

            var repeat = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, repeat.Status);
            Assert.True((await ReadToolObservationCompletionAsync(db, scope)).CanCompare);
            var before = await AssertToolObservationCompletionAsync(db, observer, scope, repeat.Revision, definitions);
            Assert.Equal(initial.SnapshotId, before.SnapshotId);
            Assert.True(scope.Confirms(before.Revision));
            var previousGeneration = Assert.IsType<Guid>(
                MemberToolSnapshot.Decode(before.Snapshot!).GenerationOf("synthetic_private_definition"));
            Assert.Equal(previousGeneration,
                MemberToolSnapshot.Decode(initial.Snapshot!).GenerationOf("synthetic_private_definition"));
            await SeedUnfinishedReadHeadAsync(db, scope);

            var restarted = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, restarted.Status);
            var pending = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal(restarted.Revision, pending.Revision);
            Assert.False(pending.CanCompare);
            AssertToolObservationReviewAgeSlots(before, pending);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == scope.Pin.ActivationId));

            var accepted = await AssertToolObservationCompletionAsync(db, observer, scope, restarted.Revision, definitions);
            Assert.NotEqual(before.SnapshotId, accepted.SnapshotId);
            Assert.Equal(before.SnapshotId, accepted.PreviousId);
            Assert.False(accepted.CanCompare);
            var current = await observer.ReadAsync(scope, default);
            Assert.Equal(MemberToolStatus.Current, current.Status);
            Assert.Equal(accepted.SnapshotId, current.SnapshotId);
            Assert.True(scope.Confirms(current.Revision));
            var generation = Assert.IsType<Guid>(current.Snapshot!.GenerationOf("synthetic_private_definition"));
            Assert.NotEqual(previousGeneration, generation);
        });

    private static async Task SeedUnfinishedReadHeadAsync(KoratDbContext db, MemberToolScope scope)
    {
        Assert.False(await db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == scope.Pin.ActivationId));
        // Model the durable ticket left between the two reservation steps.
        var head = new MemberToolReadHead
        {
            ActivationId = scope.Pin.ActivationId,
            GrantId = scope.Pin.GrantId,
            Revision = Guid.NewGuid()
        };
        db.Add(head);
        Assert.Equal(1, await db.SaveChangesAsync());
        var stored = await db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync(h => h.ActivationId == head.ActivationId);
        Assert.Equal((head.GrantId, head.Revision), (stored.GrantId, stored.Revision));
    }
}
