using Korat.Domain;
using Korat.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using UserId = Korat.Domain.Auth.UserId;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string Baseline = "20261214110338_AddMemberServiceRequests";
    private const string Migration = "20261214123023_AddMemberActivations";
    private const string ProofMigration = "20261214141838_AddMemberConsentProofs";
    private const string RecoveryMigration = "20261214190637_AddMemberInvalidationProgress";
    private const string OpeningMigration = "20261214210412_AddMemberOpenIntents";
    private const string ReceiptMigration = "20261214213104_AddMemberSessionReceipts";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(9_816_560, 9_816_560)]
    [InlineData(9_816_568, 9_816_560)]
    [InlineData(9_999_999, 9_999_990)]
    public void SessionEndTruncatesToPostgresMicrosecondPrecision(long elapsedTicks, long expectedTicks)
    {
        var endedAt = EfMetadataRepository.TruncateToMicroseconds(Now.AddTicks(elapsedTicks));

        Assert.Equal(Now.AddTicks(expectedTicks), endedAt);
    }

    [SkippableFact]
    public Task SessionReceiptMigrationDoesNotInferAcceptanceAndRefusesToLoseAnyReceipt() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(OpeningMigration);
            var active = AddActivation(db, "service");
            var handle = HandleIntent(active.Activation, 'A');
            var id = SessionId.New().Value;
            db.AddRange(handle, BackendIntent(handle.Handle, id), BackendIntent(handle.Handle, SessionId.New().Value),
                new SessionRecord
                {
                    Id = id, GrantId = active.Grant.Id, ConsumerId = handle.ConsumerId,
                    SpaceId = active.Grant.SpaceId, McpServerId = active.Grant.McpServerId,
                    Status = SessionStatus.Active, StartedAt = Now
                });
            await db.SaveChangesAsync();

            await db.Database.OpenConnectionAsync();
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = migrator.GenerateScript(OpeningMigration, ReceiptMigration);
                await command.ExecuteNonQueryAsync();
                Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync());
                command.CommandText = migrator.GenerateScript(ReceiptMigration, OpeningMigration);
                await command.ExecuteNonQueryAsync();
            }
            await db.Database.CloseConnectionAsync();
            Assert.Equal(OpeningMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await migrator.MigrateAsync(ReceiptMigration);
            Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync());
            Assert.Equal(2, await db.Set<MemberBackendIntent>().CountAsync());
            Assert.Equal(id, await db.Sessions.Select(x => x.Id).SingleAsync());

            await AddOriginalSessionReceiptAsync(db, id);
            var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(OpeningMigration));
            Assert.Contains("Preserve member session receipts", error.MessageText);
            await using var check = factory.CreateDbContext();
            Assert.Equal(ReceiptMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            var preserved = await check.Set<MemberSessionReceipt>().Select(r => new { r.SessionId, r.Sealed }).SingleAsync();
            Assert.Equal(id, preserved.SessionId);
            Assert.False(preserved.Sealed);
        });

    // Exercise the original two-column contract before the HTTP execution migration.
    private static async Task AddOriginalSessionReceiptAsync(KoratDbContext db, string id) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed") VALUES ({id}, FALSE)
            """));

    [SkippableFact]
    public Task SessionReceiptsRequireAReservedIdAndRemainSealedInEitherDeliveryOrder() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var handle = HandleIntent(AddActivation(db, "first").Activation, 'A');
            var opened = SessionId.New().Value;
            var closed = SessionId.New().Value;
            var spare = new string('f', 32);
            db.AddRange(handle, BackendIntent(handle.Handle, opened), BackendIntent(handle.Handle, closed),
                BackendIntent(handle.Handle, spare));
            await db.SaveChangesAsync();

            async Task RejectOpenAsync(string id, string constraint)
            {
                await using var writer = factory.CreateDbContext();
                writer.Add(new MemberSessionReceipt { SessionId = id });
                var failure = await Assert.ThrowsAsync<DbUpdateException>(() => writer.SaveChangesAsync());
                Assert.Equal(constraint, Assert.IsType<PostgresException>(failure.InnerException).ConstraintName);
            }

            Task<int> CloseAsync(string id) => db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed") VALUES ({id}, true)
                ON CONFLICT ("SessionId") DO UPDATE SET "Sealed" = true
                """);

            await RejectOpenAsync(SessionId.New().Value, "FK_MemberSessionReceipts_MemberBackendIntents_SessionId");
            db.Add(new MemberSessionReceipt { SessionId = opened });
            await db.SaveChangesAsync();
            Assert.False(await db.Set<MemberSessionReceipt>().Select(x => x.Sealed).SingleAsync());
            await RejectOpenAsync(opened, "PK_MemberSessionReceipts");
            await RejectAsync(db, """UPDATE "MemberSessionReceipts" SET "SessionId" = repeat('f', 32)""",
                "MemberSessionReceiptMonotone");
            foreach (var id in new[] { opened, closed })
            {
                Assert.Equal(1, await CloseAsync(id));
                Assert.Equal(1, await CloseAsync(id));
                await RejectOpenAsync(id, "PK_MemberSessionReceipts");
            }
            await RejectAsync(db, """UPDATE "MemberSessionReceipts" SET "Sealed" = false""", "MemberSessionReceiptMonotone");
            await RejectAsync(db, """DELETE FROM "MemberSessionReceipts" """, "MemberSessionReceiptMonotone");
            // Reach the receipt guard even with a dependent publisher stop table.
            await RejectAsync(db, """TRUNCATE "MemberSessionReceipts" CASCADE""", "MemberSessionReceiptMonotone");
            await using var check = factory.CreateDbContext();
            var receipts = await check.Set<MemberSessionReceipt>().ToDictionaryAsync(r => r.SessionId);
            Assert.Equal(2, receipts.Count);
            Assert.True(receipts[opened].Sealed);
            Assert.True(receipts[closed].Sealed);
            Assert.False(await check.Sessions.AnyAsync());
        });

    [SkippableFact]
    public Task OpeningMigrationReappliesWithoutInventingAttemptsAndPreservesChildlessHandles() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(RecoveryMigration);
            var active = AddActivation(db, "active");
            var retired = AddActivation(db, "retired", revoked: true);
            await db.SaveChangesAsync();

            // Exercise the deployable SQL, including the custom trigger and its rollback.
            await db.Database.OpenConnectionAsync();
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = migrator.GenerateScript(RecoveryMigration, OpeningMigration);
                await command.ExecuteNonQueryAsync();
                command.CommandText = migrator.GenerateScript(OpeningMigration, RecoveryMigration);
                await command.ExecuteNonQueryAsync();
            }
            await db.Database.CloseConnectionAsync();
            Assert.Equal(RecoveryMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await migrator.MigrateAsync(OpeningMigration);
            Assert.False(await db.Set<MemberHandleIntent>().AnyAsync());
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync());
            Assert.Equal(retired.Activation.Id,
                await db.Set<MemberInvalidationProgress>().Select(x => x.ActivationId).SingleAsync());

            var handle = HandleIntent(active.Activation, 'A');
            db.Add(handle);
            await db.SaveChangesAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(RecoveryMigration));
            Assert.Contains("Preserve member opening attempts", error.MessageText);
            await using var check = factory.CreateDbContext();
            Assert.Equal(OpeningMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(handle.Handle, await check.Set<MemberHandleIntent>().Select(x => x.Handle).SingleAsync());
            Assert.False(await check.Set<MemberBackendIntent>().AnyAsync());
        });

    [SkippableFact]
    public Task OpeningAttemptsRequireTheExactGrantAndParentAndCannotBeReboundOrErased() =>
        CheckOpeningStorageAsync(issuedBeforeCoverage: true);

    [SkippableFact]
    public Task OpeningCoverageSurvivesRetirementAndStopsRollbackBeforeTheOlderOpeningGuard() =>
        CheckOpeningStorageAsync(issuedBeforeCoverage: false);

    private static Task CheckOpeningStorageAsync(bool issuedBeforeCoverage) =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            if (issuedBeforeCoverage)
                await db.GetService<IMigrator>().MigrateAsync("20261216083716_AddMemberTransferAttempts");
            else
                await db.Database.MigrateAsync();
            var first = AddActivation(db, "first");
            var second = AddActivation(db, "second");
            var handle = HandleIntent(first.Activation, 'A');
            var other = HandleIntent(second.Activation, 'B');
            var session = SessionId.New().Value;
            db.AddRange(handle, other, BackendIntent(handle.Handle, session),
                BackendIntent(handle.Handle, SessionId.New().Value),
                BackendIntent(other.Handle, SessionId.New().Value, "Stdio", NodeId.New().Value));
            await db.SaveChangesAsync();
            if (issuedBeforeCoverage) await db.Database.MigrateAsync();
            Assert.False(await db.Sessions.AnyAsync());

            async Task RejectInsertAsync(object row, string constraint)
            {
                await using var writer = factory.CreateDbContext();
                writer.Add(row);
                var error = await Assert.ThrowsAsync<DbUpdateException>(() => writer.SaveChangesAsync());
                Assert.Equal(constraint, Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
            }

            await RejectInsertAsync(HandleIntent(first.Activation, 'C', second.Activation.GrantId),
                "FK_MemberHandleIntents_MemberActivations_ActivationId_GrantId");
            await RejectInsertAsync(BackendIntent(new string('C', 32), SessionId.New().Value),
                "FK_MemberBackendIntents_MemberHandleIntents_Handle");
            await RejectInsertAsync(HandleIntent(second.Activation, 'A'), "PK_MemberHandleIntents");
            await RejectInsertAsync(BackendIntent(other.Handle, session), "PK_MemberBackendIntents");
            await RejectInsertAsync(HandleIntent(first.Activation, 'a'), "MemberHandleIntentIdentity");
            await RejectInsertAsync(BackendIntent(handle.Handle, new string('F', 32)), "MemberBackendIntentTarget");
            await RejectInsertAsync(BackendIntent(handle.Handle, SessionId.New().Value, "Stdio"),
                "MemberBackendIntentTarget");
            await RejectInsertAsync(BackendIntent(handle.Handle, SessionId.New().Value, "http_cloud", NodeId.New().Value),
                "MemberBackendIntentTarget");

            await RejectAsync(db, """UPDATE "MemberHandleIntents" SET "Stamp" = repeat('F', 64)""",
                "MemberOpenIntentAppendOnly");
            await RejectAsync(db, """UPDATE "MemberBackendIntents" SET "Handle" = repeat('B', 32)""",
                "MemberOpenIntentAppendOnly");
            await RejectAsync(db, """DELETE FROM "MemberBackendIntents" """, "MemberOpenIntentAppendOnly");
            await RejectAsync(db, """DELETE FROM "MemberHandleIntents" """, "MemberOpenIntentAppendOnly");
            await RejectAsync(db, """TRUNCATE "MemberHandleIntents" CASCADE""", "MemberOpenIntentAppendOnly");

            Revoke(first.Activation, first.Grant);
            first.Activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            await RejectInsertAsync(HandleIntent(second.Activation, 'A'), "PK_MemberHandleIntents");
            await RejectInsertAsync(BackendIntent(other.Handle, session), "PK_MemberBackendIntents");
            if (issuedBeforeCoverage)
                Assert.Empty(await db.Set<MemberOpeningCoverage>().ToListAsync());
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                db.GetService<IMigrator>().MigrateAsync(RecoveryMigration));
            Assert.Contains(issuedBeforeCoverage
                ? "Preserve member opening attempts"
                : "Preserve member opening coverage", failure.MessageText);
            await using var check = factory.CreateDbContext();
            // EF may have already removed the empty table before reaching
            // the older opening-attempt guard.
            if (issuedBeforeCoverage)
                Assert.DoesNotContain("20261216092700_AddMemberOpeningCoverage",
                    await check.Database.GetAppliedMigrationsAsync());
            else
            {
                var history = await check.Set<MemberOpeningCoverage>().ToListAsync();
                Assert.Equal(2, history.Count);
                Assert.All(history, c => Assert.Equal(1L, c.HandleCount));
                var kept = history.Single(c => c.ActivationId == first.Activation.Id);
                Assert.Equal((first.Grant.Id, handle.ActivationVersion), (kept.GrantId, kept.ActivationVersion));
            }
            var original = await check.Set<MemberHandleIntent>().SingleAsync(x => x.ActivationId == first.Activation.Id);
            Assert.Equal(handle.Stamp, original.Stamp);
            Assert.Equal(handle.ActivationVersion, original.ActivationVersion);
            Assert.NotEqual(first.Activation.Version, original.ActivationVersion);
            Assert.Equal(2, await check.Set<MemberBackendIntent>().CountAsync(x => x.Handle == original.Handle));
            Assert.Equal(original.Handle, await check.Set<MemberBackendIntent>()
                .Where(x => x.SessionId == session).Select(x => x.Handle).SingleAsync());
            Assert.Equal(first.Activation.Id,
                await check.Set<MemberInvalidationProgress>().Select(x => x.ActivationId).SingleAsync());
        });

    private static MemberHandleIntent HandleIntent(MemberActivation activation, char digit, string? grant = null) =>
        new()
        {
            Handle = new string(digit, 32), ActivationId = activation.Id, GrantId = grant ?? activation.GrantId,
            ActivationVersion = activation.Version, Stamp = new string('D', 64), ConsumerId = "consumer", CreatedAt = Now
        };

    private static MemberBackendIntent BackendIntent(string handle, string session, string transport = "http_cloud",
        string publisher = "") => new()
    {
        Handle = handle, SessionId = session, ExecutionBinding = Guid.NewGuid(), Transport = transport,
        DefinitionDigest = McpServerDefinition.Digest(transport, "", "", null, null, null),
        PublisherNodeId = publisher, CreatedAt = Now
    };

    [SkippableFact]
    public Task ProofMigrationPreservesHistoricalReceiptsAndRefusesToDiscardProofs() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Migration);
            var request = Request("service");
            var legacy = Receipt(request, request.ConsentRevision);
            db.Add(legacy);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await migrator.MigrateAsync(ProofMigration);
            await migrator.MigrateAsync(Migration);
            await migrator.MigrateAsync(ProofMigration);
            Assert.False(await db.Set<MemberConsentProof>().AnyAsync());
            var preserved = await db.Set<MemberConsentDecision>().SingleAsync();
            Assert.Equal(legacy.AttemptId, preserved.AttemptId);
            Assert.Equal(legacy.Revision, preserved.Revision);
            Assert.Equal(legacy.RequestDigest, preserved.RequestDigest);

            var current = Receipt(request, Guid.NewGuid());
            var proof = Proof(current);
            db.AddRange(current, proof);
            await db.SaveChangesAsync();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(Migration));
            Assert.Contains("Preserve member consent proofs", failure.MessageText);
            await using var check = factory.CreateDbContext();
            Assert.Equal(ProofMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(2, await check.Set<MemberConsentDecision>().CountAsync());
            var stored = await check.Set<MemberConsentProof>().SingleAsync();
            Assert.Equal(current.AttemptId, stored.AttemptId);
            Assert.Equal(proof.StateDigest, stored.StateDigest);
            Assert.Equal(proof.ChallengeDigest, stored.ChallengeDigest);
        });

    [SkippableFact]
    public Task ProofsRequireOneReceiptAndTwoUppercaseDigestsButAllowRepeatedDigests() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var request = Request("service");
            var first = Receipt(request, request.ConsentRevision);
            var second = Receipt(request, Guid.NewGuid());
            db.AddRange(first, Proof(first), second, Proof(second));
            await db.SaveChangesAsync();
            Assert.Equal(2, await db.Set<MemberConsentProof>().CountAsync());
            await RejectAsync(db, """
                INSERT INTO "MemberConsentProofs" SELECT * FROM "MemberConsentProofs" LIMIT 1
                """, "PK_MemberConsentProofs");
            await RejectAsync(db, """
                UPDATE "MemberConsentProofs" SET "AttemptId" = gen_random_uuid()
                """, "FK_MemberConsentProofs_MemberConsentDecisions_AttemptId");
            await RejectAsync(db, """DELETE FROM "MemberConsentDecisions" """,
                "FK_MemberConsentProofs_MemberConsentDecisions_AttemptId");
            foreach (var malformed in new[] { null, new string('A', 63), new string('a', 64), new string('G', 64), new string('F', 65) })
            {
                var expected = malformed?.Length switch
                {
                    null => PostgresErrorCodes.NotNullViolation,
                    > 64 => PostgresErrorCodes.StringDataRightTruncation,
                    _ => PostgresErrorCodes.CheckViolation
                };
                var state = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
                    $"""UPDATE "MemberConsentProofs" SET "StateDigest" = {malformed}"""));
                var challenge = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
                    $"""UPDATE "MemberConsentProofs" SET "ChallengeDigest" = {malformed}"""));
                Assert.Equal(expected, state.SqlState);
                Assert.Equal(expected, challenge.SqlState);
            }
        });

    [SkippableFact]
    public Task MigrationPreservesOldOwnerDuplicatesAndRefusesToLoseRevokedHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Baseline);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Grants" ("Id", "SpaceId", "AgentClientId", "McpServerId", "Status",
                    "ApprovedDefinitionDigest", "ApprovedByUserId", "ApprovedAt")
                SELECT id, 'space', 'consumer', 'service', 'Active', 'digest', 'owner', now()
                FROM (VALUES ('legacy-a'), ('legacy-b')) AS old(id)
                """);
            var request = Request("service");
            db.AddRange(request, Receipt(request, request.ConsentRevision));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await migrator.MigrateAsync(Migration);
            await migrator.MigrateAsync(Baseline);
            await migrator.MigrateAsync(Migration);

            var repository = new EfMetadataRepository(factory);
            var legacy = await repository.ListGrantsAsync(new("space"));
            Assert.Equal(["legacy-a", "legacy-b"], legacy.Select(g => g.Id.Value).Order().ToArray());
            Assert.All(legacy, row => Assert.Equal("digest", row.ApprovedDefinitionDigest));
            Assert.Equal(request.ConsentRevision, (await db.Set<MemberConsentDecision>().SingleAsync()).Revision);
            Assert.Equal(request.Version, (await db.Set<MemberServiceRequest>().SingleAsync()).Version);

            var activation = Activation(request);
            var grant = GrantRow(request, activation);
            db.AddRange(activation, grant, Receipt(request, activation.ConsentRevision));
            await db.SaveChangesAsync();
            await RejectAsync(db, """UPDATE "MemberActivations" SET "InvalidationCompletedAt" = "IssuedAt" """,
                "MemberActivationInvalidation");
            activation.RevokedAt = grant.RevokedAt = Now.AddMinutes(2);
            activation.RevocationReason = "withdrawn";
            grant.Status = GrantStatus.Revoked;
            await db.SaveChangesAsync();
            await RejectAsync(db, """UPDATE "MemberActivations" SET "InvalidationCompletedAt" = "IssuedAt" """,
                "MemberActivationInvalidation");
            activation.InvalidationCompletedAt = Now.AddMinutes(3);
            await db.SaveChangesAsync();

            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(Baseline));
            Assert.Contains("Preserve member activation history", failure.MessageText);
            await using var check = factory.CreateDbContext();
            Assert.Equal(Migration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(activation.InvalidationCompletedAt,
                (await check.Set<MemberActivation>().SingleAsync()).InvalidationCompletedAt);
            Assert.Equal(2, await check.Set<MemberConsentDecision>().CountAsync());
            Assert.Equal(2, (await repository.ListGrantsAsync(new("space"))).Count);
            Assert.Equal(GrantStatus.Revoked, (await check.Grants.SingleAsync(g => g.MemberActivationId != null)).Status);
        });

    [SkippableFact]
    public Task ConstraintsRejectOrphansSwapsAndReuseEvenAfterRevocation() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var first = Request("first");
            var second = Request("second");
            var a = Activation(first);
            var b = Activation(second);

            // The grant is required at COMMIT, after a successful intermediate
            // SaveChanges. Even the otherwise valid new receipt must disappear.
            await using (var staging = factory.CreateDbContext())
            await using (var tx = await staging.Database.BeginTransactionAsync())
            {
                staging.AddRange(first, Receipt(first, first.ConsentRevision), Receipt(first, a.ConsentRevision), a);
                await staging.SaveChangesAsync();
                Assert.True(await staging.Set<MemberActivation>().AnyAsync());
                var failure = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
                Assert.Equal("FK_MemberActivations_Grants", failure.ConstraintName);
            }
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());

            var grant = GrantRow(first, a);
            db.AddRange(first, Receipt(first, first.ConsentRevision), Receipt(first, a.ConsentRevision), a, grant,
                second, Receipt(second, second.ConsentRevision), Receipt(second, b.ConsentRevision), b, GrantRow(second, b));
            await db.SaveChangesAsync();
            await RejectAsync(db, """UPDATE "Grants" SET "McpServerId" = 'first' WHERE "McpServerId" = 'second' """,
                "UX_Grants_ActiveMember");
            await RejectAsync(db, """UPDATE "Grants" SET "MemberActivationId" = NULL""", "FK_MemberActivations_Grants");
            await RejectAsync(db, """UPDATE "Grants" SET "CreatedFromAccessRequestId" = 'legacy' """, "MemberGrantOrigin");
            await RejectAsync(db, """DELETE FROM "Grants" """, "FK_MemberActivations_Grants");
            await RejectAsync(db, """DELETE FROM "MemberServiceRequests" """,
                "FK_MemberActivations_MemberServiceRequests_RequestId");
            await RejectAsync(db, """DELETE FROM "MemberConsentDecisions" """,
                "FK_MemberActivations_MemberConsentDecisions_ConsentRevision");
            var swap = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
                $"""UPDATE "Grants" SET "MemberActivationId" = {a.Id} WHERE "Id" = {b.GrantId}"""));
            Assert.Equal("FK_Grants_MemberActivations_MemberActivationId_Id", swap.ConstraintName);

            a.RevokedAt = grant.RevokedAt = Now.AddMinutes(2);
            a.RevocationReason = "withdrawn";
            grant.Status = GrantStatus.Revoked;
            await db.SaveChangesAsync();
            foreach (var field in new[] { "RequestId", "ConsentRevision", "GrantId", "AuthorizationId" })
            {
                var duplicate = $"""
                    UPDATE "MemberActivations" AS target SET "{field}" = source."{field}"
                    FROM "MemberActivations" AS source WHERE target."RevokedAt" IS NULL AND source."RevokedAt" IS NOT NULL
                    """;
                await RejectAsync(db, duplicate, $"IX_MemberActivations_{field}");
            }
        });

    [SkippableFact]
    public Task LegacyRepositoryCannotReadOrReplaceAMemberGrantOrCountItAsAnOwnerDuplicate() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var target = Request("service");
            var activation = Activation(target);
            db.AddRange(target, Receipt(target, target.ConsentRevision), Receipt(target, activation.ConsentRevision),
                activation, GrantRow(target, activation));
            await db.SaveChangesAsync();
            var repository = new EfMetadataRepository(factory);
            var owner = new Grant
            {
                Id = GrantId.New(), SpaceId = new("space"), ConsumerId = new("consumer"), McpServerId = new("service"),
                ApprovedAt = Now, ApprovedByUserId = UserId.New()
            };
            Assert.Null(await repository.GetGrantAsync(new(activation.GrantId)));
            Assert.Null(await repository.GetActiveGrantAsync(owner.SpaceId, owner.ConsumerId, owner.McpServerId));
            Assert.Empty(await repository.ListGrantsAsync(owner.SpaceId));
            await Assert.ThrowsAsync<KoratDomainException>(() => repository.UpsertGrantAsync(new Grant
                { Id = new(activation.GrantId), Status = GrantStatus.Revoked }));
            // Even a detached legacy update by ID must match the original
            // discriminator in SQL. A status-only write cannot strip or alter it.
            await using (var stale = factory.CreateDbContext())
            {
                var detached = new GrantRecord { Id = activation.GrantId, Status = GrantStatus.Active };
                stale.Attach(detached);
                detached.Status = GrantStatus.Revoked;
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
            }

            var request = new AccessRequest
            {
                Id = AccessRequestId.New(), SpaceId = owner.SpaceId, ConsumerId = owner.ConsumerId,
                McpServerId = owner.McpServerId, PublisherNodeId = NodeId.New(), RequestedByNodeId = NodeId.New(),
                RequestedAt = Now
            };
            StateTransitions.ApproveAccessRequest(request, owner.ApprovedByUserId, Now);
            await repository.ApproveAccessRequestAsync(request, owner);
            Assert.Equal(owner.Id, (await repository.GetActiveGrantAsync(owner.SpaceId, owner.ConsumerId, owner.McpServerId))!.Id);
            Assert.Equal(owner.Id, Assert.Single(await repository.ListGrantsAsync(owner.SpaceId)).Id);
            await Assert.ThrowsAsync<KoratDomainException>(() => repository.ApproveAccessRequestAsync(request, owner));
            owner.Status = GrantStatus.Revoked;
            await repository.UpsertGrantAsync(owner);
            Assert.Null(await repository.GetActiveGrantAsync(owner.SpaceId, owner.ConsumerId, owner.McpServerId));
            var untouched = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == activation.GrantId);
            Assert.Equal(GrantStatus.Active, untouched.Status);
            Assert.Equal(activation.Id, untouched.MemberActivationId);
        });

    [SkippableFact]
    public Task RecoveryMigrationChecksTheSessionIndexOnRetryWithoutReplacingOtherIndexes() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ProofMigration);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE INDEX "IX_Sessions_GrantId_Id" ON "Sessions" ("Id", "GrantId")
                """);
            var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
            Assert.Contains("Inspect invalid or unexpected IX_Sessions_GrantId_Id", error.MessageText);
            Assert.Equal(ProofMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            var original = await db.Database.SqlQueryRaw<string>("""
                SELECT pg_get_indexdef('"IX_Sessions_GrantId_Id"'::regclass, 1, false) AS "Value"
                """).SingleAsync();
            Assert.Equal("\"Id\"", original);

            // A timed-out concurrent build can leave the right definition
            // in pg_index, but the planner cannot use that index.
            await db.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_Sessions_GrantId_Id" """);
            await using (var writer = factory.CreateDbContext())
            await using (var tx = await writer.Database.BeginTransactionAsync())
            {
                await writer.Database.ExecuteSqlRawAsync("""LOCK TABLE "Sessions" IN ROW EXCLUSIVE MODE""");
                await using var builder = factory.CreateDbContext();
                await builder.Database.OpenConnectionAsync();
                await builder.Database.ExecuteSqlRawAsync("SET SESSION lock_timeout = '200ms'");
                var timeout = await Assert.ThrowsAsync<PostgresException>(() => builder.Database.ExecuteSqlRawAsync("""
                    CREATE INDEX CONCURRENTLY "IX_Sessions_GrantId_Id" ON "Sessions" ("GrantId", "Id")
                    """));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, timeout.SqlState);
            }
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT indisvalid AS "Value" FROM pg_index WHERE indexrelid = '"IX_Sessions_GrantId_Id"'::regclass
                """).SingleAsync());
            var invalid = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
            Assert.Contains("Inspect invalid or unexpected IX_Sessions_GrantId_Id", invalid.MessageText);

            // Simulate a prior run that finished the concurrent build but
            // interrupted before the transactional changes were committed.
            await db.Database.ExecuteSqlRawAsync("""
                DROP INDEX "IX_Sessions_GrantId_Id";
                CREATE INDEX "IX_Sessions_GrantId_Id" ON "Sessions" ("GrantId", "Id")
                """);
            await migrator.MigrateAsync();
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
        });

    [SkippableFact]
    public Task RecoveryMigrationRebuildsOnlyPendingWorkWithoutRewritingHistory() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ProofMigration);
            var first = AddActivation(db, "first", revoked: true);
            var second = AddActivation(db, "second", revoked: true, organizationId: first.OrganizationId);
            var other = AddActivation(db, "other", revoked: true);
            var active = AddActivation(db, "active");
            var completed = AddActivation(db, "completed", revoked: true);
            completed.Activation.InvalidationCompletedAt = Now.AddMinutes(3);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await migrator.MigrateAsync();
            var work = db.Set<MemberInvalidationProgress>();
            var schedules = db.Set<MemberInvalidationSchedule>();
            Assert.Equal(2, await schedules.CountAsync());
            var queued = await work.AsNoTracking().ToDictionaryAsync(x => x.ActivationId);
            Assert.Equal(3, queued.Count);
            foreach (var target in new[] { first, second, other })
                Assert.Equal(target.OrganizationId, queued[target.Activation.Id].OrganizationId);

            // Lose a checkpoint on rollback, then revoke another grant with
            // the previous schema. Both must be recoverable on re-upgrade.
            await work.Where(x => x.ActivationId == first.Activation.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RegistryAfter, 42L).SetProperty(x => x.ClaimId, Guid.NewGuid()));
            await migrator.MigrateAsync(ProofMigration);
            db.Attach(active.Activation);
            db.Attach(active.Grant);
            Revoke(active.Activation, active.Grant);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await migrator.MigrateAsync();
            Assert.Equal(3, await schedules.CountAsync());
            var rebuilt = await work.AsNoTracking().ToDictionaryAsync(x => x.ActivationId);
            Assert.Equal(4, rebuilt.Count);
            foreach (var target in new[] { first, second, other, active })
            {
                var item = rebuilt[target.Activation.Id];
                Assert.Equal(target.OrganizationId, item.OrganizationId);
                Assert.Null(item.ClaimId);
                Assert.Equal(0, item.RegistryAfter);
                Assert.False(item.RegistryDone || item.BackendDone || item.BackendNext);
            }

            var indexes = await db.Database.SqlQueryRaw<string>("""
                SELECT t.relname || ':' || string_agg(a.attname, ',' ORDER BY k.n) AS "Value"
                FROM pg_index i
                JOIN pg_class t ON t.oid = i.indrelid
                CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, n)
                JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
                WHERE t.relname IN ('Sessions', 'MemberInvalidationSchedules', 'MemberInvalidationProgress',
                    'MemberHandleIntents', 'MemberBackendIntents')
                    AND i.indisvalid AND i.indisready AND i.indpred IS NULL
                GROUP BY t.relname, i.indexrelid
                """).ToListAsync();
            Assert.Contains("MemberHandleIntents:ActivationId,Handle", indexes);
            Assert.Contains("MemberBackendIntents:Handle,SessionId", indexes);
            Assert.Contains("Sessions:GrantId,Id", indexes);
            Assert.Contains("MemberInvalidationSchedules:DueAt,OrganizationId", indexes);
            Assert.Contains("MemberInvalidationProgress:OrganizationId,DueAt,ActivationId", indexes);

            var history = await db.Set<MemberActivation>().ToDictionaryAsync(x => x.Id);
            var grants = await db.Grants.ToDictionaryAsync(x => x.Id);
            foreach (var target in new[] { first, second, other, active, completed })
            {
                var saved = history[target.Activation.Id];
                Assert.Equal(target.Activation.RevokedAt, saved.RevokedAt);
                Assert.Equal(target.Activation.Version, saved.Version);
                Assert.Equal(target.Activation.InvalidationCompletedAt, saved.InvalidationCompletedAt);
                Assert.Equal(target.Grant.Id, saved.GrantId);
                Assert.Equal(GrantStatus.Revoked, grants[saved.GrantId].Status);
                Assert.Equal(saved.RevokedAt, grants[saved.GrantId].RevokedAt);
            }
        });

    [SkippableFact]
    public Task RevocationAndEnqueueAreAtomicAndNewWorkDoesNotResetAnExistingClaim() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var first = AddActivation(db, "first");
            await db.SaveChangesAsync();
            var work = db.Set<MemberInvalidationProgress>();
            var schedules = db.Set<MemberInvalidationSchedule>();
            Assert.False(await work.AnyAsync());
            Assert.False(await schedules.AnyAsync());

            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Revoke(first.Activation, first.Grant);
                await db.SaveChangesAsync();
                Assert.Equal(first.Activation.Id, await work.Select(x => x.ActivationId).SingleAsync());
                Assert.Equal(first.OrganizationId, await schedules.Select(x => x.OrganizationId).SingleAsync());
                await tx.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.False(await work.AnyAsync());
            Assert.False(await schedules.AnyAsync());
            var activation = await db.Set<MemberActivation>().SingleAsync();
            Assert.Null(activation.RevokedAt);
            Revoke(activation, await db.Grants.SingleAsync());
            await db.SaveChangesAsync();
            var item = await work.SingleAsync();
            var schedule = await schedules.SingleAsync();
            var lease = item.DueAt.AddHours(1);
            var claim = Guid.NewGuid();
            item.DueAt = schedule.DueAt = lease;
            item.ClaimId = claim;
            item.BackendAfter = "cursor";
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await db.Database.ExecuteSqlRawAsync("""
                UPDATE "MemberActivations" SET "RevokedAt" = "RevokedAt"
                """);
            Assert.Equal(lease, await schedules.Select(x => x.DueAt).SingleAsync());
            var second = AddActivation(db, "second", revoked: true, organizationId: first.OrganizationId);
            await db.SaveChangesAsync();
            var due = await schedules.Select(x => x.DueAt).SingleAsync();
            Assert.True(due < lease);
            Assert.Equal(due, (await work.SingleAsync(x => x.ActivationId == second.Activation.Id)).DueAt);
            var previous = await work.SingleAsync(x => x.ActivationId == activation.Id);
            Assert.Equal(claim, previous.ClaimId);
            Assert.Equal(lease, previous.DueAt);
            Assert.Equal("cursor", previous.BackendAfter);
            await RejectAsync(db, """
                INSERT INTO "MemberInvalidationProgress" SELECT * FROM "MemberInvalidationProgress" LIMIT 1
                """, "PK_MemberInvalidationProgress");

            await using var competitor = factory.CreateDbContext();
            var replacement = await competitor.Set<MemberInvalidationProgress>().SingleAsync(x => x.ActivationId == activation.Id);
            replacement.ClaimId = Guid.NewGuid();
            await competitor.SaveChangesAsync();
            previous.BackendAfter = "stale";
            previous.ClaimId = null;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
            await competitor.Entry(replacement).ReloadAsync();
            Assert.Equal("cursor", replacement.BackendAfter);
            Assert.NotNull(replacement.ClaimId);
        });

    private static (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) AddActivation(
        KoratDbContext db, string service, bool revoked = false, Guid? organizationId = null)
    {
        var request = Request(service, organizationId);
        var activation = Activation(request);
        var grant = GrantRow(request, activation);
        if (revoked) Revoke(activation, grant);
        db.AddRange(request, Receipt(request, request.ConsentRevision), Receipt(request, activation.ConsentRevision),
            activation, grant);
        return (activation, grant, request.OrganizationId);
    }

    private static void Revoke(MemberActivation activation, GrantRecord grant)
    {
        activation.RevokedAt = grant.RevokedAt = Now.AddMinutes(2);
        activation.RevocationReason = "withdrawn";
        grant.Status = GrantStatus.Revoked;
    }

    private static async Task RejectAsync(KoratDbContext db, string sql, string expected)
    {
        var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
        Assert.Equal(expected, failure.ConstraintName);
    }

    private static MemberServiceRequest Request(string service, Guid? organizationId = null,
        MemberBackendIntent? local = null)
    {
        var owner = Guid.NewGuid();
        return new()
        {
            ConsentRevision = Guid.NewGuid(), Status = "approved", SubmittedAt = Now, ExpiresAt = Now.AddHours(24),
            DecidedBy = owner, OwnerId = owner, DecidedAt = Now, ReviewedVersion = Guid.NewGuid(),
            EmployeeId = Guid.NewGuid(), EmployeeLoginId = Guid.NewGuid(), OrganizationId = organizationId ?? Guid.NewGuid(),
            BindingId = Guid.NewGuid(), AssignmentId = Guid.NewGuid(), SpaceId = "space", ServerId = service,
            MemberGeneration = 1, OwnerGeneration = 1, PublisherGeneration = 1, ReviewerGeneration = 1,
            PublicationId = Guid.NewGuid(), CandidateId = Guid.NewGuid(), DefinitionDigest = local?.DefinitionDigest ?? "digest",
            ExecutionBinding = local?.ExecutionBinding ?? Guid.Empty, Mode = local == null ? "anonymousHttp" : "localProfile",
            ClientId = "client", ApplicationId = "app", ApplicationVersion = "v1",
            Resource = "https://example.invalid/mcp", RedirectDigest = new string('A', 64)
        };
    }

    private static MemberConsentDecision Receipt(MemberServiceRequest request, Guid revision) => new()
    {
        Revision = revision, AttemptId = Guid.NewGuid(), AccountId = request.EmployeeId, LoginId = request.EmployeeLoginId,
        ApplicationId = request.ApplicationId, ApplicationVersion = request.ApplicationVersion, RequestDigest = new string('B', 64),
        DecidedAt = Now, ExpiresAt = Now.AddMinutes(5), Approved = true, OrganizationId = request.OrganizationId,
        SpaceId = request.SpaceId, BindingId = request.BindingId, AssignmentId = request.AssignmentId,
        MemberGeneration = request.MemberGeneration, PublicationId = request.PublicationId, CandidateId = request.CandidateId,
        Fingerprint = new string('C', 64)
    };

    private static MemberConsentProof Proof(MemberConsentDecision receipt) => new()
    {
        AttemptId = receipt.AttemptId, StateDigest = new string('D', 64), ChallengeDigest = new string('0', 64)
    };

    private static MemberActivation Activation(MemberServiceRequest request) => new()
    {
        RequestId = request.Id, ApprovedVersion = request.Version, ConsentRevision = Guid.NewGuid(),
        AssignmentId = request.AssignmentId, AccountId = request.EmployeeId, MemberGeneration = request.MemberGeneration,
        IssuedAt = Now, ExpiresAt = request.ExpiresAt, PathExpiresAt = request.ExpiresAt,
        AuthorizationId = Guid.NewGuid().ToString("N"), GrantId = GrantId.New().Value
    };

    private static GrantRecord GrantRow(MemberServiceRequest request, MemberActivation activation) => new()
    {
        Id = activation.GrantId, MemberActivationId = activation.Id, ConsumerId = "consumer", SpaceId = request.SpaceId,
        McpServerId = request.ServerId, ApprovedByUserId = request.OwnerId.ToString("N"), ApprovedAt = Now,
        ApprovedDefinitionDigest = request.DefinitionDigest, Status = GrantStatus.Active
    };

    private static async Task WithPostgresAsync(Func<Factory, Task> test)
    {
        PostgreSqlContainer? container = null;
        string connection;
        if (Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES_SOCKET") is { } socket)
        {
            Assert.True(Path.IsPathFullyQualified(socket));
            connection = new NpgsqlConnectionStringBuilder
                { Host = socket, Database = "postgres", Username = Environment.UserName, Pooling = false }.ConnectionString;
        }
        else
        {
            try
            {
                container = new PostgreSqlBuilder("postgres:16-alpine").Build();
                await container.StartAsync();
            }
            catch (Exception ex)
            {
                if (container != null) await container.DisposeAsync();
                Skip.If(true, $"Docker unavailable ({ex.GetType().Name})");
                return;
            }
            connection = container.GetConnectionString();
        }

        await using var cleanup = container;
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        var name = "activation_" + Guid.NewGuid().ToString("N");
        await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(
                new NpgsqlConnectionStringBuilder(connection) { Database = name, Pooling = false }.ConnectionString).Options;
            await test(new Factory(options));
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        }
    }

    private sealed class Factory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
    }
}
