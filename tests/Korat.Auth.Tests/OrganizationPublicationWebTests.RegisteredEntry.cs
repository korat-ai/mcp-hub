using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Oauth;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredEntryClosedHostAcceptsRequestsAndPreservesOwnerAccess(bool fixedUrl) =>
        WithRegisteredEntryAsync(async (writer, reader, closed, _) =>
        {
            using var owner = await SignInAsync(closed, "owner");
            using var reviewer = await SignInAsync(closed, "reviewer");
            using var employee = await SignInAsync(closed, "employee");
            using var closedBrowser = ConsentBrowser(closed, employee);
            using var enabledBrowser = ConsentBrowser(writer, employee);
            await using var db = Database(reader);
            var signInSessions = await LoginSessionsAsync(db, owner, reviewer, employee);

            var (requestUrl, _) = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var publication = await ShareForConsentAsync(closed, owner, reviewer, employee, "North");
            await SubmitServiceRequestAsync(closedBrowser, url: requestUrl);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal(publication, pending.PublicationId);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approval = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("approved", approval.Status);
            Assert.Equal(pending.Id, approval.Id);
            var (confirmationUrl, _) = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var form = await ConfirmationFormAsync(enabledBrowser, confirmationUrl);
            var closedPage = await ReadReturnPageAsync(closedBrowser, confirmationUrl);
            AssertReturnRow(closedPage, approval, "Approved. Connection is still unavailable.");
            Assert.DoesNotContain("member_activate", closedPage);
            using var denied = await PostConsentAsync(closedBrowser, form.Submit("member_activate", null));
            Assert.True(denied.StatusCode is BadRequest or Forbidden);
            Assert.Null(denied.Headers.Location);
            Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(employee)).Sent));

            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);

            var ownerSpace = fixedUrl ? owner.PrivateSpaceId : null;
            var resource = fixedUrl ? AdmissionResource + "/" + ownerSpace : AdmissionResource;
            var ownerCode = await ConfirmRenewalOwnerAsync(closed, owner, resource, fixedUrl);
            using var ownerClient = CreateRenewalClient(closed);
            var ownerTokens = await ExchangeRenewalCodeAsync(ownerClient, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            await ValidateRenewalOwnerAsync(reader, owner, resource, ownerTokens.Access!);
            await AssertEntryStatusAsync(closed, ownerTokens.Access, BadRequest, ownerSpace);
            await AssertEntryStatusAsync(closed, ownerTokens.Access, Unauthorized, employee.PrivateSpaceId);
            await AssertEntryStatusAsync(closed, ownerTokens.Access, Unauthorized, fixedUrl ? null : owner.PrivateSpaceId);
            Assert.False(await db.Sessions.AnyAsync());
            Assert.True(signInSessions.SetEquals(await LoginSessionsAsync(db, owner, reviewer, employee)));
        }, dcr: false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task RegisteredEntryEmployeeConfirmsAcrossHostsAndLosesOnlyServiceAccess(bool fixedUrl, bool ownerRevokes) =>
        WithRegisteredEntryAsync(async (writer, reader, closed, businessClock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokens = CreateRenewalClient(reader);
            await using var db = Database(reader);
            var signInSessions = await LoginSessionsAsync(db, owner, reviewer, employee);
            var space = await EnableAsync(owner);
            var reviewAssignment = await InviteAsync(owner, space, reviewer);
            var employeeAssignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, reviewAssignment, employeeAssignment, source.Id.Value);
            Assert.Equal(AdmissionSourceName, Assert.Single((await ReadServicesAsync(employee)).Catalog, p => p.Id == publication).Name);

            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            await SubmitServiceRequestAsync(browser, url: initial.Url);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal("pending", pending.Status);
            var awaiting = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var awaitingPage = await ReadReturnPageAsync(browser, awaiting.Url);
            AssertReturnRow(awaitingPage, Assert.Single((await ReadRequestsAsync(employee)).Sent), "Waiting for the owner");
            Assert.DoesNotContain("member_activate", awaitingPage);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);
            Assert.Equal(publication, pending.PublicationId);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approval = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(pending.Id, approval.Id);
            Assert.Equal("approved", approval.Status);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, initial.Url));
            await AssertEntryStatusAsync(reader, null, Unauthorized);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);

            var memberCode = await ConfirmRenewalAsync(browser, approval);
            await AssertConfirmationCommittedAsync(reader.Services, approval, memberCode.Value);
            var memberTokens = await ExchangeRenewalCodeAsync(tokens, memberCode);
            AssertRenewalSuccess(memberTokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, memberTokens.Access!, approval, accessOffline: true);
            Assert.Equal(employee.Id, binding.Key.AccountId);
            Assert.Equal(source.Id.Value, binding.Key.ServerId);
            Assert.Equal(space.SpaceId, binding.Key.SpaceId);
            Assert.Equal(ConsentClientId, binding.Key.ClientId);

            var ownerSpace = fixedUrl ? owner.PrivateSpaceId : null;
            var resource = fixedUrl ? AdmissionResource + "/" + ownerSpace : AdmissionResource;
            var ownerCode = await ConfirmRenewalOwnerAsync(writer, owner, resource, fixedUrl);
            var ownerTokens = await ExchangeRenewalCodeAsync(tokens, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerAuthorization = await ValidateRenewalOwnerAsync(reader, owner, resource, ownerTokens.Access!);
            Assert.NotEqual(ownerAuthorization, binding.Key.AuthorizationId);
            Assert.Equal(owner.PrivateSpaceId, binding.Key.SpaceId);
            await AssertEntryStatusAsync(reader, ownerTokens.Access, BadRequest, ownerSpace);
            await AssertEntryStatusAsync(reader, memberTokens.Access, BadRequest);
            await AssertEntryStatusAsync(reader, memberTokens.Access, Unauthorized, space.SpaceId);
            await AssertEntryStatusAsync(closed, memberTokens.Access, NotFound);
            await AssertEntryStatusAsync(closed, ownerTokens.Access, BadRequest, ownerSpace);

            using var renewal = CreateRenewalClient(writer);
            var rotated = await RotateRenewalAsync(renewal, memberTokens.Refresh!);
            AssertRenewalSuccess(rotated, offline: true);
            var current = await ValidateRenewalMemberAsync(reader, rotated.Access!, approval, accessOffline: true);
            Assert.Equal(binding.Key, current.Key);
            await AssertEntryStatusAsync(reader, rotated.Access, BadRequest);
            var original = await ReadLiveRenewalInputAsync(reader, rotated.Access!, TokenTypeIdentifiers.AccessToken, employee.Id);
            var originalRefresh = await ReadLiveRenewalInputAsync(reader, rotated.Refresh!,
                TokenTypeIdentifiers.RefreshToken, employee.Id);
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
            Assert.False(await db.Set<MemberInvalidationSchedule>().AnyAsync());
            var originalRequest = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == approval.Id);
            Assert.Equal(employeeAssignment, originalRequest.AssignmentId);
            using var recoveryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var recoveryToken = recoveryDeadline.Token;
            var schedulerClock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            using (var idleRecovery = RegisteredRecoveryHost(reader, schedulerClock,
                _ => throw new InvalidOperationException("Nothing has been revoked.")))
            {
                using var observations = new RecoveryMeasurements();
                await idleRecovery.StartAsync(recoveryToken);
                await AdvanceRecoveryAsync(schedulerClock, RecoveryPoll, RecoveryPoll, recoveryToken);
                observations.AssertOutcomes("idle");
                await idleRecovery.StopAsync(recoveryToken);
            }
            if (ownerRevokes)
            {
                // Closing the assignment removes admission even while OAuth records
                // still validate. This is distinct from withdrawing a single request.
                Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{employeeAssignment}/revoke",
                    new Operation(owner.Id, Guid.NewGuid())));
                Assert.Empty((await ReadServicesAsync(employee)).Catalog);
                Assert.Equal(original, await ReadLiveRenewalInputAsync(reader, rotated.Access!,
                    TokenTypeIdentifiers.AccessToken, employee.Id));
                Assert.Equal(originalRefresh, await ReadLiveRenewalInputAsync(reader, rotated.Refresh!,
                    TokenTypeIdentifiers.RefreshToken, employee.Id));
                await AssertRenewalGrantStatusAsync(reader, binding.Key.ActivationId, GrantStatus.Active);
                await AssertEntryStatusAsync(reader, memberTokens.Access, NotFound);
                await AssertEntryStatusAsync(writer, rotated.Access, NotFound);
            }
            else
            {
                Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
                Assert.Equal("withdrawn", Assert.Single((await ReadRequestsAsync(employee)).Sent).Status);
                await AssertRenewalFamilyRetiredAsync(reader, original);
                await AssertRenewalGrantStatusAsync(reader, binding.Key.ActivationId, GrantStatus.Revoked);
                await AssertEntryStatusAsync(reader, memberTokens.Access, Unauthorized);
                await AssertEntryStatusAsync(writer, rotated.Access, Unauthorized);
            }
            await using (var committed = Database(reader))
            {
                var work = await committed.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
                Assert.Equal((binding.Key.ActivationId, originalRequest.OrganizationId), (work.ActivationId, work.OrganizationId));
                Assert.Null(work.ClaimId);
                var schedule = await committed.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync();
                Assert.Equal(work.OrganizationId, schedule.OrganizationId);
                Assert.True(schedule.DueAt <= work.DueAt);
                var persistedRequest = await committed.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == approval.Id);
                var activation = await committed.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == work.ActivationId);
                Assert.Equal((approval.Id, employeeAssignment, employee.Id),
                    (activation.RequestId, activation.AssignmentId, activation.AccountId));
                Assert.Equal(binding.Approval.Grant.Value, activation.GrantId);
                Assert.Equal(binding.Key.AuthorizationId, activation.AuthorizationId);
                Assert.Equal(ownerRevokes, activation.RevokedAt is null);
                Assert.Equal(ownerRevokes ? null : "withdrawn", activation.RevocationReason);
                Assert.Null(activation.InvalidationCompletedAt);
                Assert.Equal(ownerRevokes ? 0 : 1, await committed.AuditEvents
                    .CountAsync(e => e.Action == AuditActions.MemberActivationRevoked));
                if (ownerRevokes)
                    Assert.Equal((originalRequest.Status, originalRequest.Version), (persistedRequest.Status, persistedRequest.Version));
            }
            await AssertEntryStatusAsync(reader, ownerTokens.Access, BadRequest, ownerSpace);

            async Task<long> AssertRetiredAccessAsync()
            {
                await AssertRenewalFamilyRetiredAsync(reader, original);
                await AssertRenewalFamilyRetiredAsync(reader, originalRefresh);
                await AssertEntryStatusAsync(reader, memberTokens.Access, Unauthorized);
                await AssertEntryStatusAsync(writer, rotated.Access, Unauthorized);
                await AssertEntryStatusAsync(reader, ownerTokens.Access, BadRequest, ownerSpace);

                await using var committed = Database(reader);
                var activation = await committed.Set<MemberActivation>().AsNoTracking()
                    .SingleAsync(a => a.Id == binding.Key.ActivationId);
                var reason = ownerRevokes ? "assignment_closed" : "withdrawn";
                Assert.Equal((originalRequest.Id, original.AuthorizationId, binding.Approval.Grant.Value),
                    (activation.RequestId, activation.AuthorizationId, activation.GrantId));
                Assert.Equal(reason, activation.RevocationReason);
                Assert.Null(activation.InvalidationCompletedAt);
                var businessNow = businessClock.GetUtcNow();
                var storedNow = businessNow.AddTicks(-(businessNow.Ticks % 10));
                Assert.Equal(storedNow, activation.RevokedAt);
                var grant = await committed.Grants.AsNoTracking().SingleAsync(g => g.Id == binding.Approval.Grant.Value);
                Assert.Equal(activation.Id, grant.MemberActivationId);
                Assert.Equal(GrantStatus.Revoked, grant.Status);
                Assert.Equal(activation.RevokedAt, grant.RevokedAt);
                Assert.Equal(ownerRevokes ? null : employee.Id.ToString("N"), grant.RevokedByUserId);
                if (ownerRevokes)
                {
                    var request = await committed.Set<MemberServiceRequest>().AsNoTracking()
                        .SingleAsync(r => r.Id == originalRequest.Id);
                    Assert.Equal((originalRequest.Status, originalRequest.Version), (request.Status, request.Version));
                }

                var audit = await committed.AuditEvents.AsNoTracking()
                    .SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked);
                Assert.Equal("member_activation", audit.TargetType);
                Assert.Equal(activation.Id.ToString("N"), audit.TargetId);
                Assert.Equal(binding.Key.SpaceId, audit.SpaceId);
                Assert.Equal(ownerRevokes ? AuditActorTypes.System : AuditActorTypes.User, audit.ActorType);
                Assert.Equal(ownerRevokes ? "member-assignment" : employee.Id.ToString("N"), audit.ActorId);
                Assert.Equal(ownerRevokes ? AuditAuthKinds.Internal : "sso", audit.AuthKind);
                Assert.Equal(AuditOutcomes.Success, audit.Outcome);
                using var details = JsonDocument.Parse(audit.DetailsJson!);
                Assert.Equal(reason, details.RootElement.GetProperty("reason").GetString());
                Assert.Equal(originalRequest.Id, details.RootElement.GetProperty("requestId").GetGuid());
                Assert.Equal(publication, details.RootElement.GetProperty("publicationId").GetGuid());
                return audit.Seq;
            }

            await AssertRestartedRegisteredRecoveryAsync(reader, binding, originalRequest.OrganizationId,
                AssertRetiredAccessAsync, schedulerClock, recoveryToken);
            var personal = await employee.Client.GetFromJsonAsync<SharingOverview>(Sharing);
            Assert.NotNull(personal);
            Assert.Equal(employee.Id, personal.AccountId);
            Assert.Equal(employee.PrivateSpaceId, Assert.Single(personal.OwnedSpaces).SpaceId);
            AssertRenewalDenied(await RotateRenewalAsync(tokens, rotated.Refresh!));
            await AssertEntryStatusAsync(reader, ownerTokens.Access, BadRequest, ownerSpace);
            var ownerRenewed = await RotateRenewalAsync(renewal, ownerTokens.Refresh!);
            AssertRenewalSuccess(ownerRenewed, offline: true);
            Assert.Equal(ownerAuthorization,
                await ValidateRenewalOwnerAsync(reader, owner, resource, ownerRenewed.Access!));
            await AssertEntryStatusAsync(closed, ownerRenewed.Access, BadRequest, ownerSpace);

            Assert.False(await db.Sessions.AnyAsync());
            Assert.False(await db.AccessRequests.AnyAsync());
            Assert.True(signInSessions.SetEquals(await LoginSessionsAsync(db, owner, reviewer, employee)));
        });

    private static async Task<HashSet<Guid>> LoginSessionsAsync(KoratDbContext db, params Account[] accounts)
    {
        var logins = await db.AuthSessions.AsNoTracking().Select(s => new { s.Id, s.UserId }).ToListAsync();
        Assert.Equal(accounts.Select(a => a.Id).Order(), logins.Select(s => s.UserId.Value).Order());
        return logins.Select(s => s.Id).ToHashSet();
    }

    [Theory]
    [InlineData("Sso:Issuer", null)]
    [InlineData("Sso:ClientId", " ")]
    [InlineData("Sso:ClientSecret", null)]
    [InlineData("Organizations:Enabled", "false")]
    [InlineData("Organizations:LinkedAccountsIssuer", "https://other.example.test")]
    [InlineData(MemberConsentWorkflow.EnabledKey, "false")]
    [InlineData(MemberConsentWorkflow.RequestsEnabledKey, null)]
    [InlineData("Korat:Cli:PublicOrigin", "http://hub.example.test")]
    [InlineData("Korat:Cli:PublicOrigin", "https://hub.example.test/other")]
    [InlineData("Korat:Cli:PublicOrigin", null)]
    [InlineData("in-memory", null)]
    [InlineData("unsigned", null)]
    public void RegisteredEntryCannotPartiallyEnableIssuanceOrRuntime(string condition, string? value)
    {
        using var rsa = RSA.Create(2048);
        using var cert = EntryCertificate(rsa, DateTimeOffset.UtcNow);
        var builder = EntryBuilder();
        if (condition.Contains(':')) builder.Configuration[condition] = value;
        Assert.Throws<InvalidOperationException>(() => SpaceWebEntry.Register(builder,
            useInMemoryStore: condition == "in-memory", condition == "unsigned" ? null : cert, enableMemberEntry: true));
        Assert.DoesNotContain(builder.Services, s => s.ServiceType == typeof(MemberAuthorizationIssuer) ||
            s.ServiceType == typeof(MemberTokenExchange) || s.ServiceType == typeof(IMemberSessionAuthority) ||
            s.ServiceType == typeof(IMemberServicePolicy));
    }
}
