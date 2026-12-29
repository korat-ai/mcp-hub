using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ObservationBaseline = "20261216115400_AddMemberRemovalHistory";
    private const string ObservationMigration = "20261222033840_AddMemberToolObservations";
    private const string CompletionMigration = "20261223062304_AddMemberToolObservationCompletionTime";
    private const string CaptureMigration = "20261225083948_AddMemberToolCaptureTimes";

    [SkippableFact]
    public Task MemberToolObservationMigrationDropsOnlyReviewEvidenceAndCanBeReapplied() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ObservationBaseline);
            var admitted = AddActivation(db, "release-runbooks");
            var retired = AddActivation(db, "retired-runbooks", revoked: true);
            var handle = HandleIntent(admitted.Activation, 'A');
            var sessionId = SessionId.New().Value;
            db.AddRange(handle, BackendIntent(handle.Handle, sessionId),
                new MemberSessionReceipt { SessionId = sessionId });
            await db.SaveChangesAsync();

            await migrator.MigrateAsync(CompletionMigration);
            Assert.Equal(0, await db.Set<MemberToolObservation>().CountAsync());
            Assert.Empty(await db.Set<MemberToolReadHead>().ToListAsync());
            Assert.Empty(await db.Set<MemberToolStream>().ToListAsync());
            Assert.Empty(await db.Set<MemberToolStreamGap>().ToListAsync());

            // The observation names a session which does not exist in the Sessions table.
            var observation = ToolObservation(admitted);
            var stream = new MemberToolStream { SessionId = sessionId, StreamId = Guid.NewGuid(), Connected = true };
            observation.SessionId = sessionId;
            observation.StreamId = stream.StreamId;
            observation.Status = "current";
            observation.SnapshotId = Guid.NewGuid();
            observation.Snapshot = [1];
            await InsertLegacyObservationAsync(db, observation);
            db.AddRange(new MemberToolReadHead
                { ActivationId = admitted.Activation.Id, GrantId = admitted.Grant.Id, Revision = observation.Revision },
                stream, new MemberToolStreamGap { SessionId = sessionId, StreamId = Guid.Empty },
                new MemberToolStreamGap { SessionId = sessionId, StreamId = stream.StreamId });
            await db.SaveChangesAsync();
            // Query row existence without selecting columns added after this migration.
            Assert.False(await db.Sessions.AnyAsync());
            Assert.Equal(observation.SnapshotId, await db.Set<MemberToolObservation>()
                .AsNoTracking().Select(x => x.SnapshotId).SingleAsync());
            Assert.Equal(observation.Revision, await db.Set<MemberToolReadHead>()
                .AsNoTracking().Select(x => x.Revision).SingleAsync());
            Assert.Equal(stream.StreamId, await db.Set<MemberToolStream>()
                .AsNoTracking().Select(x => x.StreamId).SingleAsync());
            var gapIds = await db.Set<MemberToolStreamGap>().AsNoTracking().Select(x => x.StreamId).ToListAsync();
            Assert.Equal(2, gapIds.Count);
            Assert.Contains(Guid.Empty, gapIds);
            Assert.Contains(stream.StreamId, gapIds);

            await migrator.MigrateAsync(ObservationBaseline);
            Assert.Equal(ObservationBaseline, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """
                    SELECT to_regclass('"MemberToolObservations"') IS NULL
                        AND to_regclass('"MemberToolReadHeads"') IS NULL
                        AND to_regclass('"MemberToolStreams"') IS NULL
                        AND to_regclass('"MemberToolStreamGaps"') IS NULL
                    """;
                Assert.Equal(true, await command.ExecuteScalarAsync());
                await db.Database.CloseConnectionAsync();
            }
            await AssertGrantsPreservedAsync();

            await migrator.MigrateAsync(CompletionMigration);
            Assert.Equal(CompletionMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.False(db.Database.HasPendingModelChanges());
            await using var check = factory.CreateDbContext();
            Assert.Equal(0, await check.Set<MemberToolObservation>().CountAsync());
            Assert.Empty(await check.Set<MemberToolReadHead>().ToListAsync());
            Assert.Empty(await check.Set<MemberToolStream>().ToListAsync());
            Assert.Empty(await check.Set<MemberToolStreamGap>().ToListAsync());
            await AssertGrantsPreservedAsync();

            async Task AssertGrantsPreservedAsync()
            {
                await using var fresh = factory.CreateDbContext();
                Assert.Equal(2, await fresh.Set<MemberServiceRequest>().CountAsync());
                Assert.Equal(4, await fresh.Set<MemberConsentDecision>().CountAsync());
                Assert.Equal(2, await fresh.Set<MemberActivation>().CountAsync());
                Assert.Equal(handle.Handle, await fresh.Set<MemberHandleIntent>().Select(x => x.Handle).SingleAsync());
                Assert.Equal(sessionId, await fresh.Set<MemberBackendIntent>().Select(x => x.SessionId).SingleAsync());
                var receipt = await fresh.Set<MemberSessionReceipt>().SingleAsync();
                Assert.Equal(sessionId, receipt.SessionId);
                Assert.False(receipt.Sealed);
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
    public Task MemberToolObservationMigrationRecordsReadHeadIndependentlyOfObservation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var first = AddActivation(db, "release-runbooks");
            var second = AddActivation(db, "another-runbook");
            var observation = ToolObservation(first);
            db.Add(observation);
            await db.SaveChangesAsync();

            var head = new MemberToolReadHead
            {
                ActivationId = first.Activation.Id, GrantId = first.Grant.Id, Revision = Guid.NewGuid()
            };
            await using (var blocked = factory.CreateDbContext())
            {
                await using var transaction = await blocked.Database.BeginTransactionAsync();
                await blocked.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberToolObservations" IN ACCESS EXCLUSIVE MODE""");
                db.Add(head);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await db.SaveChangesAsync(timeout.Token);
                head.Revision = Guid.NewGuid();
                await db.SaveChangesAsync(timeout.Token);
                await using var fresh = factory.CreateDbContext();
                Assert.Equal(head.Revision, await fresh.Set<MemberToolReadHead>().Select(x => x.Revision).SingleAsync(timeout.Token));
                await transaction.RollbackAsync();
            }

            await RejectAsync(db, "INSERT INTO \"MemberToolReadHeads\" SELECT * FROM \"MemberToolReadHeads\"",
                "PK_MemberToolReadHeads");
            await using (var mismatched = factory.CreateDbContext())
            {
                mismatched.Add(new MemberToolReadHead
                {
                    ActivationId = second.Activation.Id, GrantId = first.Grant.Id, Revision = Guid.NewGuid()
                });
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => mismatched.SaveChangesAsync());
                Assert.Equal("FK_MemberToolReadHeads_MemberActivations_ActivationId_GrantId",
                    Assert.IsType<Npgsql.PostgresException>(failure.InnerException).ConstraintName);
            }
            await RejectAsync(db, """
                UPDATE "MemberToolReadHeads" SET "Revision" = '00000000-0000-0000-0000-000000000000'
                """, "MemberToolReadHeadIdentity");
            await RejectAsync(db, """
                UPDATE "MemberToolReadHeads" SET "ActivationId" = '00000000-0000-0000-0000-000000000000'
                """, "MemberToolReadHeadIdentity");
            await RejectAsync(db, """
                UPDATE "MemberToolReadHeads" SET "GrantId" = ' '
                """, "MemberToolReadHeadIdentity");

            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """
                    SELECT pg_get_constraintdef(oid) FROM pg_constraint
                    WHERE conrelid = '"MemberToolReadHeads"'::regclass AND contype = 'f'
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("FOREIGN KEY (\"ActivationId\", \"GrantId\") REFERENCES \"MemberActivations\"(\"Id\", \"GrantId\") ON DELETE RESTRICT",
                    reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }
            await db.Database.CloseConnectionAsync();

            var other = new MemberToolReadHead
            {
                ActivationId = second.Activation.Id, GrantId = second.Grant.Id, Revision = Guid.NewGuid()
            };
            db.Add(other);
            await db.SaveChangesAsync();
            await using var check = factory.CreateDbContext();
            Assert.Equal(2, await check.Set<MemberToolReadHead>().CountAsync());
            Assert.Equal(head.Revision, await check.Set<MemberToolReadHead>().Where(x => x.ActivationId == first.Activation.Id)
                .Select(x => x.Revision).SingleAsync());
            Assert.Equal(other.Revision, await check.Set<MemberToolReadHead>().Where(x => x.ActivationId == second.Activation.Id)
                .Select(x => x.Revision).SingleAsync());
            Assert.Equal(observation.Revision, await check.Set<MemberToolObservation>().Select(x => x.Revision).SingleAsync());
        });

    [SkippableFact]
    public Task MemberToolObservationMigrationRecordsGapsIndependentlyOfStreamMarker() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CompletionMigration);
            var admitted = AddActivation(db, "release-runbooks");
            var handle = HandleIntent(admitted.Activation, 'A');
            var firstSession = SessionId.New().Value;
            var secondSession = SessionId.New().Value;
            db.AddRange(handle, BackendIntent(handle.Handle, firstSession), BackendIntent(handle.Handle, secondSession),
                new MemberSessionReceipt { SessionId = firstSession }, new MemberSessionReceipt { SessionId = secondSession });
            await db.SaveChangesAsync();

            var streamId = Guid.NewGuid();
            await using (var blocked = factory.CreateDbContext())
            {
                await using var transaction = await blocked.Database.BeginTransactionAsync();
                await blocked.Database.ExecuteSqlRawAsync("""LOCK TABLE "MemberToolStreams" IN ACCESS EXCLUSIVE MODE""");
                db.AddRange(new MemberToolStreamGap { SessionId = firstSession, StreamId = Guid.Empty },
                    new MemberToolStreamGap { SessionId = firstSession, StreamId = streamId },
                    new MemberToolStreamGap { SessionId = secondSession, StreamId = Guid.Empty });
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await db.SaveChangesAsync(timeout.Token);
                await using var fresh = factory.CreateDbContext();
                Assert.Equal(3, await fresh.Set<MemberToolStreamGap>().CountAsync(timeout.Token));
                await transaction.RollbackAsync();
            }

            await RejectAsync(db, "INSERT INTO \"MemberToolStreamGaps\" SELECT * FROM \"MemberToolStreamGaps\"",
                "PK_MemberToolStreamGaps");
            await RejectAsync(db, """
                INSERT INTO "MemberToolStreamGaps" ("SessionId", "StreamId")
                    VALUES (replace(gen_random_uuid()::text, '-', ''), '00000000-0000-0000-0000-000000000000')
                """, "FK_MemberToolStreamGaps_MemberSessionReceipts_SessionId");
            await RejectAsync(db, """
                INSERT INTO "MemberToolStreamGaps" ("SessionId", "StreamId")
                    VALUES (repeat('A', 32), gen_random_uuid())
                """, "MemberToolStreamGapIdentity");

            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """
                    SELECT pg_get_constraintdef(oid) FROM pg_constraint
                    WHERE conrelid = '"MemberToolStreamGaps"'::regclass AND contype = 'f'
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("FOREIGN KEY (\"SessionId\") REFERENCES \"MemberSessionReceipts\"(\"SessionId\") ON DELETE CASCADE",
                    reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }
            await db.Database.CloseConnectionAsync();

            await using var check = factory.CreateDbContext();
            Assert.Empty(await check.Set<MemberToolStream>().ToListAsync());
            var firstGaps = await check.Set<MemberToolStreamGap>().Where(x => x.SessionId == firstSession)
                .Select(x => x.StreamId).ToListAsync();
            Assert.Equal(2, firstGaps.Count);
            Assert.Contains(Guid.Empty, firstGaps);
            Assert.Contains(streamId, firstGaps);
            Assert.Equal(Guid.Empty, await check.Set<MemberToolStreamGap>().Where(x => x.SessionId == secondSession)
                .Select(x => x.StreamId).SingleAsync());
        });

    [SkippableFact]
    public Task MemberToolObservationMigrationEnforcesEvidenceShapeScopeAndRevision() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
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
                "\"StreamId\" = '00000000-0000-0000-0000-000000000000'",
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

    [SkippableFact]
    public Task MemberToolObservationMigrationEnforcesStreamMarkerAndKeepsItsReceipt() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(CaptureMigration);
            var admitted = AddActivation(db, "release-runbooks");
            var handle = HandleIntent(admitted.Activation, 'A');
            var sessionId = SessionId.New().Value;
            db.AddRange(handle, BackendIntent(handle.Handle, sessionId),
                new MemberSessionReceipt { SessionId = sessionId });
            await db.SaveChangesAsync();

            var marker = new MemberToolStream { SessionId = sessionId, StreamId = Guid.NewGuid(), Connected = true };
            var originalStreamId = marker.StreamId;
            var observation = ToolObservation(admitted);
            observation.SessionId = sessionId;
            observation.StreamId = originalStreamId;
            db.AddRange(marker, observation);
            await db.SaveChangesAsync();

            await RejectAsync(db, "INSERT INTO \"MemberToolStreams\" SELECT * FROM \"MemberToolStreams\"",
                "PK_MemberToolStreams");
            await RejectAsync(db, """
                INSERT INTO "MemberToolStreams" ("SessionId", "StreamId", "Connected")
                    VALUES (replace(gen_random_uuid()::text, '-', ''), gen_random_uuid(), true)
                """, "FK_MemberToolStreams_MemberSessionReceipts_SessionId");
            await RejectAsync(db, """
                UPDATE "MemberToolStreams" SET "SessionId" = repeat('A', 32)
                """, "MemberToolStreamIdentity");
            await RejectAsync(db, """
                UPDATE "MemberToolStreams" SET "StreamId" = '00000000-0000-0000-0000-000000000000'
                """, "MemberToolStreamIdentity");

            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = """
                    SELECT pg_get_constraintdef(oid) FROM pg_constraint
                    WHERE conrelid = '"MemberToolStreams"'::regclass AND contype = 'f'
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("FOREIGN KEY (\"SessionId\") REFERENCES \"MemberSessionReceipts\"(\"SessionId\") ON DELETE CASCADE",
                    reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }
            await db.Database.CloseConnectionAsync();

            marker.Connected = false;
            marker.StreamId = Guid.NewGuid();
            await db.SaveChangesAsync();
            await RejectAsync(db, "DELETE FROM \"MemberSessionReceipts\"", "MemberSessionReceiptMonotone");

            await using var fresh = factory.CreateDbContext();
            var disconnected = await fresh.Set<MemberToolStream>().SingleAsync();
            Assert.Equal(marker.StreamId, disconnected.StreamId);
            Assert.False(disconnected.Connected);
            Assert.Equal(originalStreamId, await fresh.Set<MemberToolObservation>().Select(x => x.StreamId).SingleAsync());
            Assert.Equal(sessionId, await fresh.Set<MemberSessionReceipt>().Select(x => x.SessionId).SingleAsync());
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
