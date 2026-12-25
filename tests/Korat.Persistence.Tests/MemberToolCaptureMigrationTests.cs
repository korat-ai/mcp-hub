using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberToolCaptureMigrationPreservesLegacyEvidenceAndRollback() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(CompletionMigration);
            var scope = AddActivation(db, "release-runbooks");
            await db.SaveChangesAsync();

            var legacy = ToolObservation(scope);
            legacy.Status = "current";
            legacy.StreamId = Guid.NewGuid();
            legacy.SnapshotId = Guid.NewGuid();
            legacy.Snapshot = [1];
            legacy.PreviousId = Guid.NewGuid();
            legacy.Previous = [2];
            await InsertLegacyObservationAsync(db, legacy);

            // This writer predates both new dates and has completed a repeat of legacy evidence.
            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            await CompleteRepeatAsync(db, legacy.ActivationId);
            var old = await ReadCompletionEvidenceAsync(db);
            Assert.NotNull(old.LastCompletedAt);

            await migrator.MigrateAsync(CaptureMigration);
            Assert.Equal(CaptureMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.False(db.Database.HasPendingModelChanges());
            var upgraded = await ReadAsync();
            Assert.Equal(old.LastCompletedAt, upgraded.LastCompletedAt);
            Assert.Equal(legacy.SnapshotId, upgraded.SnapshotId);
            Assert.Equal(legacy.PreviousId, upgraded.PreviousId);
            Assert.Equal(legacy.Snapshot, upgraded.Snapshot);
            Assert.Equal(legacy.Previous, upgraded.Previous);
            AssertUnknownCaptures(upgraded);

            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            var before = await CompletionDatabaseClockAsync(db);
            await CompleteRepeatAsync(db, legacy.ActivationId);
            var after = await CompletionDatabaseClockAsync(db);
            var repeated = await ReadAsync();
            AssertCompletionInstant(repeated, before, after);
            Assert.Equal(legacy.SnapshotId, repeated.SnapshotId);
            Assert.Equal(legacy.PreviousId, repeated.PreviousId);
            AssertUnknownCaptures(repeated);

            // Real replacements from an unchanged old SQL writer establish a capture and transfer it.
            var replacement = await ReplaceAsync([3]);
            Assert.Null(replacement.PreviousCapturedAt);
            Assert.Equal(legacy.SnapshotId, replacement.PreviousId);
            Assert.Equal(legacy.Snapshot, replacement.Previous);
            var final = await ReplaceAsync([4]);
            Assert.Equal(replacement.SnapshotCapturedAt, final.PreviousCapturedAt);
            Assert.Equal(replacement.SnapshotId, final.PreviousId);
            Assert.Equal(replacement.Snapshot, final.Previous);

            await migrator.MigrateAsync(CompletionMigration);
            Assert.Equal(CompletionMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            var downgraded = await ReadCompletionEvidenceAsync(db);
            Assert.Equal(final.LastCompletedAt, downgraded.LastCompletedAt);
            Assert.Equal(final.SnapshotId, downgraded.SnapshotId);
            Assert.Equal(final.PreviousId, downgraded.PreviousId);
            Assert.Equal(final.Snapshot, downgraded.Snapshot);
            Assert.Equal(final.Previous, downgraded.Previous);
            Assert.Equal(scope.Grant.Id, downgraded.GrantId);
            Assert.Equal(scope.Activation.Version, downgraded.ActivationVersion);

            // The old writer remains functional between rollback and reapply.
            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            await CompleteRepeatAsync(db, legacy.ActivationId);
            var oldRepeat = await ReadCompletionEvidenceAsync(db);
            Assert.NotNull(oldRepeat.LastCompletedAt);
            await migrator.MigrateAsync(CaptureMigration);
            Assert.Equal(CaptureMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            var reapplied = await ReadAsync();
            Assert.Equal(oldRepeat.LastCompletedAt, reapplied.LastCompletedAt);
            Assert.Equal(final.SnapshotId, reapplied.SnapshotId);
            Assert.Equal(final.PreviousId, reapplied.PreviousId);
            Assert.Equal(final.Snapshot, reapplied.Snapshot);
            Assert.Equal(final.Previous, reapplied.Previous);
            AssertUnknownCaptures(reapplied);
            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            await CompleteRepeatAsync(db, legacy.ActivationId);
            AssertUnknownCaptures(await ReadAsync());
            Assert.Equal(GrantStatus.Active, await db.Grants.Where(x => x.Id == scope.Grant.Id).Select(x => x.Status).SingleAsync());
            Assert.Equal(scope.Activation.Version, await db.Set<MemberActivation>()
                .Where(x => x.Id == scope.Activation.Id).Select(x => x.Version).SingleAsync());

            Task<MemberToolObservation> ReadAsync() => db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();

            async Task<MemberToolObservation> ReplaceAsync(byte[] bytes)
            {
                var prior = await ReadAsync();
                await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
                var id = Guid.NewGuid();
                var start = await CompletionDatabaseClockAsync(db);
                await ReplaceCaptureAsync(db, legacy.ActivationId, id, bytes);
                var end = await CompletionDatabaseClockAsync(db);
                var result = await ReadAsync();
                Assert.Equal(AssertCompletionInstant(result, start, end), result.SnapshotCapturedAt);
                Assert.Equal(id, result.SnapshotId);
                Assert.Equal(bytes, result.Snapshot);
                Assert.NotEqual(prior.SnapshotId, result.SnapshotId);
                Assert.NotEqual(prior.PreviousId, result.SnapshotId);
                return result;
            }
        });

    [SkippableFact]
    public Task MemberToolCaptureMigrationDatesInstancesIndependentlyOfRepeatsAndFailures() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var scope = AddActivation(db, "release-runbooks");
            var row = ToolObservation(scope);
            row.StreamId = Guid.NewGuid();
            db.Add(row);
            await db.SaveChangesAsync();
            AssertUnknownCaptures(row);
            Assert.Null(row.LastCompletedAt);

            var a = new byte[] { 1 };
            var b = new byte[] { 2 };
            var empty = "{\"version\":1,\"tools\":[]}"u8.ToArray();
            var firstCapture = await AcceptAsync(a);
            var firstId = row.SnapshotId;
            Assert.Equal(firstCapture, row.SnapshotCapturedAt);
            Assert.Null(row.PreviousCapturedAt);

            await BeginAsync(canCompare: true);
            await AcceptAsync(); // Checks the database instant without assuming strictly increasing time.
            Assert.Equal(firstId, row.SnapshotId);
            Assert.Equal(firstCapture, row.SnapshotCapturedAt);
            Assert.Null(row.PreviousId);
            Assert.Null(row.PreviousCapturedAt);

            await BeginAsync(canCompare: true);
            var second = await AcceptAsync(b);
            var secondId = row.SnapshotId;
            Assert.Equal(second, row.SnapshotCapturedAt);
            Assert.Equal(firstCapture, row.PreviousCapturedAt);
            Assert.Equal(firstId, row.PreviousId);
            Assert.Equal(a, row.Previous);

            await BeginAsync(canCompare: true);
            var returned = await AcceptAsync(a); // A -> B -> A has three distinct instances.
            var returnedId = row.SnapshotId;
            Assert.NotEqual(firstId, returnedId);
            Assert.NotEqual(secondId, returnedId);
            Assert.Equal(returned, row.SnapshotCapturedAt);
            Assert.Equal(second, row.PreviousCapturedAt);
            Assert.Equal(secondId, row.PreviousId);
            Assert.Equal(b, row.Previous);
            await BeginAsync(canCompare: true);
            await AcceptAsync();
            Assert.Equal(returnedId, row.SnapshotId);
            Assert.Equal(returned, row.SnapshotCapturedAt);
            Assert.Equal(second, row.PreviousCapturedAt);

            // Invalidated current and failed pending attempts do not renew either date.
            await FailAsync();
            await BeginAsync(canCompare: false);
            await FailAsync();
            await BeginAsync(canCompare: false);
            await BeginAsync(canCompare: false); // Supersedes an interrupted attempt.
            Assert.Equal(returned, row.SnapshotCapturedAt);
            Assert.Equal(second, row.PreviousCapturedAt);
            var reobserved = await AcceptAsync(a);
            Assert.NotEqual(returnedId, row.SnapshotId);
            Assert.Equal(reobserved, row.SnapshotCapturedAt);
            Assert.Equal(returned, row.PreviousCapturedAt);
            Assert.Equal(returnedId, row.PreviousId);
            Assert.Equal(a, row.Previous);

            await BeginAsync(canCompare: true);
            var emptyCapture = await AcceptAsync(empty);
            var emptyId = row.SnapshotId;
            await BeginAsync(canCompare: true);
            await AcceptAsync();
            Assert.Equal(emptyId, row.SnapshotId);
            Assert.Equal(emptyCapture, row.SnapshotCapturedAt);
            Assert.Equal(reobserved, row.PreviousCapturedAt);

            await FailAsync();
            await BeginAsync(canCompare: false);
            var pendingRevision = row.Revision;
            var priorCompletion = row.LastCompletedAt;
            var priorPrevious = row.PreviousId;
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var provisional = await AcceptAsync(empty);
                Assert.NotEqual(emptyId, row.SnapshotId);
                Assert.Equal(provisional, row.SnapshotCapturedAt);
                Assert.Equal(emptyCapture, row.PreviousCapturedAt);
                Assert.Equal(emptyId, row.PreviousId);
                Assert.Equal(empty, row.Previous);
                await using var outside = factory.CreateDbContext();
                var committed = await outside.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
                Assert.Equal("pending", committed.Status);
                Assert.Equal(pendingRevision, committed.Revision);
                Assert.Equal(priorCompletion, committed.LastCompletedAt);
                Assert.Equal(emptyId, committed.SnapshotId);
                Assert.Equal(priorPrevious, committed.PreviousId);
                Assert.Equal(emptyCapture, committed.SnapshotCapturedAt);
                Assert.Equal(reobserved, committed.PreviousCapturedAt);
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            row = await db.Set<MemberToolObservation>().SingleAsync();
            Assert.Equal("pending", row.Status);
            Assert.Equal(pendingRevision, row.Revision);
            Assert.Equal(priorCompletion, row.LastCompletedAt);
            Assert.Equal(emptyCapture, row.SnapshotCapturedAt);
            Assert.Equal(reobserved, row.PreviousCapturedAt);
            Assert.Equal(emptyId, row.SnapshotId);
            Assert.Equal(priorPrevious, row.PreviousId);

            var recovered = await AcceptAsync(empty);
            Assert.NotEqual(emptyId, row.SnapshotId);
            Assert.Equal(recovered, row.SnapshotCapturedAt);
            Assert.Equal(emptyCapture, row.PreviousCapturedAt);
            Assert.Equal(emptyId, row.PreviousId);
            Assert.Equal(empty, row.Snapshot);
            Assert.Equal(empty, row.Previous);

            async Task BeginAsync(bool canCompare)
            {
                var prior = (row.LastCompletedAt, row.SnapshotCapturedAt, row.PreviousCapturedAt);
                row.Status = "pending";
                row.CanCompare = canCompare;
                row.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
                Assert.Equal(prior, (row.LastCompletedAt, row.SnapshotCapturedAt, row.PreviousCapturedAt));
            }

            async Task FailAsync()
            {
                var prior = (row.LastCompletedAt, row.SnapshotCapturedAt, row.PreviousCapturedAt);
                row.Status = "unavailable";
                row.CanCompare = false;
                row.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
                Assert.Equal(prior, (row.LastCompletedAt, row.SnapshotCapturedAt, row.PreviousCapturedAt));
            }

            async Task<DateTimeOffset> AcceptAsync(byte[]? bytes = null)
            {
                if (bytes is not null)
                {
                    row.PreviousId = row.SnapshotId;
                    row.Previous = row.Snapshot;
                    row.SnapshotId = Guid.NewGuid();
                    row.Snapshot = bytes;
                }

                row.Status = "current";
                row.CanCompare = false;
                var start = await CompletionDatabaseClockAsync(db);
                await db.SaveChangesAsync();
                var end = await CompletionDatabaseClockAsync(db);
                var time = AssertCompletionInstant(row, start, end);
                var saved = await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
                Assert.Equal(row.LastCompletedAt, saved.LastCompletedAt);
                Assert.Equal(row.SnapshotCapturedAt, saved.SnapshotCapturedAt);
                Assert.Equal(row.PreviousCapturedAt, saved.PreviousCapturedAt);
                return time;
            }
        });

    [SkippableFact]
    public Task MemberToolCaptureMigrationRejectsUnprovenTransfersAndAttempts() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var scope = AddActivation(db, "release-runbooks");
            var row = ToolObservation(scope);
            row.StreamId = Guid.NewGuid();
            db.Add(row);
            await db.SaveChangesAsync();

            foreach (var change in new[]
            {
                """ "Revision" = gen_random_uuid() """,
                """ "SessionId" = replace(gen_random_uuid()::text, '-', '') """,
                """ "ObserverId" = gen_random_uuid() """,
                """ "StreamId" = gen_random_uuid() """,
                """ "StreamId" = NULL """,
                """ "ExecutionBinding" = gen_random_uuid() """,
                """ "SourceRevision" = gen_random_uuid() """
            })
            {
                var known = await SeedKnownPairAsync();
                await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
                var pending = await ReadAsync();
                Assert.Equal(known.SnapshotCapturedAt, pending.SnapshotCapturedAt);
                Assert.Equal(known.PreviousCapturedAt, pending.PreviousCapturedAt);
                await MutateAsync($"""
                    "Status" = 'current', "CanCompare" = false,
                    "PreviousId" = "SnapshotId", "Previous" = "Snapshot",
                    "SnapshotId" = gen_random_uuid(), "Snapshot" = decode('03', 'hex'), {change}
                    """);
                var invalid = await ReadAsync();
                Assert.Null(invalid.LastCompletedAt);
                AssertUnknownCaptures(invalid);
            }

            var prior = await SeedKnownPairAsync();
            await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
            // Current ID is new, but the writer did not transfer the latest instance.
            await MutateAsync("""
                "Status" = 'current', "CanCompare" = false,
                "SnapshotId" = gen_random_uuid(), "Snapshot" = decode('04', 'hex')
                """);
            var retained = await ReadAsync();
            Assert.NotNull(retained.LastCompletedAt);
            Assert.Null(retained.SnapshotCapturedAt);
            Assert.Equal(prior.PreviousCapturedAt, retained.PreviousCapturedAt);
            Assert.Equal(prior.PreviousId, retained.PreviousId);
            Assert.Equal(prior.Previous, retained.Previous);

            await SeedKnownPairAsync();
            await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
            // The new previous slot has no proven link to either retained instance.
            await MutateAsync("""
                "Status" = 'current', "CanCompare" = false,
                "SnapshotId" = gen_random_uuid(), "Snapshot" = decode('04', 'hex'),
                "PreviousId" = gen_random_uuid(), "Previous" = decode('05', 'hex')
                """);
            var unproven = await ReadAsync();
            Assert.NotNull(unproven.LastCompletedAt);
            AssertUnknownCaptures(unproven);

            var swap = await SeedKnownPairAsync();
            await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
            // The older previous instance cannot be passed off as a new current capture.
            await MutateAsync("""
                "Status" = 'current', "CanCompare" = false,
                "SnapshotId" = "PreviousId", "Snapshot" = "Previous",
                "PreviousId" = "SnapshotId", "Previous" = "Snapshot"
                """);
            var swapped = await ReadAsync();
            Assert.Equal(swap.PreviousId, swapped.SnapshotId);
            Assert.Equal(swap.SnapshotId, swapped.PreviousId);
            Assert.Equal(swap.Previous, swapped.Snapshot);
            Assert.Equal(swap.Snapshot, swapped.Previous);
            Assert.NotNull(swapped.LastCompletedAt);
            AssertUnknownCaptures(swapped);

            await SeedKnownPairAsync();
            await MutateAsync(""" "Status" = 'unavailable', "Revision" = gen_random_uuid() """);
            await MutateAsync("""
                "Status" = 'current', "PreviousId" = "SnapshotId", "Previous" = "Snapshot",
                "SnapshotId" = gen_random_uuid(), "Snapshot" = decode('03', 'hex')
                """);
            var withoutPending = await ReadAsync();
            Assert.Null(withoutPending.LastCompletedAt);
            AssertUnknownCaptures(withoutPending);

            await SeedKnownPairAsync();
            await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
            await MutateAsync(""" "ExecutionBinding" = gen_random_uuid() """);
            var rebound = await ReadAsync();
            Assert.Null(rebound.LastCompletedAt);
            AssertUnknownCaptures(rebound);
            // A repeat under the new binding does not make either old age trustworthy.
            await CompleteRepeatAsync(db, row.ActivationId);
            AssertUnknownCaptures(await ReadAsync());

            Task<MemberToolObservation> ReadAsync() => db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();

            async Task MutateAsync(string assignments)
            {
                // Explicit, fixed test assignments only; the row identifier remains parameterized.
                var sql = $"UPDATE \"MemberToolObservations\" SET {assignments} WHERE \"ActivationId\" = {{0}}";
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(sql, row.ActivationId));
            }

            async Task<MemberToolObservation> SeedKnownPairAsync()
            {
                await BeginCaptureAsync(db, row.ActivationId, canCompare: false);
                await ReplaceCaptureAsync(db, row.ActivationId, Guid.NewGuid(), [1]);
                var first = await ReadAsync();
                Assert.NotNull(first.SnapshotCapturedAt);
                Assert.Equal(first.LastCompletedAt, first.SnapshotCapturedAt);
                await BeginCaptureAsync(db, row.ActivationId, canCompare: true);
                await ReplaceCaptureAsync(db, row.ActivationId, Guid.NewGuid(), [2]);
                var second = await ReadAsync();
                Assert.NotNull(second.SnapshotCapturedAt);
                Assert.Equal(second.LastCompletedAt, second.SnapshotCapturedAt);
                Assert.Equal(first.SnapshotCapturedAt, second.PreviousCapturedAt);
                return second;
            }
        });

    [SkippableFact]
    public Task MemberToolCaptureMigrationDoesNotDateDirectInsertOrWriterSuppliedTimes() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var scope = AddActivation(db, "release-runbooks");
            var secondScope = AddActivation(db, "other-runbooks");
            await db.SaveChangesAsync();

            var legacy = ToolObservation(scope);
            legacy.Status = "current";
            legacy.SnapshotId = Guid.NewGuid();
            legacy.Snapshot = [1];
            legacy.PreviousId = Guid.NewGuid();
            legacy.Previous = [2];
            await InsertLegacyObservationAsync(db, legacy);
            AssertUnknownCaptures(await ReadAsync(legacy.ActivationId));

            // Even explicit dates on an INSERT cannot establish a capture.
            var forced = ToolObservation(secondScope);
            await UpdateOneAsync(db, $"""
                INSERT INTO "MemberToolObservations" ("ActivationId", "GrantId", "ActivationVersion",
                    "OrganizationId", "SpaceId", "ServerId", "ConsumerId", "SourceRevision", "ExecutionBinding",
                    "Stamp", "SessionId", "StreamId", "ObserverId", "Revision", "Status", "CanCompare", "UpdatedAt",
                    "SnapshotId", "Snapshot", "PreviousId", "Previous", "LastCompletedAt", "SnapshotCapturedAt", "PreviousCapturedAt")
                SELECT {forced.ActivationId}, {forced.GrantId}, {forced.ActivationVersion},
                    {forced.OrganizationId}, {forced.SpaceId}, {forced.ServerId}, {forced.ConsumerId},
                    {forced.SourceRevision}, {forced.ExecutionBinding}, {forced.Stamp}, {forced.SessionId},
                    "StreamId", {forced.ObserverId}, {forced.Revision}, 'current', false, {forced.UpdatedAt},
                    "SnapshotId", "Snapshot", "PreviousId", "Previous", 'infinity', 'infinity', 'infinity'
                FROM "MemberToolObservations" WHERE "ActivationId" = {legacy.ActivationId}
                """);
            var inserted = await ReadAsync(forced.ActivationId);
            Assert.Null(inserted.LastCompletedAt);
            AssertUnknownCaptures(inserted);

            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            await CompleteRepeatAsync(db, legacy.ActivationId);
            var repeated = await ReadAsync(legacy.ActivationId);
            Assert.NotNull(repeated.LastCompletedAt);
            await SupplyTimesAsync();
            AssertUnknownCaptures(await ReadAsync(legacy.ActivationId));

            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: false);
            await ReplaceCaptureAsync(db, legacy.ActivationId, Guid.NewGuid(), [3]);
            var first = await ReadAsync(legacy.ActivationId);
            Assert.NotNull(first.SnapshotCapturedAt);
            Assert.Equal(first.LastCompletedAt, first.SnapshotCapturedAt);
            Assert.Null(first.PreviousCapturedAt);

            await BeginCaptureAsync(db, legacy.ActivationId, canCompare: true);
            var start = await CompletionDatabaseClockAsync(db);
            await UpdateOneAsync(db, $"""
                UPDATE "MemberToolObservations" SET "Status" = 'current', "CanCompare" = false,
                    "PreviousId" = "SnapshotId", "Previous" = "Snapshot",
                    "SnapshotId" = {Guid.NewGuid()}, "Snapshot" = decode('04', 'hex'),
                    "LastCompletedAt" = 'infinity', "SnapshotCapturedAt" = 'infinity', "PreviousCapturedAt" = 'infinity'
                WHERE "ActivationId" = {legacy.ActivationId}
                """);
            var end = await CompletionDatabaseClockAsync(db);
            var second = await ReadAsync(legacy.ActivationId);
            Assert.Equal(AssertCompletionInstant(second, start, end), second.SnapshotCapturedAt);
            Assert.Equal(first.SnapshotCapturedAt, second.PreviousCapturedAt);

            await SupplyTimesAsync();
            var untouched = await ReadAsync(legacy.ActivationId);
            Assert.Equal(second.LastCompletedAt, untouched.LastCompletedAt);
            Assert.Equal(second.SnapshotCapturedAt, untouched.SnapshotCapturedAt);
            Assert.Equal(second.PreviousCapturedAt, untouched.PreviousCapturedAt);

            Task SupplyTimesAsync() => UpdateOneAsync(db, $"""
                UPDATE "MemberToolObservations" SET "LastCompletedAt" = 'infinity',
                    "SnapshotCapturedAt" = 'infinity', "PreviousCapturedAt" = 'infinity',
                    "UpdatedAt" = {Now.AddMinutes(1)}
                WHERE "ActivationId" = {legacy.ActivationId}
                """);

            Task<MemberToolObservation> ReadAsync(Guid activationId) => db.Set<MemberToolObservation>().AsNoTracking()
                .SingleAsync(x => x.ActivationId == activationId);
        });

    private static Task BeginCaptureAsync(KoratDbContext db, Guid activationId, bool canCompare) =>
        UpdateOneAsync(db, $"""
            UPDATE "MemberToolObservations" SET "Status" = 'pending', "CanCompare" = {canCompare},
                "Revision" = {Guid.NewGuid()}
            WHERE "ActivationId" = {activationId}
            """);

    private static Task CompleteRepeatAsync(KoratDbContext db, Guid activationId) =>
        UpdateOneAsync(db, $"""
            UPDATE "MemberToolObservations" SET "Status" = 'current', "CanCompare" = false
            WHERE "ActivationId" = {activationId}
            """);

    private static Task ReplaceCaptureAsync(KoratDbContext db, Guid activationId, Guid snapshotId, byte[] snapshot) =>
        UpdateOneAsync(db, $"""
            UPDATE "MemberToolObservations" SET "Status" = 'current', "CanCompare" = false,
                "PreviousId" = "SnapshotId", "Previous" = "Snapshot", "SnapshotId" = {snapshotId}, "Snapshot" = {snapshot}
            WHERE "ActivationId" = {activationId}
            """);

    private static async Task UpdateOneAsync(KoratDbContext db, FormattableString sql) =>
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(sql));

    private static void AssertUnknownCaptures(MemberToolObservation row)
    {
        Assert.Null(row.SnapshotCapturedAt);
        Assert.Null(row.PreviousCapturedAt);
    }
}
