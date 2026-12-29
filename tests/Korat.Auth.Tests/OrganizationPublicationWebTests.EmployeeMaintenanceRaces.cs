using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string MaintenanceReplacement = """[{"name":"synthetic_private_definition","title":"third"}]""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeMaintenanceRacesRecorderWaitsForRetirementBeforeBeginningOrCompleting(bool completing) =>
        WithDueObservationAsync(async (card, before) =>
        {
            var revision = completing ? await BeginMaintenanceListingAsync(card) : Guid.Empty;
            await InstallRetirementPauseAsync(card.Db);
            Task<MemberToolReading> writer;
            Task<MemberToolRetirementReport> retiring;
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(card.Db);
                retiring = RetireObservationAsync(card, before);
                await WaitForMaintenanceBlockAsync(card.Db, retiring);
                writer = RecordMaintenanceStepAsync(card, revision);
                Assert.False(writer.IsCompleted);
                Assert.Equal(1, card.MaintenanceGate.WaitingObserverCount);

                // An independent operator can see the old committed pair but cannot join
                // the wait. The recorder must not even reserve the first serializable step.
                await AssertRetirementBusyAsync(card, before);
                Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == before.ActivationId));
                Assert.False(await card.Db.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid <> pg_backend_pid()
                        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                        AND relation = '"MemberToolReadHeads"'::regclass AND mode <> 'SIReadLock') AS "Value"
                    """).SingleAsync());
                Assert.False(writer.IsCompleted);
                Assert.False(retiring.IsCompleted);
                await hold.CommitAsync();
            }
            var retired = await retiring;
            Assert.Equal(1, retired.RetiredCount);
            Assert.Equal(before.Previous!.LongLength, retired.RetiredBytes);
            await AssertMaintenanceReplacementAsync(card, before, await writer, completing);
        });

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder(bool completing, bool reserving) =>
        WithDueObservationAsync(async (card, before) =>
        {
            var revision = completing ? await BeginMaintenanceListingAsync(card) : Guid.Empty;
            Task<MemberToolReading> writer;
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                // Pause either the first transaction's reservation or the second
                // transaction's row lock. A completion has only the latter step.
                if (reserving)
                    await card.Db.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberToolReadHeads" IN SHARE MODE""");
                else
                    await card.Db.Database.ExecuteSqlAsync($"""
                        SELECT 1 FROM "MemberToolObservations" WHERE "ActivationId" = {before.ActivationId} FOR UPDATE
                        """);
                writer = RecordMaintenanceStepAsync(card, revision);
                await WaitForMaintenanceBlockAsync(card.Db, writer);
                await AssertRetirementBusyAsync(card, before);
                AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
                Assert.False(writer.IsCompleted);
                await hold.RollbackAsync();
            }
            await AssertMaintenanceReplacementAsync(card, before, await writer, completing);
        });

    [Fact]
    public Task EmployeeMaintenanceRacesCancellationRollsBackAndRetryPreservesTheWinningAttempt() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var superseded = await BeginMaintenanceListingAsync(card);
            var winner = await BeginMaintenanceListingAsync(card);
            Assert.NotEqual(superseded, winner);
            await InstallRetirementPauseAsync(card.Db);
            using var cancel = new CancellationTokenSource();
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(card.Db);
                var retiring = RetireObservationAsync(card, before, cancel.Token);
                await WaitForMaintenanceBlockAsync(card.Db, retiring);
                // The AFTER trigger has already seen the pair cleared in this transaction.
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retiring);
                await hold.RollbackAsync();
            }
            var restored = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            AssertToolObservationReviewAgeSlots(before, restored);
            Assert.Equal(("pending", winner), (restored.Status, restored.Revision));
            Assert.Equal(1, (await RetireObservationAsync(card, before)).RetiredCount);
            Assert.Equal(0, (await RetireObservationAsync(card, before)).RetiredCount);
            var late = await card.Observer.CompleteAsync(card.Scope, superseded, ObserveDefinitions(EmployeeListDefinition), default);
            Assert.Equal(MemberToolStatus.Unavailable, late.Status);
            var pending = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal(("pending", winner), (pending.Status, pending.Revision));
            Assert.Null(pending.PreviousId);
            Assert.Null(pending.Previous);
            Assert.Null(pending.PreviousCapturedAt);
            Assert.Equal(before.SnapshotId, pending.SnapshotId);
            Assert.Equal(before.Snapshot, pending.Snapshot);
            await AssertMaintenanceReplacementAsync(card, before, await RecordMaintenanceStepAsync(card, winner), true);
        });

    [Fact]
    public Task EmployeeMaintenanceRacesRechecksSelectionAfterWaitingForAnIndependentRotation() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var revision = await BeginMaintenanceListingAsync(card);
            var id = Guid.NewGuid();
            var bytes = MemberToolSnapshot.Create(ObserveDefinitions(MaintenanceReplacement), null).Encode();
            Task<MemberToolRetirementReport> retiring;
            await using (var rotation = await card.Db.Database.BeginTransactionAsync())
            {
                // Model a storage writer outside the cooperating process. The real
                // completion triggers timestamp the new instance and its predecessor.
                Assert.Equal(1, await card.Db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberToolObservations" SET "Status" = 'current', "CanCompare" = FALSE,
                        "PreviousId" = "SnapshotId", "Previous" = "Snapshot", "SnapshotId" = {id}, "Snapshot" = {bytes}
                    WHERE "ActivationId" = {before.ActivationId} AND "Status" = 'pending' AND "Revision" = {revision}
                    """));
                retiring = RetireObservationAsync(card, before);
                await WaitForMaintenanceBlockAsync(card.Db, retiring);
                await rotation.CommitAsync();
            }
            var skipped = await retiring;
            Assert.Equal((1, 0, 0), (skipped.DueCount, skipped.RetiredCount, skipped.BusyCount));
            var stored = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal(id, stored.SnapshotId);
            Assert.Equal(bytes, stored.Snapshot);
            await AssertFreshPredecessorAsync(card, before, stored);
        });

    [Fact]
    public Task EmployeeMaintenanceRacesPreserveAConcurrentStreamInvalidation() =>
        WithDueObservationAsync(async (card, before) =>
        {
            // This independent notification uses a single READ COMMITTED update
            // rather than the recorder's two-stage serializable transaction.
            var connection = await card.Db.Sessions.Where(s => s.Id == before.SessionId)
                .Select(s => s.AgentConnectionId).SingleAsync();
            var streams = card.WriterServices.GetRequiredService<MemberToolStreams>();
            await InstallRetirementPauseAsync(card.Db);
            Task<MemberToolRetirementReport> retiring;
            Task invalidating;
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(card.Db);
                retiring = RetireObservationAsync(card, before);
                await WaitForMaintenanceBlockAsync(card.Db, retiring);
                invalidating = streams.LostChangeAsync(new SessionId(before.SessionId),
                    new ConnectionId(connection), before.StreamId);
                // Verify the wait chain notification -> cleanup -> test pause.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                while (!await card.Db.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (SELECT 1 FROM pg_locks waiter
                        CROSS JOIN LATERAL unnest(pg_blocking_pids(waiter.pid)) b(pid)
                        WHERE NOT waiter.granted AND pg_backend_pid() = ANY(pg_blocking_pids(b.pid))) AS "Value"
                    """).SingleAsync(timeout.Token))
                {
                    Assert.False(invalidating.IsCompleted);
                    Assert.False(retiring.IsCompleted);
                    await Task.Delay(5, timeout.Token);
                }
                await hold.CommitAsync();
            }
            Assert.Equal(1, (await retiring).RetiredCount);
            await invalidating;
            var stored = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal("unavailable", stored.Status);
            Assert.NotEqual(before.Revision, stored.Revision);
            Assert.Equal(before.Snapshot, stored.Snapshot);
            Assert.Equal(before.SnapshotCapturedAt, stored.SnapshotCapturedAt);
            Assert.Null(stored.PreviousId);
            Assert.False(stored.CanCompare);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
        });

    [Fact]
    public Task EmployeeMaintenanceRacesPreserveAnOutstandingReservationAndRejectItsPredecessor() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var old = await BeginMaintenanceListingAsync(card);
            // A process can stop between committing its reservation and
            // installing that new attempt. This ticket supersedes the old one.
            var claim = new MemberToolReadHead
            {
                ActivationId = before.ActivationId, GrantId = before.GrantId, Revision = Guid.NewGuid()
            };
            card.Db.Add(claim);
            await card.Db.SaveChangesAsync();
            var retired = await RetireObservationAsync(card, before);
            Assert.Equal(1, retired.RetiredCount);
            var late = await card.Observer.CompleteAsync(card.Scope, old, ObserveDefinitions(MaintenanceReplacement), default);
            Assert.Equal(MemberToolStatus.Unavailable, late.Status);
            var head = await card.Db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync();
            Assert.Equal((claim.ActivationId, claim.GrantId, claim.Revision),
                (head.ActivationId, head.GrantId, head.Revision));
            var pending = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal((old, "pending", before.SnapshotId), (pending.Revision, pending.Status, pending.SnapshotId));
            Assert.Null(pending.PreviousId);
            var fresh = await BeginMaintenanceListingAsync(card);
            Assert.NotEqual(old, fresh);
            Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
            var resumed = await card.Observer.CompleteAsync(card.Scope, fresh,
                ObserveDefinitions(MaintenanceReplacement), default);
            Assert.Equal(MemberToolStatus.Current, resumed.Status);
            Assert.Equal(resumed.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
        });

    [Fact]
    public Task EmployeeMaintenanceRacesRevalidateApprovalAndConsentWithAnIntactDueDate() =>
        WithDueObservationAsync(async (card, before) =>
        {
            var keys = new[] { before.ActivationId };
            var mismatch = EmptyMaintenance with { MismatchCount = 1 };
            var grant = await card.Db.Grants.AsNoTracking().SingleAsync(g => g.Id == before.GrantId);
            var changed = Guid.NewGuid().ToString("N");
            Task<MemberToolRetirementReport> cleanup;
            await using (var tx = await card.Db.Database.BeginTransactionAsync())
            {
                // Only the approving identity changes between selection and the row locks.
                Assert.Equal(1, await card.Db.Database.ExecuteSqlAsync($"""
                    UPDATE "Grants" SET "ApprovedByUserId" = {changed} WHERE "Id" = {before.GrantId}
                    """));
                cleanup = RetireObservationAsync(card, before);
                await WaitForMaintenanceBlockAsync(card.Db, cleanup);
                await tx.CommitAsync();
            }
            var result = await cleanup;
            Assert.Equal(0, result.RetiredCount);
            Assert.Equal(0, result.RetiredBytes);
            Assert.Equal(1, result.MismatchCount);
            Assert.Equal(0, result.DueBytes);
            Assert.Equal(mismatch, await card.Retirement.PreviewAsync(before.OrganizationId, keys, default));
            Assert.Equal(mismatch, await RetireObservationAsync(card, before));
            await card.Db.Database.ExecuteSqlAsync($"""
                UPDATE "Grants" SET "ApprovedByUserId" = {grant.ApprovedByUserId} WHERE "Id" = {before.GrantId}
                """);
            Assert.Equal(1, (await card.Retirement.PreviewAsync(before.OrganizationId, keys, default)).DueCount);
            Assert.Equal(1, await card.Db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberConsentDecisions" c SET "BindingId" = {Guid.NewGuid()}
                FROM "MemberActivations" a WHERE a."Id" = {before.ActivationId} AND c."Revision" = a."ConsentRevision"
                """));
            Assert.Equal(mismatch, await RetireObservationAsync(card, before));
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
        });

    [Fact]
    public Task EmployeeMaintenanceRacesClockReversalAfterTheWriteRollsBack() =>
        WithDueObservationAsync(async (card, before) =>
        {
            await InstallRetirementPauseAsync(card.Db);
            Task<MemberToolRetirementReport> pending;
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                await HoldRetirementPauseAsync(card.Db);
                pending = RetireObservationAsync(card, before);
                await WaitForMaintenanceBlockAsync(card.Db, pending);
                card.Clock.Now = card.Clock.Now.AddTicks(-1);
                await hold.CommitAsync();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
            Assert.Equal(EmptyMaintenance, await RetireObservationAsync(card, before));
        });

    private static Task WithDueObservationAsync(Func<EmployeeListCard, MemberToolObservation, Task> run,
        int seconds = 4, TimeSpan? captureGap = null, bool budget = false)
    {
        return WithEmployeeListStatusAsync(async card =>
        {
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.NotNull(before.PreviousId);
            Assert.NotNull(before.Previous);
            var deadline = Assert.IsType<DateTimeOffset>(before.PreviousCapturedAt).AddSeconds(seconds);
            // Capture the second list while the first is still usable. Only then
            // wait out the first lifetime on the database clock as well.
            // The first deadline can fall less than one second after the
            // second capture. Do not rewind past the owner's sign-in.
            Assert.True(card.Clock.Now <= deadline);
            card.Clock.Now = deadline;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (true)
            {
                var now = await card.Db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """)
                    .SingleAsync(timeout.Token);
                if (now >= deadline) break;
                await Task.Delay(deadline - now, timeout.Token);
            }
            var preview = await card.Retirement.PreviewAsync(before.OrganizationId, [before.ActivationId], default);
            Assert.Equal(1, preview.DueCount);
            Assert.Equal(MemberToolStatus.Current, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            await run(card, before);
            Assert.Equal(0, card.MaintenanceGate.WaitingObserverCount);
            Assert.Equal(0, card.MaintenanceGate.TrackedActivationCount);
        }, latest: """[{"name":"synthetic_private_definition","title":"second"}]""", reviewSeconds: seconds,
            captureGap: captureGap ?? TimeSpan.FromSeconds(2.5), maintenance: true, budget: budget,
            startAtCompletion: true);
    }

    private static async Task<Guid> BeginMaintenanceListingAsync(EmployeeListCard card)
    {
        var pending = await card.Observer.BeginAsync(card.Scope, default);
        Assert.Equal(MemberToolStatus.Pending, pending.Status);
        Assert.NotEqual(Guid.Empty, pending.Revision);
        return pending.Revision;
    }

    private static Task<MemberToolReading> RecordMaintenanceStepAsync(EmployeeListCard card, Guid revision) =>
        revision == Guid.Empty ? card.Observer.BeginAsync(card.Scope, default)
            : card.Observer.CompleteAsync(card.Scope, revision, ObserveDefinitions(MaintenanceReplacement), default);

    private static Task<MemberToolRetirementReport> RetireObservationAsync(EmployeeListCard card,
        MemberToolObservation before, CancellationToken ct = default) =>
        card.Retirement.RetireBatchAsync(before.OrganizationId, [before.ActivationId], 1, ct);

    private static async Task AssertRetirementBusyAsync(EmployeeListCard card, MemberToolObservation before)
    {
        var busy = await RetireObservationAsync(card, before);
        Assert.Equal((1, 0, 0L), (busy.BusyCount, busy.RetiredCount, busy.RetiredBytes));
    }

    private static async Task AssertMaintenanceReplacementAsync(EmployeeListCard card, MemberToolObservation before,
        MemberToolReading result, bool completing)
    {
        if (!completing)
        {
            Assert.Equal(MemberToolStatus.Pending, result.Status);
            result = await RecordMaintenanceStepAsync(card, result.Revision);
        }
        Assert.Equal(MemberToolStatus.Current, result.Status);
        var stored = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
        Assert.Equal(("current", result.Revision), (stored.Status, stored.Revision));
        Assert.NotEqual(before.SnapshotId, stored.SnapshotId);
        var read = await card.Observer.ReadAsync(card.Scope, default);
        Assert.Equal(MemberToolStatus.Current, read.Status);
        Assert.Equal(stored.SnapshotId, read.SnapshotId);
        Assert.Equal("third", read.Snapshot!.DefinitionOf("synthetic_private_definition")?.GetProperty("title").GetString());
        await AssertFreshPredecessorAsync(card, before, stored);
    }

    private static async Task AssertFreshPredecessorAsync(EmployeeListCard card, MemberToolObservation before,
        MemberToolObservation stored)
    {
        Assert.Equal(before.SnapshotId, stored.PreviousId);
        Assert.Equal(before.Snapshot, stored.Previous);
        Assert.Equal(before.SnapshotCapturedAt, stored.PreviousCapturedAt);
        var retry = await RetireObservationAsync(card, before);
        Assert.Equal((0, 0, 0), (retry.DueCount, retry.RetiredCount, retry.BusyCount));
        AssertToolObservationReviewAgeSlots(stored, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
    }

    private static Task InstallRetirementPauseAsync(KoratDbContext db) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION pause_retirement() RETURNS trigger LANGUAGE plpgsql AS $pause$
            BEGIN
                PERFORM pg_advisory_xact_lock(TG_RELID::bigint);
                RETURN NEW;
            END
            $pause$;
            CREATE TRIGGER pause_retirement AFTER UPDATE ON "MemberToolObservations"
                FOR EACH ROW WHEN (OLD."PreviousId" IS NOT NULL AND NEW."PreviousId" IS NULL)
                EXECUTE FUNCTION pause_retirement();
            """);

    private static Task HoldRetirementPauseAsync(KoratDbContext db) =>
        db.Database.ExecuteSqlRawAsync("""
            SELECT pg_advisory_xact_lock('"MemberToolObservations"'::regclass::oid::bigint)
            """);

    private static async Task WaitForMaintenanceBlockAsync(KoratDbContext db, Task operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted
                AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            if (operation.IsCompleted) await operation;
            Assert.False(operation.IsCompleted, "The operation ended before PostgreSQL reported the expected lock wait.");
            await Task.Delay(5, timeout.Token);
        }
        Assert.False(operation.IsCompleted);
    }
}
