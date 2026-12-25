using System.Data;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task OwnerRevocationRetiresTheConfirmationCommittedWhileItWaited() =>
        WithActivationStoreAsync(async (observer, service, owner, member, consent, clock, first, _) =>
        {
            var approval = await ApproveForActivationAsync(observer, service, owner, member, consent, clock);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            await using var scope = first.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var staged = await StageActivationAsync(scope.ServiceProvider, member, approval, ct);
            await writer.SaveChangesAsync(ct);

            // Confirmation has taken the request lock, but an independent reader
            // cannot see its grant yet. The public approval version never changes.
            var decision = service.DecideRequestAsync(owner, approval.RequestId, approval.ApprovedVersion, "revoke", ct);
            await WaitForActivationLockAsync(observer, 1, ct, decision);
            Assert.False(await observer.Set<MemberActivation>().AnyAsync(ct));
            await staged.ValidateAsync(ct);
            await tx.CommitAsync(ct);
            staged.Mirror();
            await decision.WaitAsync(ct);

            var retired = await observer.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(staged.Activation.Id, retired.Id);
            Assert.Equal(approval.ApprovedVersion, retired.ApprovedVersion);
            Assert.Equal("owner_revoked", retired.RevocationReason);
            Assert.NotNull(retired.RevokedAt);
            var grant = await observer.Grants.AsNoTracking().SingleAsync(ct);
            Assert.Equal(retired.GrantId, grant.Id);
            Assert.Equal(GrantStatus.Revoked, grant.Status);
            Assert.Equal(owner.Identity.User.ToString(), grant.RevokedByUserId);
            Assert.Equal(retired.Id, (await observer.Set<MemberInvalidationProgress>().SingleAsync(ct)).ActivationId);
            Assert.Equal("withdrawn", (await observer.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(ct)).Status);
            Assert.Equal(1, await observer.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct));
        });

    [Fact]
    public Task OwnerRevocationRequiresCurrentOwnerAndApprovedVersion() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            clock.Now = clock.Now.AddTicks(-(clock.Now.Ticks % 10));
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var stranger = await SignInAsync(writer, "stranger");
            using var browser = ConsentBrowser(writer, employee);
            var publication = await ShareForConsentAsync(writer, owner, reviewer, employee, "North");
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            await AssertRevocationOfferAsync(owner, "received", pending.Id, false);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, pending, "revoke"));
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "deny"));
            var denied = Assert.Single((await ReadRequestsAsync(owner)).Received);
            await AssertRevocationOfferAsync(owner, "received", denied.Id, false);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, denied, "revoke"));

            clock.Now += TimeSpan.FromSeconds(1);
            await SubmitServiceRequestAsync(browser);
            var next = Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Status == "pending");
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, next, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == next.Id);
            await AssertRevocationOfferAsync(owner, "received", approved.Id, true);
            await AssertRevocationOfferAsync(employee, "sent", approved.Id, false);
            var endpoint = $"{Requests}/{approved.Id}/revoke";
            var command = new { AccountId = owner.Id, approved.Version };
            await using var db = Database(reader);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var before = await requests.SingleAsync(r => r.Id == approved.Id);
            var auditCount = await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest);

            using var visitor = writer.GetTestClient();
            visitor.BaseAddress = new Uri(ConsentOrigin);
            Assert.Equal(Unauthorized, await PostAsync(visitor, endpoint, command));
            var session = owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ")
                .Single(c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));
            visitor.DefaultRequestHeaders.Add("Cookie", session);
            Assert.Equal(Forbidden, await PostAsync(visitor, endpoint, command));
            using var noCsrf = ConsentBrowser(writer, owner);
            Assert.Equal(BadRequest, await PostAsync(noCsrf, endpoint, command));
            noCsrf.DefaultRequestHeaders.Add(CsrfHeader, owner.Client.DefaultRequestHeaders.GetValues(CsrfHeader).Single());
            noCsrf.DefaultRequestHeaders.Add("Authorization", "Bearer synthetic");
            Assert.Equal(Forbidden, await PostAsync(noCsrf, endpoint, command));
            Assert.Equal(BadRequest, await PostAsync(owner.Client, endpoint, new { AccountId = owner.Id }));
            Assert.Equal(BadRequest, await PostAsync(owner.Client, endpoint, new { AccountId = owner.Id, approved.Version, Extra = true }));
            Assert.Equal(Conflict, await PostAsync(owner.Client, endpoint, new { AccountId = employee.Id, approved.Version }));
            foreach (var other in new[] { employee, reviewer, stranger })
                Assert.Equal(NotFound, await ActOnRequestAsync(other, approved, "revoke"));
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, approved, "withdraw"));
            // The pending version remains a valid employee withdrawal choice, but cannot cancel an approval as owner.
            Assert.Equal(next.Version, before.ReviewedVersion);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, next, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approved with { Version = Guid.NewGuid() }, "revoke"));
            writer.Configuration[RequestSwitch] = "false";
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, approved, "revoke"));
            writer.Configuration[RequestSwitch] = "true";
            Assert.Equivalent(before, await requests.SingleAsync(r => r.Id == approved.Id), strict: true);
            Assert.Equal(auditCount, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest));

            clock.Now = approved.ExpiresAt;
            using var currentOwner = await SignInAsync(reader, "owner");
            var expired = Assert.Single((await ReadRequestsAsync(currentOwner)).Received, r => r.Id == approved.Id);
            Assert.Equal("expired", expired.Status);
            await AssertRevocationOfferAsync(currentOwner, "received", expired.Id, false);
            Assert.Equal(Conflict, await ActOnRequestAsync(currentOwner, expired, "revoke"));
            Assert.Equivalent(before, await requests.SingleAsync(r => r.Id == approved.Id), strict: true);
            Assert.Equal(auditCount, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest));
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
            Assert.Equal(publication, expired.PublicationId);
        });

    [Theory]
    [InlineData("publication")]
    [InlineData("recipient")]
    [InlineData("registration")]
    public Task OwnerRevocationRejectsStaleAuthority(string changed) =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var ownerOnReader = await SignInAsync(reader, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var approved = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            await AssertRevocationOfferAsync(owner, "received", approved.Id, true);
            await using var db = Database(reader);
            if (changed == "publication")
                Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
            else if (changed == "recipient")
                Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke",
                    new Operation(owner.Id, Guid.NewGuid())));
            else
            {
                await using var scope = writer.Services.CreateAsyncScope();
                var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
                await SpaceMcpOAuthClientSeeder.UpsertAsync(manager, new SpaceMcpOAuthOptions
                {
                    ClientId = ConsentClientId, DisplayName = "Synthetic editor updated", RedirectUris = [ConsentCallback]
                }, CancellationToken.None);
            }
            Assert.Empty((await ReadRequestsAsync(ownerOnReader)).Received);
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            var before = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var audits = await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest);
            Assert.True(await ActOnRequestAsync(owner, approved, "revoke") is NotFound or Conflict);
            Assert.True(await ActOnRequestAsync(ownerOnReader, approved, "revoke") is NotFound or Conflict);
            Assert.Equivalent(before, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
            Assert.Equal(audits, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberServiceRequest));
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task OwnerRevocationBeforeConfirmationRejectsOldFormAndAllowsFreshApproval() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            clock.Now = clock.Now.AddTicks(-(clock.Now.Ticks % 10));
            using var owner = await SignInAsync(writer, "owner");
            using var ownerOnReader = await SignInAsync(reader, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var browser = ConsentBrowser(writer, employee);
            using var exchange = CreateRenewalClient(reader);
            using var publisher = await SignInAsync(writer, "publisher");
            using var reviewer = await SignInAsync(writer, "reviewer");
            var space = await EnableAsync(owner);
            var author = await InviteAsync(owner, space, publisher);
            var review = await InviteAsync(owner, space, reviewer);
            var recipient = await InviteAsync(owner, space, employee);
            await AddSourceAsync(writer, space.SpaceId);
            var publication = await SubmitAsync(owner, publisher, await AssignmentAsync(owner, review, recipient, author));
            Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            Assert.Empty((await ReadRequestsAsync(publisher)).Received);
            Assert.Equal(NotFound, await ActOnRequestAsync(publisher, approval, "revoke"));
            var form = await ConfirmationFormAsync(browser, BeginRenewalAuthorization(approval.Resource, offline: true).Url);
            await using var db = Database(reader);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var original = await requests.SingleAsync();
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertRevocationOfferAsync(owner, "received", approval.Id, true);
            await AssertRevocationOfferAsync(ownerOnReader, "received", approval.Id, true);

            clock.Now += TimeSpan.FromSeconds(1);
            var writes = await Task.WhenAll(ActOnRequestAsync(owner, approval, "revoke"),
                ActOnRequestAsync(ownerOnReader, approval, "revoke"));
            Assert.True((writes[0], writes[1]) is (NoContent, Conflict) or (Conflict, NoContent));
            var withdrawn = await AssertWithdrawalCheckAsync(owner, employee, approval.Id, "no_grants");
            Assert.Equal(withdrawn, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader, approval.Id, "no_grants"));
            await AssertRevocationOfferAsync(owner, "received", approval.Id, false);
            await AssertRevocationOfferAsync(employee, "sent", approval.Id, false);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approval, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, withdrawn, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(employee, approval, "withdraw"));
            await AssertOwnerRevokedRequestAsync(db, original, owner, clock.Now);
            using var rejected = await PostConsentAsync(browser, form.Submit("member_activate", null));
            Assert.Equal(Conflict, rejected.StatusCode);
            Assert.Null(rejected.Headers.Location);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
            Assert.False(await db.Set<MemberInvalidationSchedule>().AnyAsync());
            await NoCredentialsAsync(db);

            clock.Now += TimeSpan.FromSeconds(1);
            var fresh = await RequestRenewalApprovalAsync(browser, owner, employee, approval.PublicationId, offline: true);
            Assert.NotEqual(approval.Id, fresh.Id);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approval, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, fresh with { Version = approval.Version }, "revoke"));
            var result = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, fresh));
            AssertRenewalSuccess(result, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, result.Access!, fresh, accessOffline: true);
            Assert.Equal(fresh.Id, (await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).RequestId);
            Assert.Equal(original.AssignmentId, binding.Path.Id);
            Assert.Equal(withdrawn, await AssertWithdrawalCheckAsync(owner, employee, approval.Id, "no_grants"));
            await AssertRevocationOfferAsync(ownerOnReader, "received", fresh.Id, true);
            await AssertOwnerRevokedRequestAsync(db, original, owner, withdrawnAt: clock.Now.AddSeconds(-1));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerRevocationRetiresOnlySelectedApprovalAndPreservesIndependentAccess(bool exchanged) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            clock.Now = clock.Now.AddTicks(-(clock.Now.Ticks % 10));
            using var owner = await SignInAsync(writer, "owner");
            using var ownerOnReader = await SignInAsync(reader, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var browser = ConsentBrowser(writer, employee);
            using var peerBrowser = ConsentBrowser(writer, colleague);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var peerAssignment = await InviteAsync(owner, space, colleague);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, source.Id.Value);
            var original = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var code = await ConfirmRenewalAsync(browser, original);
            var tokens = exchanged ? await ExchangeRenewalCodeAsync(exchange, code) : null;
            if (tokens is not null) AssertRenewalSuccess(tokens, offline: true);
            var oldInput = exchanged
                ? await ReadLiveRenewalInputAsync(reader, tokens!.Refresh!, TokenTypeIdentifiers.RefreshToken, employee.Id)
                : await ReadLiveRenewalInputAsync(reader, code.Value, TokenTypeIdentifiers.Private.AuthorizationCode, employee.Id);

            // Give a second employee the very same service, then give the original employee a namesake service.
            clock.Now += TimeSpan.FromMilliseconds(10);
            var peer = await RequestRenewalApprovalAsync(peerBrowser, owner, colleague, peerPublication, offline: true);
            var peerTokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(peerBrowser, peer));
            AssertRenewalSuccess(peerTokens, offline: true);
            var peerBinding = await ValidateRenewalMemberAsync(writer, peerTokens.Access!, peer, accessOffline: true);
            // Display names are unique inside a Space. Test both a sibling on the
            // same assignment and an actual namesake in a different Space.
            var siblingSource = await AddSourceAsync(writer, space.SpaceId, name: SourceName + " alternate");
            var siblingPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, siblingSource.Id.Value);
            var sibling = await RequestRenewalApprovalAsync(browser, owner, employee, siblingPublication, offline: true);
            var siblingTokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, sibling));
            AssertRenewalSuccess(siblingTokens, offline: true);
            var siblingBinding = await ValidateRenewalMemberAsync(reader, siblingTokens.Access!, sibling, accessOffline: true);
            Assert.Equal(assignment, siblingBinding.Path.Id);
            using var otherOwner = await SignInAsync(writer, "other-owner");
            var otherPublication = await ShareForConsentAsync(writer, otherOwner, reviewer, employee, "South");
            var other = await RequestRenewalApprovalAsync(browser, otherOwner, employee, otherPublication, offline: true);
            Assert.Equal(original.Name, other.Name);
            Assert.NotEqual(original.PublicationId, other.PublicationId);
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, other, "revoke"));
            var otherTokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, other));
            AssertRenewalSuccess(otherTokens, offline: true);
            var otherBinding = await ValidateRenewalMemberAsync(reader, otherTokens.Access!, other, accessOffline: true);
            var ownerCode = await ConfirmRenewalOwnerAsync(writer, owner, original.Resource, fixedUrl: false);
            var ownerTokens = await ExchangeRenewalCodeAsync(exchange, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerAuthorization = await ValidateRenewalOwnerAsync(reader, owner, original.Resource, ownerTokens.Access!);

            await using var db = Database(reader);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var before = await requests.SingleAsync(r => r.Id == original.Id);
            var beforePeer = await requests.SingleAsync(r => r.Id == peer.Id);
            var beforeSibling = await requests.SingleAsync(r => r.Id == sibling.Id);
            var beforeOther = await requests.SingleAsync(r => r.Id == other.Id);
            Assert.Equal(before.SpaceId, beforeSibling.SpaceId);
            Assert.NotEqual(before.SpaceId, beforeOther.SpaceId);
            Assert.NotEqual(before.OrganizationId, beforeOther.OrganizationId);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == original.Id);
            Assert.Equal(oldInput.AuthorizationId, activation.AuthorizationId);
            Assert.Equal(original.Version, activation.ApprovedVersion);
            var oldIdentity = exchanged
                ? await ValidateRenewalAccessAsync(writer, tokens!.Access!, employee.Id, original.Resource, offline: true)
                : null;
            await AssertRevocationOfferAsync(owner, "received", original.Id, true);
            await AssertRevocationOfferAsync(employee, "sent", original.Id, false);
            clock.Now += TimeSpan.FromMilliseconds(10);
            var revokedAt = clock.Now;
            Assert.Equal(NoContent, await ActOnRequestAsync(ownerOnReader, original, "revoke"));
            var withdrawn = await AssertWithdrawalCheckAsync(owner, employee, original.Id, "pending");
            Assert.Equal(withdrawn, await AssertWithdrawalCheckAsync(ownerOnReader, employee, original.Id, "pending"));
            await AssertRevocationOfferAsync(owner, "received", original.Id, false);
            await AssertRevocationOfferAsync(owner, "received", peer.Id, true);
            await AssertRevocationOfferAsync(owner, "received", sibling.Id, true);
            await AssertRevocationOfferAsync(otherOwner, "received", other.Id, true);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, original, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(ownerOnReader, withdrawn, "revoke"));
            await AssertOwnerRevokedRequestAsync(db, before, owner, revokedAt);
            await AssertRenewalFamilyRetiredAsync(reader, oldInput);
            var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == activation.Id);
            Assert.Equal(revokedAt, retired.RevokedAt);
            Assert.Null(retired.InvalidationCompletedAt);
            Assert.Equal("owner_revoked", retired.RevocationReason);
            Assert.NotEqual(activation.Version, retired.Version);
            activation.Version = retired.Version;
            activation.RevokedAt = retired.RevokedAt;
            activation.RevocationReason = retired.RevocationReason;
            Assert.Equivalent(activation, retired, strict: true);
            var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == retired.GrantId);
            Assert.Equal(GrantStatus.Revoked, grant.Status);
            Assert.Equal(revokedAt, grant.RevokedAt);
            Assert.Equal(owner.Id.ToString("N"), grant.RevokedByUserId);
            var retirementAudit = Assert.Single(await db.AuditEvents.Where(e =>
                e.Action == AuditActions.MemberActivationRevoked && e.TargetId == retired.Id.ToString("N")).ToListAsync());
            Assert.Equal(owner.Id.ToString("N"), retirementAudit.ActorId);
            Assert.Equal("sso", retirementAudit.AuthKind);
            using (var details = JsonDocument.Parse(retirementAudit.DetailsJson!))
            {
                Assert.Equal("owner_revoked", details.RootElement.GetProperty("reason").GetString());
                Assert.Equal(original.Id, details.RootElement.GetProperty("requestId").GetGuid());
                Assert.Equal(original.PublicationId, details.RootElement.GetProperty("publicationId").GetGuid());
            }
            var queued = Assert.Single(await db.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync());
            Assert.Equal((before.OrganizationId, retired.Id), (queued.OrganizationId, queued.ActivationId));
            Assert.Equal(before.OrganizationId, (await db.Set<MemberInvalidationSchedule>().SingleAsync()).OrganizationId);
            Assert.Null(await ReadOwnerAssignmentCloseAsync(db, assignment));
            Assert.Null(await ReadOwnerAssignmentCloseAsync(db, peerAssignment));
            Assert.Equivalent(beforePeer, await requests.SingleAsync(r => r.Id == peer.Id), strict: true);
            Assert.Equivalent(beforeSibling, await requests.SingleAsync(r => r.Id == sibling.Id), strict: true);
            Assert.Equivalent(beforeOther, await requests.SingleAsync(r => r.Id == other.Id), strict: true);
            await AssertRenewalGrantStatusAsync(reader, peerBinding.Key.ActivationId, GrantStatus.Active);
            await AssertRenewalGrantStatusAsync(reader, siblingBinding.Key.ActivationId, GrantStatus.Active);
            await AssertRenewalGrantStatusAsync(reader, otherBinding.Key.ActivationId, GrantStatus.Active);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser,
                BeginRenewalAuthorization(original.Resource, offline: true).Url));
            if (exchanged)
            {
                AssertRenewalDenied(await RotateRenewalAsync(exchange, tokens!.Refresh!));
                await using var scope = reader.Services.CreateAsyncScope();
                var policy = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                Assert.Null(await policy.ResolveMemberAccessAsync(oldIdentity!, new Uri(ConsentOrigin), original.Resource, default));
            }
            else
                AssertRenewalDenied(await ExchangeRenewalCodeAsync(exchange, code));

            // Reissuing that same approval must use the old assignment, and a retry against the old row cannot retire it again.
            clock.Now += TimeSpan.FromMilliseconds(10);
            var fresh = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var freshTokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, fresh));
            AssertRenewalSuccess(freshTokens, offline: true);
            var freshBinding = await ValidateRenewalMemberAsync(reader, freshTokens.Access!, fresh, accessOffline: true);
            Assert.NotEqual(original.Id, fresh.Id);
            Assert.NotEqual(retired.Id, freshBinding.Key.ActivationId);
            Assert.Equal(assignment, freshBinding.Path.Id);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, original, "revoke"));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, fresh with { Version = original.Version }, "revoke"));
            Assert.Equal(withdrawn, await AssertWithdrawalCheckAsync(owner, employee, original.Id, "pending"));
            Assert.Equal(queued.ActivationId, (await db.Set<MemberInvalidationProgress>().SingleAsync()).ActivationId);
            await AssertOwnerRevokedRequestAsync(db, before, owner, revokedAt);

            var continuedPeer = await RotateRenewalAsync(exchange, peerTokens.Refresh!);
            AssertRenewalSuccess(continuedPeer, offline: true);
            Assert.Equal(peerBinding, await ValidateRenewalMemberAsync(reader, continuedPeer.Access!, peer, accessOffline: true));
            var continuedSibling = await RotateRenewalAsync(exchange, siblingTokens.Refresh!);
            AssertRenewalSuccess(continuedSibling, offline: true);
            Assert.Equal(siblingBinding, await ValidateRenewalMemberAsync(reader, continuedSibling.Access!, sibling, accessOffline: true));
            var continuedOther = await RotateRenewalAsync(exchange, otherTokens.Refresh!);
            AssertRenewalSuccess(continuedOther, offline: true);
            Assert.Equal(otherBinding, await ValidateRenewalMemberAsync(reader, continuedOther.Access!, other, accessOffline: true));
            var continuedOwner = await RotateRenewalAsync(exchange, ownerTokens.Refresh!);
            AssertRenewalSuccess(continuedOwner, offline: true);
            Assert.Equal(ownerAuthorization, await ValidateRenewalOwnerAsync(reader, owner, original.Resource, continuedOwner.Access!));
            await AssertRenewalGrantStatusAsync(reader, freshBinding.Key.ActivationId, GrantStatus.Active);
        });

    private static async Task AssertRevocationOfferAsync(Account account, string box, Guid requestId, bool expected)
    {
        using var response = await account.Client.GetAsync(Requests);
        Assert.Equal(OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var row = Assert.Single(document.RootElement.GetProperty(box).EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == requestId);
        if (expected)
            Assert.Equal(JsonValueKind.True, row.GetProperty("canRevokeApproval").ValueKind);
        else
            Assert.False(row.TryGetProperty("canRevokeApproval", out _));
    }

    private static async Task AssertOwnerRevokedRequestAsync(KoratDbContext db, MemberServiceRequest original,
        Account owner, DateTimeOffset withdrawnAt)
    {
        var actual = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == original.Id);
        Assert.Equal("withdrawn", actual.Status);
        Assert.Equal(withdrawnAt, actual.WithdrawnAt);
        Assert.NotEqual(original.Version, actual.Version);
        Assert.Equal(original.DecidedAt, actual.DecidedAt);
        Assert.Equal(original.DecidedBy, actual.DecidedBy);
        Assert.Equal(original.ReviewedVersion, actual.ReviewedVersion);
        // Compare the rest of the durable decision and target with the original snapshot.
        actual.Status = original.Status;
        actual.Version = original.Version;
        actual.WithdrawnAt = original.WithdrawnAt;
        Assert.Equivalent(original, actual, strict: true);
        var audits = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberServiceRequest &&
            e.TargetId == original.Id.ToString("N")).OrderBy(e => e.Seq).ToArrayAsync();
        Assert.Equal(3, audits.Length);
        var actions = new List<string>();
        foreach (var audit in audits)
        {
            using var details = JsonDocument.Parse(audit.DetailsJson!);
            var payload = details.RootElement;
            actions.Add(payload.GetProperty("action").GetString()!);
            Assert.Equal(original.PublicationId, payload.GetProperty("publicationId").GetGuid());
            Assert.Equal(original.CandidateId, payload.GetProperty("candidateId").GetGuid());
        }
        Assert.Equal(new[] { "submit", "approve", "revoke" }, actions);
        Assert.Equal(owner.Id.ToString("N"), audits[2].ActorId);
        Assert.Equal("user", audits[2].ActorType);
        Assert.Equal("sso", audits[2].AuthKind);
        Assert.Equal("success", audits[2].Outcome);
        Assert.Equal(original.SpaceId, audits[2].SpaceId);
    }
}
