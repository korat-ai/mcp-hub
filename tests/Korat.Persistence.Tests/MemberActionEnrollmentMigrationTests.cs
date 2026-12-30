using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string EnrollmentMigration = "20261226070000_AddMemberActionEnrollment";

    [SkippableFact]
    public Task MemberActionEnrollmentUpgradeAndRollbackPreserveCompatibleDecisions() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionMigration);
            var existing = AddActivation(db, "existing");
            await db.SaveChangesAsync();
            var previous = await db.Set<MemberActionPolicyRecord>().AsNoTracking()
                .SingleAsync(p => p.ActivationId == existing.Activation.Id);
            var revision = await ChangeEnrollmentPolicyAsync(factory, existing.Activation.Id, "restricted");
            var personalRequest = Request("personal");
            var personal = GrantRow(personalRequest, Activation(personalRequest));
            personal.MemberActivationId = null;
            db.Add(personal);
            await db.SaveChangesAsync();

            await db.Database.MigrateAsync(EnrollmentMigration);
            await CheckCompatibleHistoryAsync();
            // A writer using the existing model omits ActionEnrollment entirely.
            var during = AddActivation(db, "during");
            await db.SaveChangesAsync();
            await AssertOrdinaryAsync(during.Activation.Id);

            await db.Database.MigrateAsync(ActionMigration);
            await CheckCompatibleHistoryAsync(hasEnrollment: false);
            var between = AddActivation(db, "between");
            await db.SaveChangesAsync();
            await db.Database.MigrateAsync(EnrollmentMigration);
            await CheckCompatibleHistoryAsync();
            await AssertOrdinaryAsync(during.Activation.Id);
            await AssertOrdinaryAsync(between.Activation.Id);

            // Reversing an owner's earlier narrowing remains legal on a compatible grant.
            var restored = await ChangeEnrollmentPolicyAsync(factory, existing.Activation.Id, "serviceWide");
            var policy = await db.Set<MemberActionPolicyRecord>().AsNoTracking()
                .SingleAsync(p => p.ActivationId == existing.Activation.Id);
            Assert.Equal("serviceWide", policy.Mode);
            Assert.Equal(restored, policy.Revision);
            Assert.Equal(2, await db.Set<MemberActionDecisionReceipt>().CountAsync());

            async Task CheckCompatibleHistoryAsync(bool hasEnrollment = true)
            {
                if (hasEnrollment)
                    Assert.Equal("compatible", await ReadEnrollmentAsync(db, existing.Activation.RequestId));
                var policy = await db.Set<MemberActionPolicyRecord>().AsNoTracking()
                    .SingleAsync(p => p.ActivationId == existing.Activation.Id);
                Assert.Equal("restricted", policy.Mode);
                Assert.Equal(revision, policy.Revision);
                Assert.Equal(new byte[4], policy.Rules);
                var receipt = await db.Set<MemberActionDecisionReceipt>().AsNoTracking().SingleAsync();
                Assert.Equal(previous.Revision, receipt.PreviousRevision);
                Assert.Equal(revision, receipt.Revision);
                Assert.True(await db.Grants.AnyAsync(g => g.Id == personal.Id && g.MemberActivationId == null));
                Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync(p => p.GrantId == personal.Id));
            }

            async Task AssertOrdinaryAsync(Guid activationId)
            {
                var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == activationId);
                Assert.Equal("compatible", await ReadEnrollmentAsync(db, activation.RequestId));
                var policy = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync(p => p.ActivationId == activationId);
                Assert.Equal("serviceWide", policy.Mode);
                Assert.Null(policy.Stamp);
                Assert.Null(policy.Rules);
            }
        });

    [SkippableFact]
    public Task MemberActionEnrollmentApprovalIsImmutableAndDowngradePreservesWithdrawnApproval() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(EnrollmentMigration);
            var compatible = Request("compatible");
            db.AddRange(compatible, Receipt(compatible, compatible.ConsentRevision));
            await db.SaveChangesAsync();
            var pending = await CreatePendingEnrollmentRequestAsync(db, "rollback");
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'unknown' WHERE "Id" = '{pending.Id}'
                """, "MemberActionEnrollmentState");
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                await ApproveRestrictedAsync(db, pending);
                await tx.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.Equal("compatible", await ReadEnrollmentAsync(db, pending.Id));
            Assert.Equal("pending", await db.Set<MemberServiceRequest>().Where(r => r.Id == pending.Id)
                .Select(r => r.Status).SingleAsync());

            var restricted = await ApproveRestrictedAsync(db, "restricted");

            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'restricted' WHERE "Id" = '{compatible.Id}'
                """, "MemberActionEnrollmentImmutable");
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'compatible' WHERE "Id" = '{restricted.Id}'
                """, "MemberActionEnrollmentImmutable");
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "Version" = gen_random_uuid() WHERE "Id" = '{restricted.Id}'
                """, "MemberActionEnrollmentImmutable");
            restricted.Status = "withdrawn";
            restricted.WithdrawnAt = Now.AddMinutes(1);
            restricted.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'compatible' WHERE "Id" = '{restricted.Id}'
                """, "MemberActionEnrollmentImmutable");

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(ActionMigration));
            Assert.Contains("Preserve member action enrollment", failure.MessageText);

            await using var check = factory.CreateDbContext();
            Assert.Equal(EnrollmentMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal("restricted", await ReadEnrollmentAsync(check, restricted.Id));
            Assert.Equal("compatible", await ReadEnrollmentAsync(check, compatible.Id));
            Assert.Equal("withdrawn", await check.Set<MemberServiceRequest>().Where(r => r.Id == restricted.Id)
                .Select(r => r.Status).SingleAsync());
            Assert.False(await check.Set<MemberActionPolicyRecord>().AnyAsync());
        });

    [SkippableFact]
    public Task MemberActionEnrollmentRestrictedPolicyAppearsAtomicallyAndCannotWiden() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var compatible = AddActivation(db, "ordinary");
            await db.SaveChangesAsync();
            var restricted = await ApproveRestrictedAsync(db, "new");
            var activation = Activation(restricted);
            var grant = GrantRow(restricted, activation);
            var initial = EnrollmentPolicy(restricted, activation, grant, "restricted", new byte[4]);

            await using var reader = factory.CreateDbContext();
            await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
            {
                db.AddRange(Receipt(restricted, activation.ConsentRevision), activation, grant);
                await db.SaveChangesAsync();
                Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync(p => p.ActivationId == activation.Id));
                db.Add(initial);
                await db.SaveChangesAsync();
                Assert.False(await reader.Grants.AnyAsync(g => g.Id == grant.Id));
                Assert.False(await reader.Set<MemberActionPolicyRecord>().AnyAsync(p => p.ActivationId == activation.Id));
                await tx.CommitAsync();
            }

            Assert.True(await reader.Grants.AnyAsync(g => g.Id == grant.Id));
            Assert.Equal("restricted", await ReadEnrollmentAsync(reader, restricted.Id));
            var visible = await reader.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync(p => p.ActivationId == activation.Id);
            Assert.Equal("restricted", visible.Mode);
            Assert.Equal(initial.Revision, visible.Revision);
            Assert.Equal(initial.Stamp, visible.Stamp);
            Assert.Equal(new byte[4], visible.Rules);
            Assert.False(await reader.Set<MemberActionDecisionReceipt>().AnyAsync());
            await RejectAsync(db, $"""
                UPDATE "MemberActivations" SET "ApprovedVersion" = gen_random_uuid() WHERE "Id" = '{activation.Id}'
                """, "MemberActionEnrollmentImmutable");
            // No other activation references this approval. Uniqueness alone cannot reject this move.
            var unused = Request("unused");
            db.AddRange(unused, Receipt(unused, unused.ConsentRevision));
            await db.SaveChangesAsync();
            await RejectAsync(db, $"""
                UPDATE "MemberActivations" SET "RequestId" = '{unused.Id}' WHERE "Id" = '{activation.Id}'
                """, "MemberActionEnrollmentImmutable");
            Assert.Equal(restricted.Id, await reader.Set<MemberActivation>().Where(a => a.Id == activation.Id)
                .Select(a => a.RequestId).SingleAsync());

            var revision = await ChangeEnrollmentPolicyAsync(factory, activation.Id, "restricted");
            var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
                ChangeEnrollmentPolicyAsync(factory, activation.Id, "serviceWide"));
            Assert.Equal("MemberActionEnrollmentWidening", EnrollmentError(failure).ConstraintName);
            Assert.Equal(revision, await reader.Set<MemberActionPolicyRecord>().Where(p => p.ActivationId == activation.Id)
                .Select(p => p.Revision).SingleAsync());
            Assert.Equal(1, await reader.Set<MemberActionDecisionReceipt>().CountAsync());
            Assert.Equal("serviceWide", await reader.Set<MemberActionPolicyRecord>()
                .Where(p => p.ActivationId == compatible.Activation.Id).Select(p => p.Mode).SingleAsync());

            var downgrade = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(ActionMigration));
            Assert.Contains("Preserve member action enrollment", downgrade.MessageText);
            Assert.Equal(EnrollmentMigration, (await reader.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(revision, await reader.Set<MemberActionPolicyRecord>()
                .Where(p => p.ActivationId == activation.Id).Select(p => p.Revision).SingleAsync());
            Assert.Equal(revision, await reader.Set<MemberActionDecisionReceipt>().Select(r => r.Revision).SingleAsync());

            var aborted = await ApproveRestrictedAsync(db, "aborted");
            var otherActivation = Activation(aborted);
            var otherGrant = GrantRow(aborted, otherActivation);
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                db.AddRange(Receipt(aborted, otherActivation.ConsentRevision), otherActivation, otherGrant);
                await db.SaveChangesAsync();
                db.Add(EnrollmentPolicy(aborted, otherActivation, otherGrant, "restricted", new byte[4]));
                await db.SaveChangesAsync();
                await tx.RollbackAsync();
            }
            Assert.False(await reader.Grants.AnyAsync(g => g.Id == otherGrant.Id));
            Assert.False(await reader.Set<MemberActivation>().AnyAsync(a => a.Id == otherActivation.Id));
            Assert.False(await reader.Set<MemberActionPolicyRecord>().AnyAsync(p => p.ActivationId == otherActivation.Id));
            Assert.Equal("restricted", await ReadEnrollmentAsync(reader, aborted.Id));
        });

    [SkippableFact]
    public Task MemberActionEnrollmentRejectsIncompleteRestrictedIssuanceIncludingLegacyGrantLink() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(EnrollmentMigration);

            foreach (var invalid in new[] { "missing", "legacyLink", "nonempty", "wrongScope", "serviceWide", "staleApproval" })
            {
                await using var writer = factory.CreateDbContext();
                var request = await ApproveRestrictedAsync(writer, invalid);
                var activation = Activation(request);
                var grant = GrantRow(request, activation);
                if (invalid == "legacyLink")
                {
                    grant.MemberActivationId = null;
                    writer.Add(grant);
                    await writer.SaveChangesAsync();
                }
                await using (var tx = await writer.Database.BeginTransactionAsync())
                {
                    var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
                    {
                        writer.AddRange(Receipt(request, activation.ConsentRevision), activation);
                        if (invalid == "staleApproval")
                            writer.Entry(activation).Property(a => a.ApprovedVersion).CurrentValue = Guid.NewGuid();
                        if (invalid != "legacyLink")
                            writer.Add(grant);
                        await writer.SaveChangesAsync();
                        if (invalid == "legacyLink")
                        {
                            grant.MemberActivationId = activation.Id;
                            await writer.SaveChangesAsync();
                        }
                        if (invalid is "nonempty" or "wrongScope" or "serviceWide" or "staleApproval")
                        {
                            writer.Add(EnrollmentPolicy(request, activation, grant,
                                invalid == "serviceWide" ? "serviceWide" : "restricted",
                                invalid == "serviceWide" ? null : invalid == "nonempty" ? [0, 0, 0, 1] : new byte[4],
                                invalid == "wrongScope" ? Guid.NewGuid() : null));
                            await writer.SaveChangesAsync();
                        }
                        await tx.CommitAsync();
                    });
                    var error = EnrollmentError(failure);
                    if (invalid == "staleApproval")
                        Assert.Equal("MemberActionEnrollmentScope", error.ConstraintName);
                    else
                        Assert.Equal("MemberActionEnrollmentInitial", error.ConstraintName);
                }

                Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.Id == activation.Id));
                Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync(p => p.ActivationId == activation.Id));
                var persisted = await db.Grants.AsNoTracking().SingleOrDefaultAsync(g => g.Id == grant.Id);
                if (invalid == "legacyLink")
                {
                    Assert.NotNull(persisted);
                    Assert.Null(persisted.MemberActivationId);
                }
                else
                    Assert.Null(persisted);
            }
        });

    private static async Task<MemberServiceRequest> CreatePendingEnrollmentRequestAsync(KoratDbContext db, string service,
        Guid? organizationId = null)
    {
        var request = Request(service, organizationId);
        request.Status = "pending";
        request.DecidedBy = null;
        request.DecidedAt = null;
        request.ReviewedVersion = null;
        db.AddRange(request, Receipt(request, request.ConsentRevision));
        await db.SaveChangesAsync();
        return request;
    }

    private static async Task<MemberServiceRequest> ApproveRestrictedAsync(KoratDbContext db, string service,
        Guid? organizationId = null)
    {
        var request = await CreatePendingEnrollmentRequestAsync(db, service, organizationId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await ApproveRestrictedAsync(db, request);
        await tx.CommitAsync();
        return request;
    }

    private static async Task ApproveRestrictedAsync(KoratDbContext db, MemberServiceRequest request)
    {
        Assert.Equal("compatible", await ReadEnrollmentAsync(db, request.Id));
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'restricted' WHERE "Id" = {request.Id}
            """));
        request.Status = "approved";
        request.DecidedBy = request.OwnerId;
        request.DecidedAt = Now;
        request.ReviewedVersion = request.Version;
        request.Version = Guid.NewGuid();
        await db.SaveChangesAsync();
        Assert.Equal("restricted", await ReadEnrollmentAsync(db, request.Id));
    }

    private static Task<string> ReadEnrollmentAsync(KoratDbContext db, Guid requestId) =>
        db.Database.SqlQuery<string>($"""
            SELECT "ActionEnrollment" AS "Value" FROM "MemberServiceRequests" WHERE "Id" = {requestId}
            """).SingleAsync();

    private static MemberActionPolicyRecord EnrollmentPolicy(
        MemberServiceRequest request, MemberActivation activation, GrantRecord grant, string mode, byte[]? rules,
        Guid? organizationId = null) => new()
    {
        ActivationId = activation.Id, GrantId = grant.Id, ActivationVersion = activation.Version,
        OrganizationId = organizationId ?? request.OrganizationId, AccountId = activation.AccountId,
        OwnerId = request.OwnerId, ClientId = request.ClientId, ConsumerId = grant.ConsumerId,
        SpaceId = request.SpaceId, ServerId = request.ServerId, PublicationId = request.PublicationId,
        SourceRevision = request.SourceRevision, ExecutionBinding = request.ExecutionBinding,
        Revision = Guid.NewGuid(), FormatVersion = 1, Mode = mode, Stamp = new string('A', 64), Rules = rules
    };

    private static async Task<Guid> ChangeEnrollmentPolicyAsync(Factory factory, Guid activationId, string mode,
        byte[]? selectedRules = null)
    {
        await using var db = factory.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var policy = await db.Set<MemberActionPolicyRecord>().SingleAsync(p => p.ActivationId == activationId);
        var marker = selectedRules is null ? 'B' : 'C';
        var receipt = new MemberActionDecisionReceipt
        {
            OrganizationId = policy.OrganizationId, OwnerId = policy.OwnerId, OperationId = Guid.NewGuid(),
            ActivationId = policy.ActivationId, GrantId = policy.GrantId, Fingerprint = new string(marker, 64),
            PreviousRevision = policy.Revision, Revision = Guid.NewGuid(), RecordedAt = Now
        };
        policy.Revision = receipt.Revision;
        policy.Mode = mode;
        policy.Stamp = new string(marker, 64);
        policy.Rules = mode == "restricted" ? selectedRules ?? new byte[4] : null;
        db.Add(receipt);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return receipt.Revision;
    }

    private static PostgresException EnrollmentError(Exception failure) =>
        failure is DbUpdateException update
            ? Assert.IsType<PostgresException>(update.InnerException)
            : Assert.IsType<PostgresException>(failure);
}
