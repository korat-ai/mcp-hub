using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task AssignmentRetirementRollsBackWhenTheClaimExpiresWhileWaitingForProgress() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, queue, claim, ct) =>
        {
            await using var observer = Database(reader);
            await using var blocker = Database(reader);
            await blocker.Database.OpenConnectionAsync(ct);
            var before = await ReadPendingRetirementFamilyAsync(observer, claim.ActivationId, ct);
            var partialPage = await SaveAssignmentScanAsync(reader, queue, claim, ct);
            Assert.True(await queue.SaveAsync(partialPage, TimeSpan.Zero, ct));
            var stale = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromSeconds(2), ct));
            Assert.Equal(partialPage.ActivationId, stale.ActivationId);
            var progress = await observer.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            var schedule = await observer.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);

            // A plain row lock lets the waiting transaction keep its original snapshot.
            // Updating the deadline inside the lock would instead force a serialization retry.
            await using var held = await blocker.Database.BeginTransactionAsync(ct);
            await blocker.Database.ExecuteSqlAsync($"""
                SELECT "ActivationId" FROM "MemberInvalidationProgress" WHERE "ActivationId" = {stale.ActivationId}
                FOR UPDATE
                """, ct);
            var prepare = service.PrepareMemberInvalidationAsync(stale, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, prepare);
                Task<bool> LeaseExpiredAsync() => observer.Database.SqlQuery<bool>($"""
                    SELECT clock_timestamp() >= "DueAt" AS "Value" FROM "MemberInvalidationProgress"
                    WHERE "ActivationId" = {stale.ActivationId}
                    """).SingleAsync(ct);
                Assert.False(await LeaseExpiredAsync());
                await observer.Database.ExecuteSqlAsync($"""
                    SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM "DueAt" - clock_timestamp())::double precision))
                    FROM "MemberInvalidationProgress" WHERE "ActivationId" = {stale.ActivationId}
                    """, ct);
                Assert.True(await LeaseExpiredAsync());
                Assert.False(prepare.IsCompleted);
            }
            finally { await held.CommitAsync(ct); }
            Assert.False(await prepare);

            Assert.Equivalent(before, await ReadPendingRetirementFamilyAsync(observer, stale.ActivationId, ct), strict: true);
            Assert.Equivalent(progress, stale, strict: true);
            Assert.Equivalent(progress, await observer.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct), strict: true);
            Assert.Equivalent(schedule, await observer.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct), strict: true);

            var successor = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(5), ct));
            Assert.Equal(stale.ActivationId, successor.ActivationId);
            Assert.NotEqual(stale.ClaimId, successor.ClaimId);
            Assert.True(await service.PrepareMemberInvalidationAsync(successor, ct));
            await AssignmentRetirementAssertWinnerAsync(observer, successor.ActivationId, "assignment_closed", "member-assignment", ct);
        });

    [Fact]
    public Task AssignmentRetirementRollsBackFailedAuditAndRetryRecordsOneRevocation() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, queue, claim, ct) =>
        {
            await using var db = Database(reader);
            var item = await SaveAssignmentScanAsync(reader, queue, claim, ct);
            var before = await ReadPendingRetirementFamilyAsync(db, item.ActivationId, ct);
            var progress = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_assignment_retirement_audit
                CHECK ("Action" <> 'organization.member_activation_revoked') NOT VALID
                """, ct);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => service.PrepareMemberInvalidationAsync(item, ct));
            var cause = Assert.IsType<PostgresException>(failure.GetBaseException());
            Assert.Equal(PostgresErrorCodes.CheckViolation, cause.SqlState);
            Assert.Equal("reject_assignment_retirement_audit", cause.ConstraintName);

            Assert.Equivalent(before, await ReadPendingRetirementFamilyAsync(db, item.ActivationId, ct), strict: true);
            Assert.Equivalent(progress, item, strict: true);
            Assert.Equivalent(progress, await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct), strict: true);
            Assert.Equivalent(schedule, await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct), strict: true);

            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_assignment_retirement_audit""", ct);
            Assert.True(await service.PrepareMemberInvalidationAsync(item, ct));
            Assert.True(await service.PrepareMemberInvalidationAsync(item, ct));
            await AssignmentRetirementAssertWinnerAsync(db, item.ActivationId, "assignment_closed", "member-assignment", ct);
        });

    private static async Task<object> ReadPendingRetirementFamilyAsync(KoratDbContext db, Guid id, CancellationToken ct)
    {
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == id, ct);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == activation.GrantId, ct);
        var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == activation.RequestId, ct);
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().Where(a => a.Id == activation.AuthorizationId)
            .Select(a => new { a.Id, a.Status, a.ConcurrencyToken }).SingleAsync(ct);
        var tokens = await db.Set<OpenIddictEntityFrameworkCoreToken>()
            .Where(t => EF.Property<string>(t, "AuthorizationId") == activation.AuthorizationId)
            .Select(t => new { t.Id, t.Type, t.Status, t.ConcurrencyToken }).OrderBy(t => t.Id).ToArrayAsync(ct);
        Assert.Null(activation.RevokedAt);
        Assert.Equal(GrantStatus.Active, grant.Status);
        Assert.Equal(Statuses.Valid, authorization.Status);
        Assert.Contains(TokenTypeIdentifiers.RefreshToken, tokens.Where(t => t.Status == Statuses.Valid).Select(t => t.Type));
        Assert.Contains(TokenTypeIdentifiers.AccessToken, tokens.Where(t => t.Status == Statuses.Valid).Select(t => t.Type));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct));
        var head = await db.AuditChainHead.AsNoTracking().SingleAsync(ct);
        return new { activation, grant, request, authorization, tokens, head };
    }
}
