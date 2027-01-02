using System.Data;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberActivationPersistsExactlyTheApprovedIdentityServiceAndPath(bool offline) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            consent = consent with { Request = consent.Request! with { OfflineAccess = offline } };
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var original = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            var browserSessions = await db.AuthSessions.CountAsync();
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.True(original.ExpiresAt < clock.Now);
            command = command with { Consent = FreshActivationConsent(consent, clock) with { ExpiresAt = clock.Now.AddMinutes(1) } };

            await using var scope = first.CreateAsyncScope();
            var writeDb = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => StageActivationAsync(scope.ServiceProvider, member, command));
            await using var tx = await writeDb.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var staged = await StageActivationAsync(scope.ServiceProvider, member, command);
            await writeDb.SaveChangesAsync();
            await staged.ValidateAsync(default);

            await using var independent = second.CreateAsyncScope();
            var readDb = independent.ServiceProvider.GetRequiredService<KoratDbContext>();
            Assert.False(await readDb.Set<MemberActivation>().AnyAsync());
            Assert.Equal(1, await readDb.Set<MemberConsentDecision>().CountAsync());
            await NoCredentialsAsync(readDb);
            await tx.CommitAsync();
            staged.Mirror();

            await AssertActivatedAsync(independent.ServiceProvider, owner, member, command, request, original, staged);
            Assert.Equal(browserSessions, await readDb.AuthSessions.CountAsync());
            var grants = new EfMetadataRepository(second.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            Assert.Null(await grants.GetGrantAsync(new(staged.Activation.GrantId)));
            Assert.Null(await grants.GetActiveGrantAsync(new(request.SpaceId),
                SpaceMcpConsumerIdentity.DeriveOAuth(request.ClientId, member.Identity.User, new(request.SpaceId)), new(request.ServerId)));
            Assert.Empty(await grants.ListGrantsAsync(new(request.SpaceId)));
        });

    [Fact]
    public Task MemberActivationAllowsOneWinnerAcrossSimultaneousFreshAttempts() =>
        CompeteForMemberActivationAsync(restricted: false);

    [Fact]
    public Task MemberEnrollmentConcurrentIssuanceCommitsOnlyOneEmptyPolicy() =>
        CompeteForMemberActivationAsync(restricted: true);

    private static Task CompeteForMemberActivationAsync(bool restricted) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var one = await ApproveForActivationAsync(db, service, owner, member, consent, clock, restricted);
            var two = one with { Consent = FreshActivationConsent(consent, clock) };
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var original = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var blocker = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {request.Id} FOR UPDATE
                """, timeout.Token);

            async Task<(MemberActivationCommand Command, StagedMemberActivation Activation)?> Compete(
                IServiceProvider provider, MemberActivationCommand command)
            {
                try { return (command, await CommitActivationAsync(provider, member, command, timeout.Token)); }
                catch (SharingRejected e) when (e.Reason == SharingFailure.Conflict) { return null; }
                catch (Exception e) when (e.GetBaseException() is PostgresException
                    { SqlState: PostgresErrorCodes.SerializationFailure }) { return null; }
            }

            var compete1 = Compete(first, one);
            var compete2 = Compete(second, two);
            await WaitForActivationLockAsync(db, 2, timeout.Token, compete1, compete2);
            await blocker.CommitAsync(timeout.Token);
            var results = await Task.WhenAll(compete1, compete2);
            var winner = Assert.Single(results, result => result.HasValue)!.Value;
            await using var fresh = second.CreateAsyncScope();
            await AssertActivatedAsync(fresh.ServiceProvider, owner, member, winner.Command, request, original, winner.Activation);
            var replay = await Assert.ThrowsAsync<SharingRejected>(() =>
                CommitActivationAsync(first, member, one with { Consent = FreshActivationConsent(consent, clock) }));
            Assert.Equal(SharingFailure.Conflict, replay.Reason);
            if (restricted)
            {
                var policy = await AssertEmptyEnrollmentAsync(db, request);
                Assert.Equal(winner.Activation.Activation.GrantId, policy.GrantId);
            }
        });

    [Fact]
    public Task MemberActivationCannotReuseAnAttemptAcrossServicesInTheSameSpace() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var choices = (await service.ConsentOptionsAsync(member, default)).Publications;
            var target = Assert.Single(choices, choice => choice.Listing.Id == consent.PublicationId);
            var other = Assert.Single(choices, choice => choice.Listing.Id != consent.PublicationId);
            Assert.Equal(target.Review.Service.Space, other.Review.Service.Space);
            Assert.NotEqual(target.Review.Service.Server, other.Review.Service.Server);
            var otherConsent = FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id,
                Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            };
            var one = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var two = await ApproveForActivationAsync(db, service, owner, member, otherConsent, clock);
            // Even the other service's correct fingerprint and approval cannot redeem
            // the first protected form twice.
            var replay = two with { Consent = two.Consent with { AttemptId = one.Consent.AttemptId, RequestDigest = one.Consent.RequestDigest } };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            await using var scope = first.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var firstActivation = await StageActivationAsync(scope.ServiceProvider, member, one, ct);
            await writer.SaveChangesAsync(ct);
            var competing = CommitActivationAsync(second, member, replay, ct);
            await WaitForActivationLockAsync(writer, 1, ct, competing);
            await firstActivation.ValidateAsync(ct);
            await tx.CommitAsync(ct);
            firstActivation.Mirror();
            var lost = await Record.ExceptionAsync(() => competing);
            Assert.True(lost is SharingRejected { Reason: SharingFailure.Conflict } ||
                lost?.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }
                or PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_MemberConsentDecisions" });
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(second, member, replay));
            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync());
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync());
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberActivation));

            var secondActivation = await CommitActivationAsync(second, member, two);
            Assert.NotEqual(firstActivation.Activation.AuthorizationId, secondActivation.Activation.AuthorizationId);
            Assert.NotEqual(firstActivation.Activation.ConsentRevision, secondActivation.Activation.ConsentRevision);
            var grants = await db.Grants.AsNoTracking().ToDictionaryAsync(g => g.Id);
            var firstGrant = grants[firstActivation.Activation.GrantId];
            var secondGrant = grants[secondActivation.Activation.GrantId];
            Assert.Equal(2, grants.Count);
            Assert.Equal(firstGrant.ConsumerId, secondGrant.ConsumerId);
            Assert.Equal(target.Review.Service.Server.Value, firstGrant.McpServerId);
            Assert.Equal(other.Review.Service.Server.Value, secondGrant.McpServerId);
            Assert.Equal(firstActivation.Activation.Id, firstGrant.MemberActivationId);
            Assert.Equal(secondActivation.Activation.Id, secondGrant.MemberActivationId);

            // Both services share the same employee, Space and client. Only
            // the selected service loses its authorization on withdrawal.
            await service.DecideRequestAsync(member, one.RequestId, one.ApprovedVersion, "withdraw", ct);
            await AssertRetiredAsync(db, firstActivation.Activation, "withdrawn");
            Assert.Equal(secondGrant.Id, (await db.Grants.AsNoTracking().SingleAsync(g => g.Status == GrantStatus.Active, ct)).Id);
            Assert.Equal(secondActivation.Activation.AuthorizationId, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .AsNoTracking().SingleAsync(a => a.Status == OpenIddictConstants.Statuses.Valid, ct)).Id);
            Assert.Equal(secondActivation.Activation.Id, (await db.Set<MemberActivation>()
                .AsNoTracking().SingleAsync(a => a.RevokedAt == null, ct)).Id);
        }, secondService: true);

    [Fact]
    public Task MemberActivationRejectsChangedIntentLoginSelectionAndRecreatedRegistration() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var fresh = command.Consent;
            var intent = fresh.Request!;
            var auditSequence = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, owner, command));
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member with { LoginId = owner.LoginId }, command));
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, command with { ApprovedVersion = Guid.NewGuid() }));
            foreach (var swapped in new[]
            {
                fresh with { AttemptId = consent.AttemptId },
                fresh with { RequestDigest = consent.RequestDigest },
                fresh with { ExpiresAt = clock.Now.AddMinutes(5).AddSeconds(1) },
                fresh with { PublicationId = Guid.NewGuid() },
                fresh with { Fingerprint = new string('D', 64) },
                fresh with { ClientId = "other-test-application" },
                fresh with { ApplicationId = Guid.NewGuid().ToString() },
                fresh with { ApplicationVersion = "stale-registration-version" },
                fresh with { Request = intent with { RedirectDigest = new string('E', 64) } },
                fresh with { Request = intent with { Resource = ConsentOrigin + "/mcp/another-space" } },
                fresh with { Request = intent with { OfflineAccess = !intent.OfflineAccess } },
            })
                await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(second, member, command with { Consent = swapped }));

            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            await using var readScope = second.CreateAsyncScope();
            var reader = readScope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await AssertNoActivationAsync(reader, request, auditSequence);
            var applications = db.Set<OpenIddictEntityFrameworkCoreApplication>();
            var registration = await applications.AsNoTracking().SingleAsync(a => a.Id == fresh.ApplicationId);
            Assert.Equal(1, await applications.ExecuteDeleteAsync());
            db.ChangeTracker.Clear();
            db.Add(registration);
            await db.SaveChangesAsync();
            Assert.NotNull((await reader.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).RegistrationInvalidatedAt);
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, command));
            await AssertNoActivationAsync(reader, request, auditSequence);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberActivationRejectsLostSessionOrRecreatedAssignment(bool lostSession) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            if (lostSession)
            {
                Assert.Equal(1, await db.AuthSessions.Where(s => s.Id == member.SessionId)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, clock.Now)));
            }
            else
            {
                var sharing = new EfOrganizationSharing(first.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock);
                await sharing.ApplyAsync(owner, new RevokeInvitation(Guid.NewGuid(), request.AssignmentId));
                var invited = await sharing.ApplyAsync(owner, new InviteAccount(Guid.NewGuid(), request.SpaceId,
                    request.OrganizationId, request.BindingId, request.EmployeeId));
                Assert.NotEqual(request.AssignmentId, invited.InvitationId);
                await sharing.ApplyAsync(member, new AnswerInvitation(Guid.NewGuid(), invited.InvitationId!.Value, true));
            }
            var before = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            var failure = await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(second, member, command));
            if (lostSession) Assert.Equal(SharingFailure.Unauthenticated, failure.Reason);
            await AssertNoActivationAsync(db, request, before);
        });

    [Fact]
    public Task MemberActivationRejectsAnApprovalAfterTheReviewedSourceChanges() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var auditSequence = await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            var sources = new EfMetadataRepository(first.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var source = await sources.GetMcpServerAsync(new(request.ServerId));
            Assert.NotNull(source);
            source.RemoteUrl = SourceUrl + "/revised";
            await sources.UpsertMcpServerAsync(source);

            Assert.Empty((await service.ConsentOptionsAsync(member, default)).Publications);
            await Assert.ThrowsAsync<SharingRejected>(() => CommitActivationAsync(first, member, command));
            await using var read = second.CreateAsyncScope();
            await AssertNoActivationAsync(read.ServiceProvider.GetRequiredService<KoratDbContext>(), request, auditSequence);
        });

    private static async Task AssertActivatedAsync(IServiceProvider services, SharingActor owner, SharingActor member,
        MemberActivationCommand command, MemberServiceRequest request, MemberConsentDecision original,
        StagedMemberActivation staged)
    {
        var db = services.GetRequiredService<KoratDbContext>();
        Assert.Equivalent(request, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
        Assert.Equivalent(original, await db.Set<MemberConsentDecision>().AsNoTracking()
            .SingleAsync(d => d.Revision == request.ConsentRevision), strict: true);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
        Assert.Equivalent(staged.Activation, activation, strict: true);
        Assert.Equal(request.Id, activation.RequestId);
        Assert.Equal(request.Version, activation.ApprovedVersion);
        Assert.Equal(MemberActivation.UntilRevoked, activation.ExpiresAt);
        Assert.True(activation.IssuedAt < activation.ExpiresAt);
        Assert.Equal(request.AssignmentId, activation.AssignmentId);
        Assert.Equal(request.EmployeeId, activation.AccountId);
        Assert.Equal(request.MemberGeneration, activation.MemberGeneration);
        Assert.Equal(DateTimeOffset.MaxValue, activation.PathExpiresAt);
        Assert.Null(activation.RevokedAt);

        Assert.Equal(2, await db.Set<MemberConsentDecision>().CountAsync());
        var decision = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync(d => d.Revision == activation.ConsentRevision);
        Assert.True(decision.Approved);
        Assert.Equal(command.Consent.AttemptId, decision.AttemptId);
        Assert.Equal(command.Consent.RequestDigest, decision.RequestDigest);
        Assert.Equal(command.Consent.Fingerprint, decision.Fingerprint);
        Assert.Equal(request.EmployeeId, decision.AccountId);
        Assert.Equal(request.EmployeeLoginId, decision.LoginId);
        Assert.Equal(request.ApplicationId, decision.ApplicationId);
        Assert.Equal(request.ApplicationVersion, decision.ApplicationVersion);
        Assert.Equal(request.OrganizationId, decision.OrganizationId);
        Assert.Equal(request.SpaceId, decision.SpaceId);
        Assert.Equal(request.BindingId, decision.BindingId);
        Assert.Equal(request.AssignmentId, decision.AssignmentId);
        Assert.Equal(request.MemberGeneration, decision.MemberGeneration);
        Assert.Equal(request.PublicationId, decision.PublicationId);
        Assert.Equal(request.CandidateId, decision.CandidateId);

        var grant = await db.Grants.AsNoTracking().SingleAsync();
        Assert.Equal(activation.GrantId, grant.Id);
        Assert.Equal(activation.Id, grant.MemberActivationId);
        Assert.Equal(request.SpaceId, grant.SpaceId);
        Assert.Equal(request.ServerId, grant.McpServerId);
        Assert.Equal(request.DefinitionDigest, grant.ApprovedDefinitionDigest);
        Assert.Equal(owner.Identity.User.ToString(), grant.ApprovedByUserId);
        Assert.Equal(request.DecidedAt, grant.ApprovedAt);
        Assert.Equal(GrantStatus.Active, grant.Status);
        Assert.Null(grant.CreatedFromAccessRequestId);
        Assert.Null(grant.RevokedAt);
        var expectedConsumer = SpaceMcpConsumerIdentity.DeriveOAuth(request.ClientId, member.Identity.User, new SpaceId(request.SpaceId));
        Assert.Equal(expectedConsumer.Value, grant.ConsumerId);

        Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync());
        var authorizations = services.GetRequiredService<IOpenIddictAuthorizationManager>();
        var authorization = await authorizations.FindByIdAsync(activation.AuthorizationId);
        Assert.NotNull(authorization);
        Assert.Equal(request.ApplicationId, await authorizations.GetApplicationIdAsync(authorization));
        Assert.Equal(activation.IssuedAt, await authorizations.GetCreationDateAsync(authorization));
        var subject = request.EmployeeId.ToString("N");
        Assert.Equal(subject, await authorizations.GetSubjectAsync(authorization));
        Assert.Equal(OpenIddictConstants.Statuses.Valid, await authorizations.GetStatusAsync(authorization));
        Assert.Equal(OpenIddictConstants.AuthorizationTypes.Permanent, await authorizations.GetTypeAsync(authorization));
        string[] scopes = request.OfflineAccess ? [KoratOAuthConstants.McpScope, OpenIddictConstants.Scopes.OfflineAccess] : [KoratOAuthConstants.McpScope];
        Assert.Equal(scopes.Order(), (await authorizations.GetScopesAsync(authorization)).Order());
        var properties = await authorizations.GetPropertiesAsync(authorization);
        Assert.Equal(2, properties.Count);
        Assert.Equal("member", properties["korat:kind"].GetString());
        Assert.Equal(activation.Id.ToString("N"), properties["korat:activation"].GetString());
        Assert.DoesNotContain(KoratOAuthConstants.AuthorizationSpaceProperty, properties.Keys);
        Assert.Equal(subject, staged.Principal.GetClaim(OpenIddictConstants.Claims.Subject));
        Assert.Equal("member", staged.Principal.GetClaim("korat:kind"));
        Assert.Equal(activation.Id.ToString("N"), staged.Principal.GetClaim("korat:activation"));
        Assert.Equal(activation.AuthorizationId, staged.Principal.GetAuthorizationId());
        Assert.Equal(request.SpaceId, staged.Principal.GetClaim(KoratOAuthConstants.SpaceClaim));
        Assert.Equal(request.ClientId, staged.Principal.GetClaim(KoratOAuthConstants.ClientClaim));
        Assert.Equal(request.Resource, Assert.Single(staged.Principal.GetResources()));
        Assert.Equal(scopes.Order(), staged.Principal.GetScopes().Order());

        var audit = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberActivation);
        Assert.Equal("member_activation", audit.TargetType);
        Assert.Equal(activation.Id.ToString("N"), audit.TargetId);
        Assert.Equal(member.Identity.User.ToString(), audit.ActorId);
        Assert.Equal(request.SpaceId, audit.SpaceId);
        Assert.Equal(AuditOutcomes.Success, audit.Outcome);
        using var details = JsonDocument.Parse(audit.DetailsJson!);
        Assert.Equal(3, details.RootElement.EnumerateObject().Count());
        Assert.Equal(request.Id, details.RootElement.GetProperty("requestId").GetGuid());
        Assert.Equal(request.PublicationId, details.RootElement.GetProperty("publicationId").GetGuid());
        Assert.Equal(request.CandidateId, details.RootElement.GetProperty("candidateId").GetGuid());
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberConsentDecision &&
            e.TargetId == activation.ConsentRevision.ToString("N")));
        Assert.False(await db.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync());
        Assert.False(await db.Sessions.AnyAsync());
        Assert.False(await db.AccessRequests.AnyAsync());
        Assert.False(await db.AgentClients.AnyAsync());
    }

    private static async Task AssertNoActivationAsync(KoratDbContext db, MemberServiceRequest request, long auditSequence)
    {
        Assert.False(await db.Set<MemberActivation>().AnyAsync());
        await NoCredentialsAsync(db);
        Assert.False(await db.Sessions.AnyAsync());
        Assert.False(await db.AccessRequests.AnyAsync());
        var original = await db.Set<MemberConsentDecision>().AsNoTracking().SingleAsync();
        Assert.Equal(request.ConsentRevision, original.Revision);
        var approval = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
        Assert.Equal("approved", approval.Status);
        Assert.Equal(request.Version, approval.Version);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivation));
        Assert.Equal(auditSequence, await db.AuditChainHead.Select(h => h.LastSeq).SingleAsync());
    }
}
