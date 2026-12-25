using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberToolCompletionMigrationPreservesLegacyEvidenceAndAcceptsOldWriter() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ObservationMigration);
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

            await migrator.MigrateAsync(CompletionMigration);
            Assert.Equal(CompletionMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.False(db.Database.HasPendingModelChanges());
            var upgraded = await ReadCompletionEvidenceAsync(db);
            AssertLegacyEvidence(upgraded);
            Assert.Null(upgraded.LastCompletedAt);

            var attempt = Guid.NewGuid();
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "Status" = 'pending', "CanCompare" = true,
                    "Revision" = {attempt}, "UpdatedAt" = {Now.AddMinutes(1)}
                WHERE "ActivationId" = {legacy.ActivationId}
                """));
            Assert.Null((await ReadCompletionEvidenceAsync(db)).LastCompletedAt);
            var before = await CompletionDatabaseClockAsync(db);
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "Status" = 'current', "CanCompare" = false,
                    "UpdatedAt" = {Now.AddMinutes(2)}
                WHERE "ActivationId" = {legacy.ActivationId} AND "Revision" = {attempt}
                """));
            var after = await CompletionDatabaseClockAsync(db);
            var completed = await ReadCompletionEvidenceAsync(db);
            AssertCompletionInstant(completed.LastCompletedAt, before, after);
            AssertLegacyEvidence(completed, attempt, Now.AddMinutes(2));

            await migrator.MigrateAsync(ObservationMigration);
            Assert.Equal(ObservationMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(legacy.SnapshotId, await db.Database.SqlQuery<Guid>($"""
                SELECT "SnapshotId" AS "Value" FROM "MemberToolObservations"
                WHERE "ActivationId" = {legacy.ActivationId}
                """).SingleAsync());
            // The previous writer still works after rollback.
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "UpdatedAt" = {Now.AddMinutes(3)}
                WHERE "ActivationId" = {legacy.ActivationId}
                """));
            await migrator.MigrateAsync(CompletionMigration);
            Assert.Equal(CompletionMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            var reapplied = await ReadCompletionEvidenceAsync(db);
            AssertLegacyEvidence(reapplied, attempt, Now.AddMinutes(3));
            Assert.Null(reapplied.LastCompletedAt);
            Assert.Equal(scope.Grant.Id, await db.Grants.Select(x => x.Id).SingleAsync());
            Assert.Equal(scope.Activation.Version, await db.Set<MemberActivation>().Select(x => x.Version).SingleAsync());

            var nextAttempt = Guid.NewGuid();
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "Status" = 'pending', "Revision" = {nextAttempt}
                WHERE "ActivationId" = {legacy.ActivationId}
                """));
            var recoveredBefore = await CompletionDatabaseClockAsync(db);
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "Status" = 'current'
                WHERE "ActivationId" = {legacy.ActivationId} AND "Revision" = {nextAttempt}
                """));
            var recoveredAfter = await CompletionDatabaseClockAsync(db);
            var recovered = await ReadCompletionEvidenceAsync(db);
            AssertLegacyEvidence(recovered, nextAttempt, Now.AddMinutes(3));
            AssertCompletionInstant(recovered.LastCompletedAt, recoveredBefore, recoveredAfter);

            void AssertLegacyEvidence(CompletionEvidence row, Guid? revision = null, DateTimeOffset? updatedAt = null)
            {
                Assert.Equal(legacy.ActivationId, row.ActivationId);
                Assert.Equal(legacy.ActivationVersion, row.ActivationVersion);
                Assert.Equal(legacy.GrantId, row.GrantId);
                Assert.Equal(legacy.OrganizationId, row.OrganizationId);
                Assert.Equal(legacy.SpaceId, row.SpaceId);
                Assert.Equal(legacy.ServerId, row.ServerId);
                Assert.Equal(legacy.ConsumerId, row.ConsumerId);
                Assert.Equal(legacy.SourceRevision, row.SourceRevision);
                Assert.Equal(legacy.ExecutionBinding, row.ExecutionBinding);
                Assert.Equal(legacy.Stamp, row.Stamp);
                Assert.Equal(legacy.SessionId, row.SessionId);
                Assert.Equal(legacy.ObserverId, row.ObserverId);
                Assert.Equal(legacy.StreamId, row.StreamId);
                Assert.Equal(revision ?? legacy.Revision, row.Revision);
                Assert.Equal("current", row.Status);
                Assert.Equal(updatedAt ?? legacy.UpdatedAt, row.UpdatedAt);
                Assert.Equal(legacy.SnapshotId, row.SnapshotId);
                Assert.Equal(legacy.Snapshot, row.Snapshot);
                Assert.Equal(legacy.PreviousId, row.PreviousId);
                Assert.Equal(legacy.Previous, row.Previous);
            }
        });

    [SkippableFact]
    public Task MemberToolCompletionRecordsAcceptedAttemptsAndRollback() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var scope = AddActivation(db, "release-runbooks");
            var row = ToolObservation(scope);
            db.Add(row);
            await db.SaveChangesAsync();
            Assert.Null(row.LastCompletedAt);

            var first = await AcceptAsync([1]);
            var original = row.SnapshotId;
            Assert.Equal(first, (await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync()).LastCompletedAt);
            Assert.Equal(first, row.LastCompletedAt);

            await BeginAsync();
            var identical = await AcceptAsync();
            Assert.Equal(original, row.SnapshotId);
            Assert.Null(row.PreviousId);
            Assert.Equal(identical, row.LastCompletedAt);

            await BeginAsync();
            var changed = await AcceptAsync([2]);
            Assert.Equal(original, row.PreviousId);
            Assert.NotEqual(original, row.SnapshotId);

            await BeginAsync();
            var pendingRevision = row.Revision;
            var priorSnapshot = row.SnapshotId;
            var empty = "{\"version\":1,\"tools\":[]}"u8.ToArray();
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await AcceptAsync(empty);
                Assert.Equal(priorSnapshot, row.PreviousId);
                Assert.Equal(empty, row.Snapshot);
                await using var outside = factory.CreateDbContext();
                var committed = await outside.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
                Assert.Equal("pending", committed.Status);
                Assert.Equal(changed, committed.LastCompletedAt);
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            row = await db.Set<MemberToolObservation>().SingleAsync();
            Assert.Equal("pending", row.Status);
            Assert.Equal(pendingRevision, row.Revision);
            Assert.Equal(priorSnapshot, row.SnapshotId);
            Assert.Equal(changed, row.LastCompletedAt);

            var recovered = await AcceptAsync(empty);
            Assert.Equal(empty, row.Snapshot);
            Assert.Equal(priorSnapshot, row.PreviousId);
            row.Status = "unavailable";
            row.Revision = Guid.NewGuid();
            row.UpdatedAt = Now.AddMinutes(10);
            await db.SaveChangesAsync();
            Assert.Equal(recovered, row.LastCompletedAt);
            Assert.Equal(recovered, (await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync()).LastCompletedAt);

            async Task BeginAsync()
            {
                var previousCompletion = row.LastCompletedAt;
                row.Status = "pending";
                row.CanCompare = true;
                row.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
                Assert.Equal(previousCompletion, row.LastCompletedAt);
            }

            async Task<DateTimeOffset> AcceptAsync(byte[]? newSnapshot = null)
            {
                var before = await CompletionDatabaseClockAsync(db);
                if (newSnapshot is not null)
                {
                    row.PreviousId = row.SnapshotId;
                    row.Previous = row.Snapshot;
                    row.SnapshotId = Guid.NewGuid();
                    row.Snapshot = newSnapshot;
                }
                row.Status = "current";
                row.CanCompare = false;
                await db.SaveChangesAsync();
                var after = await CompletionDatabaseClockAsync(db);
                var timestamp = AssertCompletionInstant(row, before, after);
                Assert.Equal(timestamp, (await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync()).LastCompletedAt);
                return timestamp;
            }
        });

    [SkippableFact]
    public Task MemberToolCompletionPreservesOnlyCompatibleHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var scope = AddActivation(db, "release-runbooks");
            var row = ToolObservation(scope);
            row.Status = "current";
            row.SnapshotId = Guid.NewGuid();
            row.Snapshot = [1];
            db.Add(row);
            await db.SaveChangesAsync();
            Assert.Null(row.LastCompletedAt); // A direct insert is not an accepted attempt.
            await UpdateAsync(""" "LastCompletedAt" = '2026-12-15T10:00:00Z' """);
            Assert.Null(await ReadTimeAsync());

            var completed = await RecordCompleteAsync();
            var before = await CompletionDatabaseClockAsync(db);
            await UpdateAsync(""" "LastCompletedAt" = 'infinity' """);
            Assert.Equal(completed, await ReadTimeAsync());
            await UpdateAsync(""" "UpdatedAt" = '2026-12-15T10:00:00Z' """);
            Assert.Equal(completed, await ReadTimeAsync());
            await UpdateAsync(""" "Status" = 'pending', "Revision" = gen_random_uuid(), "StreamId" = gen_random_uuid() """);
            Assert.Equal(completed, await ReadTimeAsync());
            await UpdateAsync(""" "Revision" = gen_random_uuid(), "StreamId" = gen_random_uuid() """);
            Assert.Equal(completed, await ReadTimeAsync());
            await UpdateAsync(""" "Status" = 'current' """);
            var after = await CompletionDatabaseClockAsync(db);
            AssertCompletionInstant(await db.Set<MemberToolObservation>().AsNoTracking().SingleAsync(), before, after);

            foreach (var change in new[]
            {
                """ "Revision" = gen_random_uuid() """,
                """ "SessionId" = replace(gen_random_uuid()::text, '-', '') """,
                """ "ObserverId" = gen_random_uuid() """,
                """ "StreamId" = gen_random_uuid() """,
                """ "StreamId" = NULL """,
                """ "ActivationVersion" = gen_random_uuid() """,
                """ "ExecutionBinding" = gen_random_uuid() """
            })
            {
                var prior = await RecordCompleteAsync();
                await UpdateAsync(""" "Status" = 'pending', "Revision" = gen_random_uuid() """);
                Assert.Equal(prior, await ReadTimeAsync());
                await UpdateAsync($""" "Status" = 'current', {change} """);
                Assert.Null(await ReadTimeAsync());
            }

            await RecordCompleteAsync();
            await UpdateAsync(""" "Status" = 'unavailable', "Revision" = gen_random_uuid() """);
            Assert.NotNull(await ReadTimeAsync());
            await UpdateAsync(""" "Status" = 'current' """);
            Assert.Null(await ReadTimeAsync());

            await RecordCompleteAsync();
            await UpdateAsync(""" "SnapshotId" = gen_random_uuid() """);
            Assert.Null(await ReadTimeAsync());
            await RecordCompleteAsync();
            await UpdateAsync(""" "Status" = 'pending', "Revision" = gen_random_uuid(), "ExecutionBinding" = gen_random_uuid() """);
            Assert.Null(await ReadTimeAsync());

            // A replacement approval creates independent evidence.
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MemberToolObservations" SET "ActivationVersion" = {row.ActivationVersion},
                    "ExecutionBinding" = {row.ExecutionBinding}
                WHERE "ActivationId" = {row.ActivationId}
                """));
            var originalTime = await RecordCompleteAsync();
            Revoke(scope.Activation, scope.Grant);
            await db.SaveChangesAsync();
            var replacement = AddActivation(db, "release-runbooks", organizationId: scope.OrganizationId);
            var another = ToolObservation(replacement);
            db.Add(another);
            await db.SaveChangesAsync();
            Assert.Null(another.LastCompletedAt);
            Assert.Equal(originalTime, await ReadTimeAsync());

            Task<DateTimeOffset?> ReadTimeAsync() => db.Set<MemberToolObservation>().AsNoTracking()
                .Where(x => x.ActivationId == row.ActivationId).Select(x => x.LastCompletedAt).SingleAsync();

            async Task UpdateAsync(string assignments)
            {
                var sql = $"UPDATE \"MemberToolObservations\" SET {assignments} WHERE \"ActivationId\" = {{0}}";
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(sql, row.ActivationId));
            }

            async Task<DateTimeOffset> RecordCompleteAsync()
            {
                await UpdateAsync(""" "Status" = 'pending', "Revision" = gen_random_uuid(), "StreamId" = gen_random_uuid() """);
                var start = await CompletionDatabaseClockAsync(db);
                await UpdateAsync(""" "Status" = 'current' """);
                var end = await CompletionDatabaseClockAsync(db);
                return AssertCompletionInstant(await db.Set<MemberToolObservation>().AsNoTracking()
                    .SingleAsync(x => x.ActivationId == row.ActivationId), start, end);
            }
        });

    private sealed record CompletionEvidence(
        Guid ActivationId, Guid ActivationVersion, string GrantId, Guid OrganizationId, string SpaceId,
        string ServerId, string ConsumerId, Guid SourceRevision, Guid ExecutionBinding, string Stamp,
        string SessionId, Guid ObserverId, Guid? StreamId, Guid Revision, string Status, DateTimeOffset UpdatedAt,
        Guid? SnapshotId, byte[]? Snapshot, Guid? PreviousId, byte[]? Previous, DateTimeOffset? LastCompletedAt);

    private static Task<CompletionEvidence> ReadCompletionEvidenceAsync(KoratDbContext db) =>
        db.Set<MemberToolObservation>().AsNoTracking().Select(x => new CompletionEvidence(
            x.ActivationId, x.ActivationVersion, x.GrantId, x.OrganizationId, x.SpaceId, x.ServerId,
            x.ConsumerId, x.SourceRevision, x.ExecutionBinding, x.Stamp, x.SessionId, x.ObserverId, x.StreamId,
            x.Revision, x.Status, x.UpdatedAt, x.SnapshotId, x.Snapshot, x.PreviousId, x.Previous, x.LastCompletedAt))
            .SingleAsync();

    private static async Task InsertLegacyObservationAsync(KoratDbContext db, MemberToolObservation row)
    {
        // A writer using the old model knows only these columns.
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "MemberToolObservations" ("ActivationId", "GrantId", "ActivationVersion",
                "OrganizationId", "SpaceId", "ServerId", "ConsumerId", "SourceRevision", "ExecutionBinding",
                "Stamp", "SessionId", "StreamId", "ObserverId", "Revision", "Status", "CanCompare",
                "UpdatedAt", "SnapshotId", "Snapshot", "PreviousId", "Previous")
            VALUES ({row.ActivationId}, {row.GrantId}, {row.ActivationVersion}, {row.OrganizationId},
                {row.SpaceId}, {row.ServerId}, {row.ConsumerId}, {row.SourceRevision},
                {row.ExecutionBinding}, {row.Stamp}, {row.SessionId}, {row.StreamId},
                {row.ObserverId}, {row.Revision}, {row.Status}, {row.CanCompare},
                {row.UpdatedAt}, {row.SnapshotId}, {row.Snapshot}, {row.PreviousId}, {row.Previous})
            """));

    }

    private static Task<DateTimeOffset> CompletionDatabaseClockAsync(KoratDbContext db) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();

    private static DateTimeOffset AssertCompletionInstant(MemberToolObservation row, DateTimeOffset before, DateTimeOffset after)
        => AssertCompletionInstant(row.LastCompletedAt, before, after);

    private static DateTimeOffset AssertCompletionInstant(DateTimeOffset? completed, DateTimeOffset before, DateTimeOffset after)
    {
        var value = Assert.IsType<DateTimeOffset>(completed);
        Assert.InRange(value, before, after);
        Assert.Equal(TimeSpan.Zero, value.Offset);
        Assert.Equal(0, value.Ticks % 10);
        return value;
    }
}
