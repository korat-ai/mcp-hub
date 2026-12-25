using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceBudgetRejectsFirstCaptureAndFencesItsRetry() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var first = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Null(first.Previous);
            Assert.Equal(first.Snapshot!.LongLength, await AssertEmployeeBudgetAsync(card.Db, first.OrganizationId));
            await AssertEmployeeBudgetDecisionAsync(card.Db, first.ActivationId, first.Revision, "saved");
        }, maintenance: true, budget: true, beforeFirst: async (db, observer, scope, organization) =>
        {
            Assert.Equal(0, await AssertEmployeeBudgetAsync(db, organization));
            var input = ObserveDefinitions(EmployeeListDefinition);
            var exact = MemberToolSnapshot.Create(input, null).Encode().LongLength;
            await SetEmployeeBudgetAsync(db, organization, exact - 1);
            var reading = await observer.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, reading.Status);
            var denied = await observer.CompleteAsync(scope, reading.Revision, input, default, allowStreamRetry: true);
            Assert.Equal(MemberToolStatus.Unavailable, denied.Status);
            var stored = await ReadToolObservationCompletionAsync(db, scope);
            Assert.Equal("unavailable", stored.Status);
            Assert.False(stored.CanCompare);
            Assert.Null(stored.LastCompletedAt);
            Assert.Null(stored.SnapshotId);
            Assert.Null(stored.Snapshot);
            Assert.Null(stored.SnapshotCapturedAt);
            Assert.Null(stored.PreviousId);
            Assert.Null(stored.Previous);
            Assert.Null(stored.PreviousCapturedAt);
            await AssertEmployeeBudgetDecisionAsync(db, stored.ActivationId, reading.Revision, "full");
            Assert.Equal(0, await AssertEmployeeBudgetAsync(db, organization));

            // Freeing one byte cannot make a lost refusal into a successful retry.
            await SetEmployeeBudgetAsync(db, organization, exact);
            Assert.Equal(MemberToolStatus.Unavailable,
                (await observer.CompleteAsync(scope, reading.Revision, input, default)).Status);
            Assert.Equal(0, await AssertEmployeeBudgetAsync(db, organization));
            await AssertEmployeeBudgetDecisionAsync(db, stored.ActivationId, reading.Revision, "full");
            // The fixture now starts a genuinely new read at exactly the limit.
        });

    [Fact]
    public Task EmployeeMaintenanceBudgetChargesFinalPairAfterRotationAndExpiryDuringSave() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var first = await ReadToolObservationCompletionAsync(db, card.Scope);
            var org = first.OrganizationId;
            var firstSize = first.Snapshot!.LongLength;
            Assert.Equal(firstSize, await AssertEmployeeBudgetAsync(db, org));
            await SetEmployeeBudgetAsync(db, org, firstSize);
            var repeat = await BeginMaintenanceListingAsync(card);
            var unchanged = await card.Observer.CompleteAsync(card.Scope, repeat,
                ObserveDefinitions(EmployeeListDefinition), default, allowStreamRetry: true);
            Assert.Equal(MemberToolStatus.Current, unchanged.Status);
            Assert.Equal(first.SnapshotId, unchanged.SnapshotId);
            await AssertEmployeeBudgetDecisionAsync(db, first.ActivationId, repeat, "saved");
            Assert.Equal(firstSize, await AssertEmployeeBudgetAsync(db, org));

            var next = ObserveDefinitions("""[{"name":"synthetic_private_definition","title":"Más opciones"}]""");
            var secondSize = MemberToolSnapshot.Create(next, null).Encode().LongLength;
            Assert.True(secondSize > firstSize);
            await SetEmployeeBudgetAsync(db, org, firstSize + secondSize);
            var rotate = await BeginMaintenanceListingAsync(card);
            Assert.Equal(MemberToolStatus.Current, (await card.Observer.CompleteAsync(card.Scope, rotate, next, default)).Status);
            var second = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.Equal(first.Snapshot, second.Previous);
            Assert.Equal(firstSize + secondSize, await AssertEmployeeBudgetAsync(db, org));
            await AssertEmployeeBudgetDecisionAsync(db, first.ActivationId, rotate, "saved");

            // A repeat is tentatively accepted. Its inherited instance expires while
            // the write is blocked, so it must replay from the savepoint. Keeping
            // two large copies would exceed the budget, the final single copy fits.
            var at = Assert.IsType<DateTimeOffset>(second.SnapshotCapturedAt);
            card.Clock.Now = at.AddSeconds(59);
            var revision = await BeginMaintenanceListingAsync(card);
            Assert.True((await ReadToolObservationCompletionAsync(db, card.Scope)).CanCompare);
            await InstallBudgetPauseAsync(db, decision: false);
            Task<MemberToolReading> accepting;
            await using (var hold = await db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(db);
                accepting = card.Observer.CompleteAsync(card.Scope, revision, next, default, allowStreamRetry: true);
                await WaitForMaintenanceBlockAsync(db, accepting);
                card.Clock.Now = at.AddSeconds(60);
                await hold.RollbackAsync();
            }
            var result = await accepting;
            Assert.Equal(MemberToolStatus.Current, result.Status);
            var fresh = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.NotEqual(second.SnapshotId, fresh.SnapshotId);
            Assert.NotEqual(MemberToolSnapshot.Decode(second.Snapshot!).GenerationOf("synthetic_private_definition"),
                result.Snapshot!.GenerationOf("synthetic_private_definition"));
            Assert.Null(fresh.Previous);
            Assert.Null(fresh.PreviousId);
            Assert.Null(fresh.PreviousCapturedAt);
            Assert.Equal(secondSize, await AssertEmployeeBudgetAsync(db, org));
            await AssertEmployeeBudgetDecisionAsync(db, first.ActivationId, revision, "saved");
            Assert.Equal(fresh.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
        }, maintenance: true, budget: true, reviewSeconds: 60);

    [Fact]
    public Task EmployeeMaintenanceBudgetCancellationRollsBackPairChargeAndDecision() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var before = await ReadToolObservationCompletionAsync(db, card.Scope);
            var bytes = await AssertEmployeeBudgetAsync(db, before.OrganizationId);
            await InstallBudgetPauseAsync(db, decision: true);
            var revision = await BeginMaintenanceListingAsync(card);
            using var cancel = new CancellationTokenSource();
            await using (var hold = await db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(db);
                var writing = card.Observer.CompleteAsync(card.Scope, revision,
                    ObserveDefinitions(MaintenanceReplacement), cancel.Token);
                await WaitForMaintenanceBlockAsync(db, writing);
                await cancel.CancelAsync();
                Assert.Equal(MemberToolStatus.Unavailable, (await writing).Status);
                await hold.RollbackAsync();
            }
            var pending = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.Equal(("pending", revision), (pending.Status, pending.Revision));
            AssertToolObservationReviewAgeSlots(before, pending);
            Assert.Equal(bytes, await AssertEmployeeBudgetAsync(db, before.OrganizationId));
            await AssertEmployeeBudgetDecisionAsync(db, before.ActivationId, before.Revision, "saved");
            var fresh = await BeginMaintenanceListingAsync(card);
            await AssertMaintenanceReplacementAsync(card, before, await RecordMaintenanceStepAsync(card, fresh), true);
            Assert.True(await AssertEmployeeBudgetAsync(db, before.OrganizationId) > bytes);
            await AssertEmployeeBudgetDecisionAsync(db, before.ActivationId, fresh, "saved");
        }, maintenance: true, budget: true, reviewSeconds: 120);

    [Fact]
    public Task EmployeeMaintenanceBudgetReturnsExpiredBytesOnlyOnCommittedRetirement() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var db = card.Db;
            var org = before.OrganizationId;
            var total = before.Snapshot!.LongLength + before.Previous!.LongLength;
            Assert.Equal(total, await AssertEmployeeBudgetAsync(db, org));
            await SetEmployeeBudgetAsync(db, org, total);
            await card.Withdraw();
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(total, await AssertEmployeeBudgetAsync(db, org));
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION pause_budget_release() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock('"MemberToolObservations"'::regclass::oid::bigint);
                    RETURN NEW;
                END $$;
                CREATE TRIGGER pause_budget_release AFTER UPDATE OF "UsedBytes" ON "SyntheticEmployeeBudgets"
                    FOR EACH ROW EXECUTE FUNCTION pause_budget_release();
                """);
            using var cancel = new CancellationTokenSource();
            await using (var hold = await db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(db);
                var cleanup = RetireObservationAsync(card, before, cancel.Token);
                await WaitForMaintenanceBlockAsync(db, cleanup);
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
                await hold.RollbackAsync();
            }
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, card.Scope));
            Assert.Equal(total, await AssertEmployeeBudgetAsync(db, org));
            Assert.Equal(1, (await card.Retirement.PreviewAsync(org, [before.ActivationId], default)).DueCount);
            var retired = await RetireObservationAsync(card, before);
            Assert.Equal((1, before.Previous.LongLength), (retired.RetiredCount, retired.RetiredBytes));
            Assert.Equal(before.Snapshot.LongLength, await AssertEmployeeBudgetAsync(db, org));
            Assert.Equal(EmptyMaintenance, await RetireObservationAsync(card, before));
            Assert.Equal(before.Snapshot.LongLength, await AssertEmployeeBudgetAsync(db, org));
            await AssertEmployeeBudgetDecisionAsync(db, before.ActivationId, before.Revision, "saved");
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
        }, budget: true);

    [Fact]
    public Task EmployeeMaintenanceBudgetRejectsCopiedOrganizationAndSlotChanges() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var db = card.Db;
            var before = await ReadToolObservationCompletionAsync(db, card.Scope);
            var org = before.OrganizationId;
            var charged = await AssertEmployeeBudgetAsync(db, org);
            var immutable = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                UPDATE public."SyntheticEmployeeBudgets" SET "Slot" = DEFAULT WHERE "OrganizationId" = {org}
                """));
            Assert.Equal(PostgresErrorCodes.RaiseException, immutable.SqlState);
            var pending = await BeginMaintenanceListingAsync(card);
            var other = Guid.NewGuid();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE public."MemberToolObservations" SET "OrganizationId" = {other}
                WHERE "ActivationId" = {before.ActivationId}
                """));
            // The capture trigger already rejects the old timestamp on a
            // copied binding. Compare the writer result with that exact state.
            var copied = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.Equal(before.Snapshot, copied.Snapshot);
            Assert.Null(copied.SnapshotCapturedAt);
            var answer = await RecordMaintenanceStepAsync(card, pending);
            Assert.Equal(MemberToolStatus.Unavailable, answer.Status);
            var retained = await ReadToolObservationCompletionAsync(db, card.Scope);
            Assert.Equal(("pending", pending, other), (retained.Status, retained.Revision, retained.OrganizationId));
            AssertToolObservationReviewAgeSlots(copied, retained);
            await AssertEmployeeBudgetDecisionAsync(db, before.ActivationId, before.Revision, "saved");
            Assert.Equal(charged, await db.Database.SqlQuery<long>($"""
                SELECT "UsedBytes" AS "Value" FROM public."SyntheticEmployeeBudgets" WHERE "OrganizationId" = {org}
                """).SingleAsync());
            Assert.False(await db.Database.SqlQuery<long>($"""
                SELECT "UsedBytes" AS "Value" FROM public."SyntheticEmployeeBudgets" WHERE "OrganizationId" = {other}
                """).AnyAsync());
        }, maintenance: true, budget: true, reviewSeconds: 120);

    private static async Task InstallBudgetPauseAsync(KoratDbContext db, bool decision)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION pause_budget_test() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock('"MemberToolObservations"'::regclass::oid::bigint);
                RETURN NEW;
            END $$;
            """);
        await db.Database.ExecuteSqlRawAsync(decision ? """
            CREATE TRIGGER pause_after_decision AFTER INSERT OR UPDATE ON "SyntheticEmployeeBudgetDecisions"
                FOR EACH ROW EXECUTE FUNCTION pause_budget_test()
            """ : """
            CREATE TRIGGER pause_during_acceptance AFTER UPDATE ON "MemberToolObservations"
                FOR EACH ROW WHEN (OLD."Status" = 'pending' AND NEW."Status" = 'current')
                EXECUTE FUNCTION pause_budget_test()
            """);
    }
}
