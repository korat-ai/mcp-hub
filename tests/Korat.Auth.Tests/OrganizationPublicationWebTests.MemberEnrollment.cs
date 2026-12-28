using System.Data;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberEnrollmentOlderSchemaAllowsOnlyOrdinaryIssuanceUntilUpgrade() =>
        WithActivationStoreAsync(async (db, service, owner, employee, consent, clock, writer, reader) =>
        {
            await db.Database.MigrateAsync("20261226034456_AddMemberActionPolicies");
            await AddOwnerColumnsForMemberFixtureAsync(db);
            var revision = await service.DecideConsentAsync(employee, consent with { Proof = SyntheticRequestProof() }, default);
            var pending = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.ConsentRevision == revision);
            var rejected = await Assert.ThrowsAsync<SharingRejected>(() =>
                service.ApproveRestrictedRequestAsync(owner, pending.Id, pending.Version, default));
            Assert.Equal(SharingFailure.Unavailable, rejected.Reason);
            Assert.Equivalent(pending, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
            await service.DecideRequestAsync(owner, pending.Id, pending.Version, "approve", default);
            var approved = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var staged = await CommitActivationAsync(writer, employee,
                new(approved.Id, approved.Version, FreshActivationConsent(consent, clock)));
            var original = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync();
            Assert.Equal(staged.Activation.Id, original.ActivationId);
            Assert.Equal("serviceWide", original.Mode);

            await UpgradeMemberFixtureAsync(db);
            await using var scope = reader.CreateAsyncScope();
            var check = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            Assert.Equivalent(original, await check.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync(), strict: true);
            Assert.Equal("compatible", await check.Database.SqlQuery<string>($"""
                SELECT "ActionEnrollment" AS "Value" FROM "MemberServiceRequests"
                WHERE "Id" = {approved.Id} AND "Version" = {approved.Version}
                """).SingleAsync());
        });

    [Fact]
    public Task MemberEnrollmentApprovalRequiresOwnerAndAtomicAudit() =>
        WithActivationStoreAsync(async (db, service, owner, employee, consent, _, _, _) =>
        {
            await service.DecideConsentAsync(employee, consent with { Proof = SyntheticRequestProof() }, default);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var before = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            var version = request.Version;
            var id = request.Id;
            var rejected = await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(owner, id, version, "approveRestricted", default));
            Assert.Equal(SharingFailure.Invalid, rejected.Reason);
            await Assert.ThrowsAsync<SharingRejected>(() => service.ApproveRestrictedRequestAsync(employee, id, version, default));
            await Assert.ThrowsAsync<SharingRejected>(() => service.ApproveRestrictedRequestAsync(owner, id, Guid.NewGuid(), default));

            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_approval_audit
                CHECK ("Action" <> 'organization.member_service_request') NOT VALID
                """);
            var failed = await Assert.ThrowsAsync<DbUpdateException>(() =>
                service.ApproveRestrictedRequestAsync(owner, id, version, default));
            Assert.Equal("reject_approval_audit", Assert.IsType<PostgresException>(failed.GetBaseException()).ConstraintName);
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_approval_audit""");
            Assert.Equal(before, await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync());
            Assert.Equal("compatible", await db.Database.SqlQuery<string>($"""
                SELECT "ActionEnrollment" AS "Value" FROM "MemberServiceRequests"
                WHERE "Id" = {id} AND "Version" = {version} AND "Status" = 'pending'
                """).SingleAsync());

            await service.ApproveRestrictedRequestAsync(owner, id, version, default);
            var approved = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.NotEqual(version, approved.Version);
            Assert.Equal(version, approved.ReviewedVersion);
            Assert.Equal("approved", approved.Status);
            Assert.Equal(owner.Identity.User.Value, approved.DecidedBy);
            await Assert.ThrowsAsync<SharingRejected>(() => service.DecideRequestAsync(owner, id, version, "approve", default));
            var audit = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberServiceRequest &&
                e.TargetId == id.ToString("N") && e.ActorId == owner.Identity.User.ToString()).SingleAsync();
            using var details = JsonDocument.Parse(audit.DetailsJson!);
            Assert.Equal("approve", details.RootElement.GetProperty("action").GetString());
            Assert.Equal("restricted", details.RootElement.GetProperty("actionEnrollment").GetString());
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.False(await db.Set<MemberActionPolicyRecord>().AnyAsync());
        });

    [Fact]
    public Task MemberEnrollmentEmptyPolicySharesTheActivationCommit() =>
        WithActivationStoreAsync(async (db, service, owner, employee, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, employee, consent, clock, restricted: true);
            var approved = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            await using var reader = second.CreateAsyncScope();
            var other = reader.ServiceProvider.GetRequiredService<KoratDbContext>();

            // Failure to store the very first choice must undo the whole issuance.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "MemberActionPolicies" ADD CONSTRAINT reject_initial_actions
                CHECK ("Mode" <> 'restricted') NOT VALID
                """);
            var failed = await Assert.ThrowsAsync<DbUpdateException>(() => CommitActivationAsync(first, employee, command));
            Assert.Equal("reject_initial_actions", Assert.IsType<PostgresException>(failed.GetBaseException()).ConstraintName);
            await AssertNoActivationAsync(other, approved, head);
            Assert.False(await other.Set<MemberActionPolicyRecord>().AnyAsync());
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "MemberActionPolicies" DROP CONSTRAINT reject_initial_actions""");

            await using var writer = first.CreateAsyncScope();
            var issuing = writer.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await issuing.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var fresh = command with { Consent = FreshActivationConsent(consent, clock) };
            var staged = await StageActivationAsync(writer.ServiceProvider, employee, fresh);
            await issuing.SaveChangesAsync();
            Assert.True(await issuing.Set<MemberActivation>().AnyAsync());
            Assert.False(await issuing.Set<MemberActionPolicyRecord>().AnyAsync());
            await AssertNoActivationAsync(other, approved, head);
            await staged.ValidateAsync(default);
            var initial = await AssertEmptyEnrollmentAsync(issuing, approved);
            await AssertNoActivationAsync(other, approved, head);
            Assert.False(await other.Set<MemberActionPolicyRecord>().AnyAsync());
            await tx.CommitAsync();
            staged.Mirror();
            Assert.Equivalent(initial, await AssertEmptyEnrollmentAsync(other, approved), strict: true);
            Assert.Equal(staged.Activation.Id, initial.ActivationId);
            Assert.Single(await other.AuditEvents.Where(e => e.Action == AuditActions.MemberActivation).ToListAsync());
        });

    private static async Task<MemberActionPolicyRecord> AssertEmptyEnrollmentAsync(KoratDbContext db,
        MemberServiceRequest request)
    {
        var row = await db.Set<MemberActionPolicyRecord>().AsNoTracking().SingleAsync();
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
        Assert.Equal((request.Id, request.Version), (activation.RequestId, activation.ApprovedVersion));
        Assert.Equal((activation.Id, activation.GrantId, activation.Version),
            (row.ActivationId, row.GrantId, row.ActivationVersion));
        Assert.Equal(request.OrganizationId, row.OrganizationId);
        Assert.Equal(request.OwnerId, row.OwnerId);
        Assert.Equal(request.EmployeeId, row.AccountId);
        Assert.Equal(request.PublicationId, row.PublicationId);
        Assert.Equal(request.SourceRevision, row.SourceRevision);
        Assert.Equal(request.ExecutionBinding, row.ExecutionBinding);
        Assert.Equal(1, row.FormatVersion);
        Assert.Equal("restricted", row.Mode);
        Assert.Equal(new byte[4], row.Rules);
        Assert.NotEqual(Guid.Empty, row.Revision);
        Assert.Matches("^[A-F0-9]{64}$", row.Stamp);
        Assert.False(await db.Set<MemberActionDecisionReceipt>().AnyAsync());
        return row;
    }
}
