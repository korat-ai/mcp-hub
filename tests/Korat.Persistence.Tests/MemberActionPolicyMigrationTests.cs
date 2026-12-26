using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string ActionMigration = "20261226034456_AddMemberActionPolicies";

    [SkippableFact]
    public Task MemberActionPolicyMigrationInitializesOnlyMemberPairsAndAllowsPristineRollback() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ActionMigration);
            Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync());
            await migrator.MigrateAsync(CaptureMigration);
            var first = AddActivation(db, "first");
            var original = db.Entry(db.Set<MemberServiceRequest>().Local.Single());
            original.Property(x => x.SourceRevision).CurrentValue = Guid.NewGuid();
            original.Property(x => x.ExecutionBinding).CurrentValue = Guid.NewGuid();
            first.Grant.ConsumerId = "registered-client";
            AddActivation(db, "archived", revoked: true);
            db.Add(Personal("before"));
            await db.SaveChangesAsync();

            await migrator.MigrateAsync(ActionMigration);
            Assert.False(db.Database.HasPendingModelChanges());
            await AssertCoverageAsync();
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT FROM information_schema.columns
                    WHERE table_schema = current_schema() AND table_name = 'MemberActionPolicies'
                        AND column_default IS NOT NULL) AS "Value"
                """).SingleAsync());

            // The same old writer still creates the pair. The database supplies
            // the policy in its transaction, including when issuance rolls back.
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                var aborted = AddActivation(db, "aborted");
                await db.SaveChangesAsync();
                Assert.True(await db.Set<MemberActionPolicyRecord>().AnyAsync(x => x.ActivationId == aborted.Activation.Id));
                await tx.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            AddActivation(db, "second");
            db.Add(Personal("after"));
            await db.SaveChangesAsync();
            await AssertCoverageAsync();
            Assert.Equal(3, await db.Set<MemberActionPolicyRecord>().CountAsync());

            await migrator.MigrateAsync(CaptureMigration);
            AddActivation(db, "between");
            await db.SaveChangesAsync();
            await migrator.MigrateAsync(ActionMigration);
            await AssertCoverageAsync();
            Assert.Equal(4, await db.Set<MemberActionPolicyRecord>().CountAsync());
            Assert.Equal(2, await db.Grants.CountAsync(g => g.MemberActivationId == null));

            async Task AssertCoverageAsync()
            {
                var grants = await db.Grants.AsNoTracking().Where(x => x.MemberActivationId != null).ToListAsync();
                var activations = await db.Set<MemberActivation>().AsNoTracking().ToDictionaryAsync(x => x.Id);
                var requests = await db.Set<MemberServiceRequest>().AsNoTracking().ToDictionaryAsync(x => x.Id);
                var policies = await db.Set<MemberActionPolicyRecord>().AsNoTracking().ToDictionaryAsync(x => x.ActivationId);
                Assert.Equal(grants.Count, activations.Count);
                Assert.Equal(grants.Count, policies.Count);
                Assert.Equal(grants.Count, policies.Values.Select(x => x.Revision).Distinct().Count());
                Assert.False(await db.Set<MemberActionDecisionReceipt>().AnyAsync());
                foreach (var grant in grants)
                {
                    var activation = activations[grant.MemberActivationId!.Value];
                    var request = requests[activation.RequestId];
                    var policy = policies[activation.Id];
                    Assert.Equal(activation.GrantId, grant.Id);
                    Assert.Equal(grant.Id, policy.GrantId);
                    Assert.Equal(activation.Version, policy.ActivationVersion);
                    Assert.Equal(activation.AccountId, policy.AccountId);
                    Assert.Equal(request.OrganizationId, policy.OrganizationId);
                    Assert.Equal(request.OwnerId, policy.OwnerId);
                    Assert.Equal(request.ClientId, policy.ClientId);
                    Assert.Equal(grant.ConsumerId, policy.ConsumerId);
                    Assert.Equal(request.SpaceId, policy.SpaceId);
                    Assert.Equal(request.ServerId, policy.ServerId);
                    Assert.Equal(request.PublicationId, policy.PublicationId);
                    Assert.Equal(request.SourceRevision, policy.SourceRevision);
                    Assert.Equal(request.ExecutionBinding, policy.ExecutionBinding);
                    Assert.NotEqual(Guid.Empty, policy.Revision);
                    Assert.Equal(1, policy.FormatVersion);
                    Assert.Equal("serviceWide", policy.Mode);
                    Assert.Null(policy.Stamp);
                    Assert.Null(policy.Rules);
                }
            }

            static GrantRecord Personal(string id) => new()
            {
                Id = id, SpaceId = "space", ConsumerId = "consumer", McpServerId = "first",
                Status = GrantStatus.Active, ApprovedAt = Now, ApprovedByUserId = "owner"
            };
        });

    [SkippableFact]
    public Task MemberActionPolicyNeverRepairsAnUninitializedGrantByDowngrade() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionMigration);
            // A legacy UPDATE can satisfy the pair FKs without following issuance.
            // Do not grant a default on that path or allow rollback to erase the gap.
            var request = Request("legacy");
            var activation = Activation(request);
            var grant = GrantRow(request, activation);
            grant.MemberActivationId = null;
            db.Add(grant);
            await db.SaveChangesAsync();
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                db.AddRange(request, Receipt(request, request.ConsentRevision),
                    Receipt(request, activation.ConsentRevision), activation);
                await db.SaveChangesAsync();
                grant.MemberActivationId = activation.Id;
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync());
            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(CaptureMigration));
            Assert.Contains("Preserve member action decisions", failure.MessageText);
            Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync());
        });

    [SkippableFact]
    public Task MemberActionPolicyRejectsMalformedStateOrUnpairedChanges() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionMigration);
            AddActivation(db, "read");
            await db.SaveChangesAsync();
            var initial = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync();
            foreach (var assignment in new[]
            {
                """ "Mode" = 'unknown' """,
                """ "FormatVersion" = 2 """,
                """ "Revision" = '00000000-0000-0000-0000-000000000000' """,
                """ "Stamp" = repeat('a', 64) """,
                """ "Rules" = decode('00000000', 'hex') """,
                """ "Mode" = 'restricted', "Rules" = decode('00000000', 'hex') """,
                """ "Mode" = 'restricted', "Stamp" = repeat('A', 64) """,
                """ "Mode" = 'restricted', "Stamp" = repeat('A', 64), "Rules" = decode('000000', 'hex') """,
                """ "Mode" = 'restricted', "Stamp" = repeat('A', 64), "Rules" = repeat('x', 8588613)::bytea """
            })
                await RejectAsync(db, $"""UPDATE "MemberActionPolicies" SET {assignment}""", "MemberActionPolicyState");

            await RejectAsync(db, """UPDATE "MemberActionPolicies" SET "ClientId" = 'other'""", "MemberActionImmutable");
            await RejectAsync(db, """DELETE FROM "MemberActionPolicies" """, "MemberActionImmutable");
            await RejectAsync(db, """TRUNCATE "MemberActionPolicies" """, "MemberActionImmutable");
            await RejectAsync(db, """
                UPDATE "MemberActionPolicies" SET "Stamp" = repeat('A', 64), "Revision" = gen_random_uuid()
                """, "MemberActionDecisionTransition");
            await RejectAsync(db, """
                INSERT INTO "MemberActionDecisionReceipts" ("OrganizationId", "OwnerId", "OperationId",
                    "ActivationId", "GrantId", "Fingerprint", "PreviousRevision", "Revision", "RecordedAt")
                SELECT "OrganizationId", "OwnerId", gen_random_uuid(), "ActivationId", "GrantId",
                    repeat('A', 64), "Revision", gen_random_uuid(), now() FROM "MemberActionPolicies"
                """, "MemberActionDecisionTransition");
            Assert.Equal(initial.Revision, (await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync()).Revision);
            Assert.False(await db.Set<MemberActionDecisionReceipt>().AnyAsync());
        });

    [SkippableFact]
    public Task MemberActionPolicyTransitionsKeepImmutableReceiptsAndBlockDestructiveRollback() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionMigration);
            AddActivation(db, "release");
            await db.SaveChangesAsync();
            var initial = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync();
            var restricted = Guid.NewGuid();
            await ChangeAsync(restricted, receiptFirst: true, restricted: true);
            var saved = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync();
            Assert.Equal(restricted, saved.Revision);
            Assert.Equal("restricted", saved.Mode);
            Assert.Equal(new byte[4], saved.Rules);
            await RejectChangeAsync(initial.Revision);
            await RejectChangeAsync(Guid.NewGuid(), wrongOwner: true);
            await RejectChangeAsync(Guid.NewGuid(), omitStamp: true);
            Assert.Equal(restricted, (await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync()).Revision);
            Assert.Equal(1, await db.Set<MemberActionDecisionReceipt>().CountAsync());

            var restored = Guid.NewGuid();
            await ChangeAsync(restored);
            await RejectAsync(db, """DELETE FROM "MemberActionDecisionReceipts" """, "MemberActionImmutable");
            await RejectAsync(db, """TRUNCATE "MemberActionDecisionReceipts" """, "MemberActionImmutable");
            await RejectAsync(db, """
                UPDATE "MemberActionDecisionReceipts" SET "Fingerprint" = repeat('B', 64)
                """, "MemberActionImmutable");

            // Even an explicit return to service-wide has history to preserve.
            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(CaptureMigration));
            Assert.Contains("Preserve member action decisions", failure.MessageText);
            await using var check = factory.CreateDbContext();
            Assert.Equal(ActionMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            var current = await check.Set<MemberActionPolicyRecord>().SingleAsync();
            Assert.Equal(restored, current.Revision);
            Assert.Equal("serviceWide", current.Mode);
            Assert.Null(current.Rules);
            var history = await check.Set<MemberActionDecisionReceipt>().ToDictionaryAsync(d => d.Revision);
            Assert.Equal(2, history.Count);
            Assert.Equal(initial.Revision, history[restricted].PreviousRevision);
            Assert.Equal(restricted, history[restored].PreviousRevision);

            async Task RejectChangeAsync(Guid revision, bool wrongOwner = false, bool omitStamp = false)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    ChangeAsync(revision, wrongOwner: wrongOwner, omitStamp: omitStamp));
                Assert.Equal("MemberActionDecisionTransition", error.ConstraintName);
            }

            async Task ChangeAsync(Guid revision, bool receiptFirst = false, bool restricted = false,
                bool wrongOwner = false, bool omitStamp = false)
            {
                await using var writer = factory.CreateDbContext();
                await using var tx = await writer.Database.BeginTransactionAsync();
                var policy = await writer.Set<MemberActionPolicyRecord>().SingleAsync();
                var receipt = new MemberActionDecisionReceipt
                {
                    OrganizationId = policy.OrganizationId, OwnerId = wrongOwner ? Guid.NewGuid() : policy.OwnerId,
                    OperationId = Guid.NewGuid(), ActivationId = policy.ActivationId, GrantId = policy.GrantId,
                    Fingerprint = new string('A', 64), PreviousRevision = policy.Revision, Revision = revision,
                    RecordedAt = Now
                };
                if (receiptFirst)
                {
                    writer.Add(receipt);
                    await writer.SaveChangesAsync();
                }
                policy.Revision = revision;
                policy.Mode = restricted ? "restricted" : "serviceWide";
                policy.Rules = restricted ? new byte[4] : null;
                policy.Stamp = omitStamp ? null : new string('B', 64);
                await writer.SaveChangesAsync();
                if (!receiptFirst)
                {
                    writer.Add(receipt);
                    await writer.SaveChangesAsync();
                }
                await tx.CommitAsync();
            }
        });
}
