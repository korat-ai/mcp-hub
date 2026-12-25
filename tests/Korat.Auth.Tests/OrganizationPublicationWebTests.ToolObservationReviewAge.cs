using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ToolObservationReviewAgeRepeatDoesNotExtendTheInstanceAndExpiryStartsFresh() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var captured = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt);
            var original = MemberToolSnapshot.Decode(before.Snapshot!);
            card.Clock.Now = captured.AddSeconds(59);
            Assert.Equal(before.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
            var repeat = await card.Observer.BeginAsync(card.Scope, default);
            var repeated = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                repeat.Revision, ObserveDefinitions(EmployeeListDefinition));
            Assert.Equal(before.SnapshotId, repeated.SnapshotId);
            Assert.Equal(captured, repeated.SnapshotCapturedAt);
            Assert.True(repeated.LastCompletedAt > before.LastCompletedAt);

            card.Clock.Now = captured.AddSeconds(60);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            var expired = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal(before.SnapshotId, expired.SnapshotId);
            Assert.Equal(captured, expired.SnapshotCapturedAt);
            var fresh = await card.Observer.BeginAsync(card.Scope, default);
            Assert.False((await ReadToolObservationCompletionAsync(card.Db, card.Scope)).CanCompare);
            var accepted = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                fresh.Revision, ObserveDefinitions(EmployeeListDefinition));
            Assert.NotEqual(before.SnapshotId, accepted.SnapshotId);
            Assert.True(accepted.SnapshotCapturedAt > captured);
            Assert.Equal(accepted.LastCompletedAt, accepted.SnapshotCapturedAt);
            Assert.Null(accepted.PreviousId);
            Assert.Null(accepted.Previous);
            Assert.Null(accepted.PreviousCapturedAt);
            Assert.NotEqual(original.GenerationOf("synthetic_private_definition"),
                MemberToolSnapshot.Decode(accepted.Snapshot!).GenerationOf("synthetic_private_definition"));
            Assert.Equal(accepted.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
        }, reviewSeconds: 60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToolObservationReviewAgeCrossingBetweenBeginAndCompleteDropsInheritance(bool empty) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var captured = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt);
            card.Clock.Now = captured.AddSeconds(59);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            Assert.True((await ReadToolObservationCompletionAsync(card.Db, card.Scope)).CanCompare);
            card.Clock.Now = captured.AddSeconds(60);
            var accepted = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                pending.Revision, ObserveDefinitions(empty ? "[]" : EmployeeListDefinition));
            Assert.NotEqual(before.SnapshotId, accepted.SnapshotId);
            Assert.Equal(accepted.LastCompletedAt, accepted.SnapshotCapturedAt);
            Assert.True(accepted.SnapshotCapturedAt > captured);
            Assert.Null(accepted.PreviousId);
            Assert.Null(accepted.PreviousCapturedAt);
            var current = await card.Observer.ReadAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Current, current.Status);
            Assert.Equal(empty ? 0 : 1, current.Snapshot!.Count);
            if (!empty)
                Assert.NotEqual(MemberToolSnapshot.Decode(before.Snapshot!).GenerationOf("synthetic_private_definition"),
                    current.Snapshot.GenerationOf("synthetic_private_definition"));
        }, initial: empty ? "[]" : EmployeeListDefinition, reviewSeconds: 60);

    [Fact]
    public Task ToolObservationReviewAgeFailedAndSupersededAttemptsKeepBothSlots() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.NotNull(before.PreviousId);
            card.Clock.Now = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt).AddSeconds(60);
            var stale = await card.Observer.BeginAsync(card.Scope, default);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.NotEqual(stale.Revision, pending.Revision);
            var definitions = ObserveDefinitions(EmployeeListDefinition);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await card.Observer.CompleteAsync(card.Scope, stale.Revision, definitions, default)).Status);
            await card.Observer.FailAsync(card.Scope, stale.Revision, default);
            var untouched = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal(pending.Revision, untouched.Revision);
            Assert.Equal("pending", untouched.Status);
            AssertToolObservationReviewAgeSlots(before, untouched);
            await card.Observer.FailAsync(card.Scope, pending.Revision, default);
            var failed = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal("unavailable", failed.Status);
            AssertToolObservationReviewAgeSlots(before, failed);
        }, latest: """[{"name":"synthetic_private_definition","title":"changed"}]""", reviewSeconds: 60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToolObservationReviewAgeDeniedCompletionPreservesRetainedEvidence(bool withdrawn) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            card.Clock.Now = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt).AddSeconds(60);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            var scope = card.Scope;
            if (withdrawn) await card.Withdraw();
            else scope = scope with { ObserverId = Guid.NewGuid() };
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.CompleteAsync(scope, pending.Revision,
                ObserveDefinitions(EmployeeListDefinition), default)).Status);
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
        }, reviewSeconds: 60);

    [Fact]
    public Task ToolObservationReviewAgeCrossingDuringAcceptanceReplaysWithoutInheritance() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var captured = Assert.IsType<DateTimeOffset>(before.SnapshotCapturedAt);
            card.Clock.Now = captured.AddSeconds(59);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.True((await ReadToolObservationCompletionAsync(card.Db, card.Scope)).CanCompare);
            // Synthetic acceptance gate in this test's private database. The trigger
            // runs after the normal capture triggers. Both sides use the same
            // relation OID as their database-local lock key.
            await card.Db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION pause_review_age_acceptance() RETURNS trigger LANGUAGE plpgsql AS $pause$
                BEGIN
                    IF OLD."Status" = 'pending' AND NEW."Status" = 'current' THEN
                        PERFORM pg_advisory_xact_lock(TG_RELID::bigint);
                    END IF;
                    RETURN NEW;
                END
                $pause$;
                CREATE TRIGGER zz_pause_review_age_acceptance BEFORE UPDATE ON "MemberToolObservations"
                    FOR EACH ROW EXECUTE FUNCTION pause_review_age_acceptance();
                """);
            Task<MemberToolReading>? completing = null;
            try
            {
                await using (var blocker = await card.Db.Database.BeginTransactionAsync())
                {
                    await card.Db.Database.ExecuteSqlRawAsync("""
                        SELECT pg_advisory_xact_lock('"MemberToolObservations"'::regclass::oid::bigint)
                        """);
                    completing = card.Observer.CompleteAsync(card.Scope, pending.Revision,
                        ObserveDefinitions(EmployeeListDefinition), default);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    while (!await card.Db.Database.SqlQueryRaw<bool>("""
                        SELECT EXISTS(SELECT 1 FROM pg_locks
                            WHERE locktype = 'advisory' AND NOT granted
                              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                              AND classid = 0 AND objid = '"MemberToolObservations"'::regclass::oid
                              AND objsubid = 1) AS "Value"
                        """).SingleAsync(timeout.Token))
                    {
                        Assert.False(completing.IsCompleted);
                        await Task.Delay(10, timeout.Token);
                    }
                    card.Clock.Now = captured.AddSeconds(60);
                    await blocker.CommitAsync();
                }
                var accepted = await completing;
                Assert.Equal(MemberToolStatus.Current, accepted.Status);
                var stored = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                Assert.NotEqual(before.SnapshotId, stored.SnapshotId);
                Assert.True(stored.SnapshotCapturedAt > captured);
                Assert.Equal(stored.LastCompletedAt, stored.SnapshotCapturedAt);
                Assert.Null(stored.PreviousId);
                Assert.Null(stored.PreviousCapturedAt);
                Assert.NotEqual(MemberToolSnapshot.Decode(before.Snapshot!).GenerationOf("synthetic_private_definition"),
                    accepted.Snapshot!.GenerationOf("synthetic_private_definition"));
                Assert.Equal(stored.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
            }
            finally
            {
                if (completing is not null) await completing;
                await card.Db.Database.ExecuteSqlRawAsync("""
                    DROP TRIGGER zz_pause_review_age_acceptance ON "MemberToolObservations";
                    DROP FUNCTION pause_review_age_acceptance();
                    """);
            }
        }, reviewSeconds: 60);

    [Fact]
    public Task ToolObservationReviewAgeUnknownCaptureRequiresACompleteFreshInstance() =>
        WithEmployeeListStatusAsync(async card =>
        {
            // A restored/replaced ID without an accepted pending->current transition
            // cannot acquire a capture date from the ordinary database triggers.
            var restoredId = Guid.NewGuid();
            await card.Db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberToolObservations" SET "SnapshotId" = {restoredId}
                WHERE "ActivationId" = {card.Scope.Pin.ActivationId}
                """);
            var unknown = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Null(unknown.SnapshotCapturedAt);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.False((await ReadToolObservationCompletionAsync(card.Db, card.Scope)).CanCompare);
            var accepted = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                pending.Revision, ObserveDefinitions(EmployeeListDefinition));
            Assert.NotEqual(restoredId, accepted.SnapshotId);
            Assert.NotNull(accepted.SnapshotCapturedAt);
            Assert.Equal(accepted.LastCompletedAt, accepted.SnapshotCapturedAt);
            Assert.Null(accepted.PreviousId);
            Assert.Null(accepted.PreviousCapturedAt);
            Assert.NotEqual(MemberToolSnapshot.Decode(unknown.Snapshot!).GenerationOf("synthetic_private_definition"),
                MemberToolSnapshot.Decode(accepted.Snapshot!).GenerationOf("synthetic_private_definition"));
        }, reviewSeconds: 60);

    [Fact]
    public Task ToolObservationReviewAgeRepeatDropsExpiredPreviousWithoutRenewingCurrent() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.NotNull(before.PreviousId);
            var previousCaptured = Assert.IsType<DateTimeOffset>(before.PreviousCapturedAt);
            Assert.True(before.SnapshotCapturedAt > previousCaptured);
            card.Clock.Now = previousCaptured.AddSeconds(60);
            var read = await card.Observer.ReadAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Current, read.Status);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            var accepted = await AssertToolObservationCompletionAsync(card.Db, card.Observer, card.Scope,
                pending.Revision, ObserveDefinitions("""[{"name":"synthetic_private_definition","title":"changed"}]"""));
            Assert.Equal(before.SnapshotId, accepted.SnapshotId);
            Assert.Equal(before.SnapshotCapturedAt, accepted.SnapshotCapturedAt);
            Assert.Equal(before.Snapshot, accepted.Snapshot);
            Assert.Null(accepted.PreviousId);
            Assert.Null(accepted.Previous);
            Assert.Null(accepted.PreviousCapturedAt);
        }, latest: """[{"name":"synthetic_private_definition","title":"changed"}]""", reviewSeconds: 60);

    private static void AssertToolObservationReviewAgeSlots(MemberToolObservation expected, MemberToolObservation actual)
    {
        Assert.Equal(expected.SnapshotId, actual.SnapshotId);
        Assert.Equal(expected.Snapshot, actual.Snapshot);
        Assert.Equal(expected.SnapshotCapturedAt, actual.SnapshotCapturedAt);
        Assert.Equal(expected.PreviousId, actual.PreviousId);
        Assert.Equal(expected.Previous, actual.Previous);
        Assert.Equal(expected.PreviousCapturedAt, actual.PreviousCapturedAt);
        Assert.Equal(expected.LastCompletedAt, actual.LastCompletedAt);
    }
}
