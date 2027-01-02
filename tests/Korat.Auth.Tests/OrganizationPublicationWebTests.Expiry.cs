using System.Text.Json;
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
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberExpiryRetiresAtTheEarlierPersistedDeadline(bool pathExpiresFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var activation = (await CommitActivationAsync(first, member, command)).Activation;
            if (pathExpiresFirst)
            {
                // Today's publication flow issues paths with an unbounded lifetime.
                // Exercise the scanner with a finite persisted path deadline.
                Assert.Equal(1, await db.Set<MemberActivation>().Where(a => a.Id == activation.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.PathExpiresAt, activation.IssuedAt.AddMinutes(1))));
            }
            else await DateIssuedAccessAsync(db);
            var issued = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            var deadline = pathExpiresFirst ? issued.PathExpiresAt : issued.ExpiresAt;
            Assert.True(deadline < (pathExpiresFirst ? issued.ExpiresAt : issued.PathExpiresAt));

            clock.Now = deadline.AddTicks(-10); // One PostgreSQL microsecond before the deadline.
            Assert.Equal(0, await service.RetireExpiredActivationsAsync(new(), 64));
            Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).RevokedAt);
            Assert.Equal(GrantStatus.Active, (await db.Grants.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(Statuses.Valid, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .AsNoTracking().SingleAsync()).Status);
            Assert.Empty(await db.Set<MemberInvalidationProgress>().ToListAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked));

            clock.Now = deadline;
            Assert.Equal(1, await service.RetireExpiredActivationsAsync(new(), 64));
            var retired = await AssertMemberExpiryRetiredAsync(db, issued, deadline);

            await using var scope = second.CreateAsyncScope();
            var restarted = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            clock.Now = deadline.AddSeconds(1);
            Assert.Equal(0, await restarted.RetireExpiredActivationsAsync(new(), 64));
            Assert.Equal(retired.Version, (await AssertMemberExpiryRetiredAsync(db, issued, deadline)).Version);
        });

    [Fact]
    public Task MemberExpiryAuditFailureRollsBackThenRetiresOnlyTheDueActivation() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var due = (await CommitActivationAsync(first, member, command)).Activation;
            clock.Now = clock.Now.AddSeconds(1);
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                choice => choice.Listing.Id != consent.PublicationId);
            var siblingConsent = FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id,
                Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            };
            var siblingCommand = await ApproveForActivationAsync(db, service, owner, member, siblingConsent, clock);
            var sibling = (await CommitActivationAsync(second, member, siblingCommand)).Activation;
            await DateIssuedAccessAsync(db);
            due = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == due.Id);
            sibling = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == sibling.Id);
            Assert.True(due.ExpiresAt < sibling.ExpiresAt && due.ExpiresAt < sibling.PathExpiresAt);
            var grants = await db.Grants.AsNoTracking().ToDictionaryAsync(g => g.Id);
            Assert.Equal(grants[due.GrantId].ConsumerId, grants[sibling.GrantId].ConsumerId);
            Assert.NotEqual(grants[due.GrantId].McpServerId, grants[sibling.GrantId].McpServerId);

            // Only synthetic OpenIddict metadata. No token payloads or reference identifiers.
            string AddTokenMetadata(string authorizationId, string type)
            {
                var id = Guid.NewGuid().ToString();
                var row = new OpenIddictEntityFrameworkCoreToken
                {
                    Id = id, Subject = member.Identity.User.ToString(),
                    Type = type, Status = Statuses.Valid, ConcurrencyToken = Guid.NewGuid().ToString()
                };
                var tracked = db.Add(row);
                tracked.Property<string>("AuthorizationId").CurrentValue = authorizationId;
                tracked.Property<string>("ApplicationId").CurrentValue = consent.ApplicationId;
                return id;
            }
            var accessId = AddTokenMetadata(due.AuthorizationId, TokenTypeHints.AccessToken);
            var refreshId = AddTokenMetadata(due.AuthorizationId, TokenTypeHints.RefreshToken);
            var siblingTokenId = AddTokenMetadata(sibling.AuthorizationId, TokenTypeHints.RefreshToken);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var authorizations = db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AsNoTracking();
            var tokens = db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
                .Select(t => new { t.Id, t.Status, t.ConcurrencyToken });
            var authorizationBefore = await authorizations.SingleAsync(a => a.Id == due.AuthorizationId);
            var siblingAuthorizationBefore = await authorizations.SingleAsync(a => a.Id == sibling.AuthorizationId);
            var tokensBefore = await tokens.ToDictionaryAsync(t => t.Id!);
            var auditHead = await db.AuditChainHead.AsNoTracking().SingleAsync();
            var deadline = await db.Set<MemberActivation>().Where(a => a.Id == due.Id).Select(a => a.ExpiresAt).SingleAsync();
            clock.Now = deadline;
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_expiry_audit
                CHECK ("Action" <> 'organization.member_activation_revoked') NOT VALID
                """);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => service.RetireExpiredActivationsAsync(new(), 64));
            Assert.Equal("reject_expiry_audit", Assert.IsType<PostgresException>(failure.GetBaseException()).ConstraintName);
            var afterFailure = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == due.Id);
            Assert.Equal(due.Version, afterFailure.Version);
            Assert.Null(afterFailure.RevokedAt);
            Assert.Null(afterFailure.RevocationReason);
            Assert.Null(afterFailure.InvalidationCompletedAt);
            var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == due.GrantId);
            Assert.Equal(GrantStatus.Active, grant.Status);
            Assert.Null(grant.RevokedAt);
            Assert.Null(grant.RevokedByUserId);
            var authorization = await authorizations.SingleAsync(a => a.Id == due.AuthorizationId);
            Assert.Equal(Statuses.Valid, authorization.Status);
            Assert.Equal(authorizationBefore.ConcurrencyToken, authorization.ConcurrencyToken);
            var rolledBackTokens = await tokens.ToDictionaryAsync(t => t.Id!);
            Assert.Equal(tokensBefore.Count, rolledBackTokens.Count);
            foreach (var (id, token) in tokensBefore)
                Assert.Equal(token, rolledBackTokens[id]);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == due.RequestId);
            Assert.Equal(due.ApprovedVersion, request.Version);
            Assert.Equal("approved", request.Status);
            Assert.Empty(await db.Set<MemberInvalidationProgress>().ToListAsync());
            Assert.Empty(await db.Set<MemberInvalidationSchedule>().ToListAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked));
            var unchangedHead = await db.AuditChainHead.AsNoTracking().SingleAsync();
            Assert.Equal(auditHead.LastSeq, unchangedHead.LastSeq);
            Assert.Equal(auditHead.LastHash, unchangedHead.LastHash);

            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_expiry_audit""");
            Assert.Equal(1, await service.RetireExpiredActivationsAsync(new(), 64));
            await AssertMemberExpiryRetiredAsync(db, due, deadline);
            var storedTokens = await tokens.ToDictionaryAsync(t => t.Id!);
            Assert.Equal(tokensBefore.Count, storedTokens.Count);
            Assert.Equal(Statuses.Revoked, storedTokens[accessId].Status);
            Assert.Equal(Statuses.Revoked, storedTokens[refreshId].Status);
            Assert.Equal(tokensBefore[siblingTokenId], storedTokens[siblingTokenId]);
            var siblingAuthorization = await authorizations.SingleAsync(a => a.Id == sibling.AuthorizationId);
            Assert.Equal(Statuses.Valid, siblingAuthorization.Status);
            Assert.Equal(siblingAuthorizationBefore.ConcurrencyToken, siblingAuthorization.ConcurrencyToken);
            Assert.Equal(sibling.GrantId, (await db.Grants.AsNoTracking().SingleAsync(g => g.Status == GrantStatus.Active)).Id);
            Assert.Equal(sibling.Version, (await db.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.RevokedAt == null)).Version);
        }, secondService: true);

    private static async Task<MemberActivation> AssertMemberExpiryRetiredAsync(KoratDbContext db,
        MemberActivation issued, DateTimeOffset deadline)
    {
        var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == issued.Id);
        Assert.Equal(deadline, retired.RevokedAt);
        Assert.Equal("expired", retired.RevocationReason);
        Assert.NotEqual(issued.Version, retired.Version);
        Assert.Null(retired.InvalidationCompletedAt);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == issued.GrantId);
        Assert.Equal(issued.Id, grant.MemberActivationId);
        Assert.Equal(GrantStatus.Revoked, grant.Status);
        Assert.Equal(deadline, grant.RevokedAt);
        Assert.Null(grant.RevokedByUserId);
        Assert.Equal(Statuses.Revoked, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
            .AsNoTracking().SingleAsync(a => a.Id == issued.AuthorizationId)).Status);

        var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == issued.RequestId);
        Assert.Equal("approved", request.Status);
        Assert.Equal(issued.ApprovedVersion, request.Version);
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked);
        Assert.Equal("member_activation", audit.TargetType);
        Assert.Equal(issued.Id.ToString("N"), audit.TargetId);
        Assert.Equal(request.SpaceId, audit.SpaceId);
        Assert.Equal(AuditActorTypes.System, audit.ActorType);
        Assert.Equal("member-expiry", audit.ActorId);
        Assert.Equal(AuditAuthKinds.Internal, audit.AuthKind);
        Assert.Equal(AuditOutcomes.Success, audit.Outcome);
        using var json = JsonDocument.Parse(audit.DetailsJson!);
        Assert.Equal("expired", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(request.Id, json.RootElement.GetProperty("requestId").GetGuid());
        Assert.Equal(request.PublicationId, json.RootElement.GetProperty("publicationId").GetGuid());

        var progress = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
        Assert.Equal(issued.Id, progress.ActivationId);
        Assert.Equal(request.OrganizationId, progress.OrganizationId);
        Assert.Null(progress.ClaimId);
        Assert.False(progress.RegistryDone);
        Assert.False(progress.BackendDone);
        return retired;
    }
}
