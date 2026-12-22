using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ObservationBaseline = "20261216115400_AddMemberRemovalHistory";
    private const string ObservationMigration = "20261222033840_AddMemberToolObservations";

    [SkippableFact]
    public Task MemberToolObservationMigrationDropsOnlyReviewEvidenceAndCanBeReapplied() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ObservationBaseline);
            var admitted = AddActivation(db, "release-runbooks");
            var retired = AddActivation(db, "retired-runbooks", revoked: true);
            await db.SaveChangesAsync();

            await migrator.MigrateAsync(ObservationMigration);
            Assert.Empty(await db.Set<MemberToolObservation>().ToListAsync());

            // The observation names a session which does not exist in the Sessions table.
            var observation = ToolObservation(admitted);
            observation.Status = "current";
            observation.SnapshotId = Guid.NewGuid();
            observation.Snapshot = [1];
            db.Add(observation);
            await db.SaveChangesAsync();
            Assert.Empty(await db.Sessions.ToListAsync());
            Assert.Equal(observation.SnapshotId, await db.Set<MemberToolObservation>()
                .AsNoTracking().Select(x => x.SnapshotId).SingleAsync());

            await migrator.MigrateAsync(ObservationBaseline);
            Assert.Equal(ObservationBaseline, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """SELECT to_regclass('"MemberToolObservations"') IS NULL""";
                Assert.Equal(true, await command.ExecuteScalarAsync());
                await db.Database.CloseConnectionAsync();
            }
            await AssertGrantsPreservedAsync();

            await migrator.MigrateAsync(ObservationMigration);
            Assert.Equal(ObservationMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.False(db.Database.HasPendingModelChanges());
            await using var check = factory.CreateDbContext();
            Assert.Empty(await check.Set<MemberToolObservation>().ToListAsync());
            await AssertGrantsPreservedAsync();

            async Task AssertGrantsPreservedAsync()
            {
                await using var fresh = factory.CreateDbContext();
                Assert.Equal(2, await fresh.Set<MemberServiceRequest>().CountAsync());
                Assert.Equal(4, await fresh.Set<MemberConsentDecision>().CountAsync());
                Assert.Equal(2, await fresh.Set<MemberActivation>().CountAsync());
                Assert.Equal(admitted.Activation.Version, await fresh.Set<MemberActivation>()
                    .Where(x => x.Id == admitted.Activation.Id).Select(x => x.Version).SingleAsync());
                Assert.Equal(retired.Activation.RevokedAt, await fresh.Set<MemberActivation>()
                    .Where(x => x.Id == retired.Activation.Id).Select(x => x.RevokedAt).SingleAsync());
                Assert.Equal(GrantStatus.Active, await fresh.Grants.Where(x => x.Id == admitted.Grant.Id)
                    .Select(x => x.Status).SingleAsync());
                Assert.Equal(GrantStatus.Revoked, await fresh.Grants.Where(x => x.Id == retired.Grant.Id)
                    .Select(x => x.Status).SingleAsync());
            }
        });

    [SkippableFact]
    public Task MemberToolObservationMigrationEnforcesEvidenceShapeScopeAndRevision() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ObservationMigration);
            var first = AddActivation(db, "release-runbooks");
            var second = AddActivation(db, "another-runbook");
            await db.SaveChangesAsync();
            var row = ToolObservation(first);
            db.Add(row);
            await db.SaveChangesAsync();

            await RejectAsync(db, "INSERT INTO \"MemberToolObservations\" SELECT * FROM \"MemberToolObservations\"",
                "PK_MemberToolObservations");
            await using (var mismatched = factory.CreateDbContext())
            {
                mismatched.Add(ToolObservation(second, first.Grant.Id));
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => mismatched.SaveChangesAsync());
                Assert.Equal("FK_MemberToolObservations_MemberActivations_ActivationId_Grant~",
                    Assert.IsType<Npgsql.PostgresException>(failure.InnerException).ConstraintName);
            }
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """
                    SELECT pg_get_constraintdef(oid) FROM pg_constraint
                    WHERE conrelid = '"MemberToolObservations"'::regclass AND contype = 'f'
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("FOREIGN KEY (\"ActivationId\", \"GrantId\") REFERENCES \"MemberActivations\"(\"Id\", \"GrantId\") ON DELETE RESTRICT",
                    reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }
            await db.Database.CloseConnectionAsync();

            foreach (var mutation in new[]
            {
                "\"Status\" = 'unknown'", "\"Status\" = 'current'", "\"CanCompare\" = true",
                "\"UpdatedAt\" = 'infinity'"
            })
                await RejectMutationAsync(mutation, "MemberToolObservationState");

            foreach (var mutation in new[]
            {
                "\"Stamp\" = repeat('a', 64)", "\"SessionId\" = repeat('A', 32)",
                "\"ActivationId\" = '00000000-0000-0000-0000-000000000000'",
                "\"ActivationVersion\" = '00000000-0000-0000-0000-000000000000'",
                "\"OrganizationId\" = '00000000-0000-0000-0000-000000000000'",
                "\"SourceRevision\" = '00000000-0000-0000-0000-000000000000'",
                "\"Revision\" = '00000000-0000-0000-0000-000000000000'",
                "\"ExecutionBinding\" = '00000000-0000-0000-0000-000000000000'",
                "\"ObserverId\" = '00000000-0000-0000-0000-000000000000'",
                "\"GrantId\" = ' '", "\"SpaceId\" = ' '", "\"ServerId\" = ' '", "\"ConsumerId\" = ' '"
            })
                await RejectMutationAsync(mutation, "MemberToolObservationIdentity");

            foreach (var mutation in new[]
            {
                "\"SnapshotId\" = gen_random_uuid()", "\"Snapshot\" = decode('00', 'hex')",
                "\"PreviousId\" = gen_random_uuid(), \"Previous\" = decode('00', 'hex')",
                "\"SnapshotId\" = '00000000-0000-0000-0000-000000000000', \"Snapshot\" = decode('00', 'hex')",
                "\"SnapshotId\" = gen_random_uuid(), \"Snapshot\" = decode('', 'hex')",
                "\"SnapshotId\" = gen_random_uuid(), \"Snapshot\" = decode(repeat('00', 10485761), 'hex')"
            })
                await RejectMutationAsync(mutation, "MemberToolObservationEvidence");

            await using var writer = factory.CreateDbContext();
            await using var stale = factory.CreateDbContext();
            var winning = await writer.Set<MemberToolObservation>().SingleAsync();
            var losing = await stale.Set<MemberToolObservation>().SingleAsync();
            winning.Status = "current";
            winning.SnapshotId = Guid.NewGuid();
            winning.Snapshot = [1];
            winning.PreviousId = Guid.NewGuid();
            winning.Previous = [2];
            winning.Revision = Guid.NewGuid();
            await writer.SaveChangesAsync();
            losing.Status = "unavailable";
            losing.Revision = Guid.NewGuid();
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());

            foreach (var mutation in new[]
            {
                "\"PreviousId\" = NULL", "\"Previous\" = NULL", "\"PreviousId\" = \"SnapshotId\"",
                "\"PreviousId\" = '00000000-0000-0000-0000-000000000000'",
                "\"Previous\" = decode('', 'hex')", "\"Previous\" = decode(repeat('00', 10485761), 'hex')"
            })
                await RejectMutationAsync(mutation, "MemberToolObservationEvidence");
            await RejectMutationAsync("\"CanCompare\" = true", "MemberToolObservationState");
            await RejectMutationAsync("\"Status\" = 'unavailable', \"CanCompare\" = true", "MemberToolObservationState");

            // Both inclusive limits are attainable, and failed/unavailable reads can retain history.
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberToolObservations" SET "Status" = 'pending', "CanCompare" = true,
                    "Snapshot" = decode(repeat('00', 10485760), 'hex'),
                    "Previous" = decode(repeat('01', 10485760), 'hex')
                """));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberToolObservations" SET "Status" = 'unavailable', "CanCompare" = false
                """));
            await using var fresh = factory.CreateDbContext();
            var preserved = await fresh.Set<MemberToolObservation>().SingleAsync();
            Assert.Equal(winning.Revision, preserved.Revision);
            Assert.Equal("unavailable", preserved.Status);
            Assert.Equal(winning.SnapshotId, preserved.SnapshotId);
            Assert.Equal(winning.PreviousId, preserved.PreviousId);
            Assert.Equal(10485760, preserved.Snapshot!.Length);
            Assert.Equal(10485760, preserved.Previous!.Length);

            Task RejectMutationAsync(string mutation, string constraint) => RejectAsync(db,
                $"UPDATE \"MemberToolObservations\" SET {mutation}", constraint);
        });

    private static MemberToolObservation ToolObservation(
        (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) scope, string? grantId = null) => new()
    {
        ActivationId = scope.Activation.Id, GrantId = grantId ?? scope.Grant.Id, ActivationVersion = scope.Activation.Version,
        OrganizationId = scope.OrganizationId, SpaceId = scope.Grant.SpaceId, ServerId = scope.Grant.McpServerId,
        ConsumerId = scope.Grant.ConsumerId, SourceRevision = Guid.NewGuid(), ExecutionBinding = Guid.NewGuid(),
        Stamp = new string('A', 64), SessionId = SessionId.New().Value, ObserverId = Guid.NewGuid(),
        Revision = Guid.NewGuid(), Status = "pending", UpdatedAt = Now
    };
}
