using System.Data;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberActivationWithdrawalWinsInEitherOrder(bool activateFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            // A withdrawal from the original, still-open pending card remains
            // valid after the owner has approved. A random version does not.
            await Assert.ThrowsAsync<SharingRejected>(() =>
                service.DecideRequestAsync(member, request.Id, Guid.NewGuid(), "withdraw", default));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var scope = first.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (activateFirst)
            {
                var staged = await StageActivationAsync(scope.ServiceProvider, member, command, ct);
                await writer.SaveChangesAsync(ct);
                var withdrawal = service.DecideRequestAsync(member, request.Id, request.ReviewedVersion!.Value,
                    "withdraw", ct);
                await WaitForActivationLockAsync(writer, 1, ct, withdrawal);
                await staged.ValidateAsync(ct);
                await tx.CommitAsync(ct);
                staged.Mirror();
                await withdrawal;
                await AssertRetiredAsync(db, staged.Activation, "withdrawn");
            }
            else
            {
                // Hold the audit write until withdrawal has pinned the exact
                // request. Activation must observe the withdrawal or abort.
                await writer.Database.ExecuteSqlRawAsync("""SELECT "Id" FROM "AuditChainHead" FOR UPDATE""", ct);
                var withdrawal = service.DecideRequestAsync(member, request.Id, request.Version, "withdraw", ct);
                await WaitForActivationLockAsync(writer, 1, ct, withdrawal);
                var activation = CommitActivationAsync(second, member, command, ct);
                await WaitForActivationLockAsync(writer, 2, ct, withdrawal, activation);
                await tx.CommitAsync(ct);
                await withdrawal;
                var failure = await Record.ExceptionAsync(() => activation);
                Assert.True(failure is SharingRejected { Reason: SharingFailure.Conflict } ||
                    failure?.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure });
                await NoCredentialsAsync(db);
                Assert.Empty(await db.Set<MemberActivation>().ToListAsync());
                Assert.Equal(1, await db.Set<MemberConsentDecision>().CountAsync());
            }
            Assert.Equal("withdrawn", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(second, member,
                command with { Consent = FreshActivationConsent(consent, clock) }));
        });

    [Fact]
    public Task MemberActivationFailedWithdrawalRollsBackOnlyThenRetiresExactAuthorization() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var issued = (await CommitActivationAsync(first, member, command)).Activation;
            // Synthetic metadata only. Same user and application, different
            // authorizations. No payload, reference identifier or working code.
            var other = new OpenIddictEntityFrameworkCoreAuthorization
            {
                Id = Guid.NewGuid().ToString(), Status = Statuses.Valid, Type = AuthorizationTypes.Permanent,
                Subject = member.Identity.User.ToString()
            };
            db.Add(other).Property<string>("ApplicationId").CurrentValue = consent.ApplicationId;
            void AddTokenMetadata(string authorizationId)
            {
                var row = new OpenIddictEntityFrameworkCoreToken
                {
                    Id = Guid.NewGuid().ToString(), Subject = other.Subject,
                    Type = TokenTypeHints.RefreshToken, Status = Statuses.Valid
                };
                db.Add(row).Property<string>("AuthorizationId").CurrentValue = authorizationId;
                db.Entry(row).Property<string>("ApplicationId").CurrentValue = consent.ApplicationId;
            }
            AddTokenMetadata(issued.AuthorizationId);
            AddTokenMetadata(other.Id!);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT "NoRetirement"
                CHECK ("Action" <> 'organization.member_activation_revoked') NOT VALID
                """);
            Task Withdraw() => service.DecideRequestAsync(member, command.RequestId, command.ApprovedVersion,
                "withdraw", default);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(Withdraw);
            Assert.Equal("NoRetirement", Assert.IsType<PostgresException>(failure.GetBaseException()).ConstraintName);
            Assert.Equal(2, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync(t => t.Status == Statuses.Valid));
            Assert.Equal(2, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync(a => a.Status == Statuses.Valid));
            Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).RevokedAt);
            Assert.Equal(GrantStatus.Active, (await db.Grants.AsNoTracking().SingleAsync()).Status);
            Assert.Equal("approved", (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT "NoRetirement" """);
            await Withdraw();
            await AssertRetiredAsync(db, issued, "withdrawn");
            var tokens = await db.Set<OpenIddictEntityFrameworkCoreToken>()
                .Select(t => new { AuthorizationId = EF.Property<string>(t, "AuthorizationId"), t.Status })
                .ToDictionaryAsync(t => t.AuthorizationId, t => t.Status);
            Assert.Equal(Statuses.Valid, tokens[other.Id!]);
            Assert.Equal(Statuses.Revoked, tokens[issued.AuthorizationId]);
            Assert.Equal(Statuses.Valid, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .AsNoTracking().SingleAsync(a => a.Id == other.Id)).Status);

            var next = await ApproveForActivationAsync(db, service, owner, member, FreshActivationConsent(consent, clock), clock);
            var replacement = await CommitActivationAsync(second, member, next);
            Assert.NotEqual(issued.Id, replacement.Activation.Id);
            await Assert.ThrowsAsync<SharingRejected>(Withdraw);
            Assert.Equal(replacement.Activation.GrantId,
                (await db.Grants.AsNoTracking().SingleAsync(g => g.Status == GrantStatus.Active)).Id);
            await AssertRetiredAsync(db, issued, "withdrawn");
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberActivationReplacementRetiresExpiredRequestOrRetiredRegistration(bool registrationChanged) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            if (!registrationChanged)
            {
                // Put the original submission near the end of its day while
                // preserving the caller's short-lived SSO proof.
                var submitted = clock.Now.AddHours(-24).AddSeconds(3);
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberServiceRequests" SET "SubmittedAt" = {submitted},
                        "ExpiresAt" = {submitted.AddHours(24)}
                    """);
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberConsentDecisions" SET "DecidedAt" = {submitted},
                        "ExpiresAt" = {submitted.AddMinutes(5)}
                    """);
            }
            var old = (await CommitActivationAsync(first, member, command)).Activation;
            if (!registrationChanged)
            {
                await DateIssuedAccessAsync(db);
                old = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            }
            var boundary = old.ExpiresAt;
            if (registrationChanged)
            {
                var version = Guid.NewGuid().ToString();
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE "OpenIddictApplications" SET "ConcurrencyToken" = {version}
                    WHERE "Id" = {consent.ApplicationId}
                    """);
                consent = consent with { ApplicationVersion = version };
                // The trigger uses PostgreSQL statement time. The fixture clock
                // has stood still since setup, which can take longer than 6s.
                var request = await db.Set<MemberServiceRequest>().AsNoTracking()
                    .SingleAsync(r => r.Id == old.RequestId);
                boundary = Assert.IsType<DateTimeOffset>(request.RegistrationInvalidatedAt);
            }

            // Compare adjacent PostgreSQL instants against the same approved
            // replacement. A caller behind the registration change must wait.
            clock.Now = registrationChanged ? boundary.AddTicks(-10) : boundary;
            var next = await ApproveForActivationAsync(db, service, owner, member,
                FreshActivationConsent(consent, clock), clock);
            if (registrationChanged)
            {
                var early = await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(second, member, next));
                Assert.Equal(SharingFailure.Conflict, early.Reason);
                var current = await db.Grants.AsNoTracking().SingleAsync(g => g.Status == GrantStatus.Active);
                Assert.Equal(old.Id, current.MemberActivationId);
                clock.Now = boundary;
            }
            var replacement = await CommitActivationAsync(second, member, next);
            await AssertRetiredAsync(db, old, registrationChanged ? "registration_changed" : "expired");
            var live = await db.Grants.AsNoTracking().SingleAsync(g => g.Status == GrantStatus.Active);
            Assert.Equal(replacement.Activation.Id, live.MemberActivationId);
            Assert.NotEqual(old.Id, live.MemberActivationId);
        });

    private static async Task AssertRetiredAsync(KoratDbContext db, MemberActivation issued, string reason,
        Guid? revokedBy = null)
    {
        var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == issued.Id);
        Assert.NotNull(retired.RevokedAt);
        Assert.Null(retired.InvalidationCompletedAt);
        Assert.Equal(reason, retired.RevocationReason);
        Assert.NotEqual(issued.Version, retired.Version);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.MemberActivationId == issued.Id);
        Assert.Equal(GrantStatus.Revoked, grant.Status);
        Assert.Equal(retired.RevokedAt, grant.RevokedAt);
        Assert.Equal((revokedBy ?? issued.AccountId).ToString("N"), grant.RevokedByUserId);
        var auth = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AsNoTracking()
            .SingleAsync(a => a.Id == issued.AuthorizationId);
        Assert.Equal(Statuses.Revoked, auth.Status);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e =>
            e.Action == AuditActions.MemberActivationRevoked && e.TargetId == issued.Id.ToString("N")));
    }
}
