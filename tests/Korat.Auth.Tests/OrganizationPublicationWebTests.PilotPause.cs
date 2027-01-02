using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberPilotOwnerRevocationWhileOffPreservesPeerOnEnable(bool alreadyConfirmed) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            // Match PostgreSQL timestamp precision when comparing the audit and revocation time.
            clock.Now = clock.Now.AddTicks(-(clock.Now.Ticks % 10));
            await using var setup = await start();
            using var owner = await SignInAsync(setup, "owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            using var peer = await SignInAsync(setup, "peer");
            using var browser = ConsentBrowser(setup, employee);
            using var peerBrowser = ConsentBrowser(setup, peer);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var peerAssignment = await InviteAsync(owner, space, peer);
            Assert.NotEqual(assignment, peerAssignment);
            var source = await AddSourceAsync(setup, space.SpaceId, name: "Runbooks");
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, source.Id.Value);
            Assert.NotEqual(publication, peerPublication);
            Assert.Equal(4, new[] { owner.PrivateSpaceId, reviewer.PrivateSpaceId, employee.PrivateSpaceId,
                peer.PrivateSpaceId }.Distinct().Count());

            var target = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var kept = await RequestRenewalApprovalAsync(peerBrowser, owner, peer, peerPublication, offline: true);
            Assert.Null(target.Confirmation);
            Assert.Null(kept.Confirmation);
            await using var db = Database(setup);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var activations = db.Set<MemberActivation>().AsNoTracking();
            var grants = db.Grants.AsNoTracking();
            var original = await requests.SingleAsync(r => r.Id == target.Id);
            var peerOriginal = await requests.SingleAsync(r => r.Id == kept.Id);
            var registration = await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().SingleAsync();
            Assert.Equal((registration.Id, registration.ConcurrencyToken, ConsentClientId),
                (original.ApplicationId, original.ApplicationVersion, original.ClientId));
            Assert.Equal((original.ApplicationId, original.ApplicationVersion, original.SourceRevision, original.ServerId),
                (peerOriginal.ApplicationId, peerOriginal.ApplicationVersion, peerOriginal.SourceRevision, peerOriginal.ServerId));
            Assert.Equal(source.Id.Value, original.ServerId);
            Assert.Equal((assignment, peerAssignment), (original.AssignmentId, peerOriginal.AssignmentId));
            Assert.False(await activations.AnyAsync());
            Assert.False(await grants.AnyAsync());

            void Configure(IConfiguration settings) => SetPilot(settings, original.OrganizationId, original.SpaceId,
                original.ServerId, original.SourceRevision);

            // The owner keeps a separate authorization across each profile change.
            using var ownerClient = CreateRenewalClient(setup);
            var ownerTokens = await ExchangeRenewalCodeAsync(ownerClient,
                await ConfirmRenewalOwnerAsync(setup, owner, AdmissionResource, fixedUrl: false));
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerAuthorization = await ValidateRenewalOwnerAsync(setup, owner, AdmissionResource, ownerTokens.Access!);
            var ownerFamily = await ReadRenewalFamilyIdsAsync(setup, ownerAuthorization);

            // Two distinct windows: before the first enable, or a pause after both confirmations.
            PilotConnection? previous = null;
            PilotConnection? surviving = null;
            if (alreadyConfirmed)
            {
                await using var enabled = await start(pilot: Configure);
                using var manager = await SignInAsync(enabled, "owner");
                using var member = await SignInAsync(enabled, "employee");
                using var colleague = await SignInAsync(enabled, "peer");
                await AssertPairAsync(enabled, manager, member, colleague,
                    target with { Confirmation = "returnToApp" }, kept with { Confirmation = "returnToApp" }, enabled: true);
                previous = await ConnectAsync(enabled, member, target, assignment);
                surviving = await ConnectAsync(enabled, colleague, kept, peerAssignment);
                Assert.NotEqual(previous.Activation.GrantId, surviving.Activation.GrantId);
                await AssertPairAsync(enabled, manager, member, colleague,
                    target with { Confirmation = "confirmed", AccessUntilRevoked = true }, kept with { Confirmation = "confirmed", AccessUntilRevoked = true }, enabled: true);
                AssertNoClusterCalls(enabled);
            }

            RequestRow withdrawn;
            DateTimeOffset revokedAt;
            await using (var off = await start())
            {
                using var manager = await SignInAsync(off, "owner");
                using var member = await SignInAsync(off, "employee");
                using var colleague = await SignInAsync(off, "peer");
                using var memberBrowser = ConsentBrowser(off, member);
                using var colleagueBrowser = ConsentBrowser(off, colleague);
                // Turning the entry off does not end access which is already confirmed.
                bool? lasting = alreadyConfirmed ? true : null;
                await AssertPairAsync(off, manager, member, colleague,
                    target with { AccessUntilRevoked = lasting }, kept with { AccessUntilRevoked = lasting }, enabled: false);
                await NoConfirmationAsync(memberBrowser, target);
                await NoConfirmationAsync(colleagueBrowser, kept);
                Assert.Equivalent(original, await requests.SingleAsync(r => r.Id == target.Id), strict: true);
                await AssertPeerStorageAsync();

                clock.Now += TimeSpan.FromSeconds(1);
                revokedAt = clock.Now;
                Assert.Equal(NoContent, await ActOnRequestAsync(manager, target, "revoke"));
                withdrawn = await AssertWithdrawalCheckAsync(manager, member, target.Id, alreadyConfirmed ? "pending" : "no_grants");
                Assert.NotEqual(target.Version, withdrawn.Version);
                Assert.Equal(target with
                {
                    Version = withdrawn.Version, Status = "withdrawn", WithdrawalCheck = withdrawn.WithdrawalCheck
                }, withdrawn);
                await AssertPairAsync(off, manager, member, colleague, withdrawn,
                    kept with { AccessUntilRevoked = lasting }, enabled: false);
                Assert.Equal(Conflict, await ActOnRequestAsync(manager, target, "revoke"));
                await AssertOwnerRevokedRequestAsync(db, original, manager, revokedAt);
                await AssertPeerStorageAsync();
                await AssertRetirementAsync(off);
                await NoConfirmationAsync(memberBrowser, target);
                await NoConfirmationAsync(colleagueBrowser, kept);
                AssertNoClusterCalls(off);
            }

            await using var resumed = await start(pilot: Configure);
            // Observe the restart before sign-in, the retry or a token request can change state.
            await AssertRetirementAsync(resumed);
            await AssertPeerStorageAsync();
            using var currentOwner = await SignInAsync(resumed, "owner");
            using var currentEmployee = await SignInAsync(resumed, "employee");
            using var currentPeer = await SignInAsync(resumed, "peer");
            using var currentReviewer = await SignInAsync(resumed, "reviewer");
            using var currentBrowser = ConsentBrowser(resumed, currentEmployee);
            Assert.Equal((reviewer.Id, reviewer.PrivateSpaceId), (currentReviewer.Id, currentReviewer.PrivateSpaceId));
            await AssertPairAsync(resumed, currentOwner, currentEmployee, currentPeer, withdrawn,
                kept with
                {
                    Confirmation = alreadyConfirmed ? "confirmed" : "returnToApp",
                    AccessUntilRevoked = alreadyConfirmed ? true : null
                }, enabled: true);
            AssertUnmatchedRequest(await NoConfirmationAsync(currentBrowser, target), target.Id, kept.Id);
            // Retry using the current version as well as the stale approval used during the pause.
            Assert.Equal(Conflict, await ActOnRequestAsync(currentOwner, withdrawn, "revoke"));
            if (alreadyConfirmed)
            {
                using var exchange = CreateRenewalClient(resumed);
                AssertRenewalDenied(await RotateRenewalAsync(exchange, previous!.Tokens.Refresh!));
                Assert.Equal(previous.Family, await ReadRenewalFamilyIdsAsync(resumed, previous.Activation.AuthorizationId));
                Assert.Equal(surviving!.Binding,
                    await ValidateRenewalMemberAsync(resumed, surviving.Tokens.Access!, kept, accessOffline: true));
                Assert.Equal(surviving.Family, await ReadRenewalFamilyIdsAsync(resumed, surviving.Activation.AuthorizationId));
            }
            else
            {
                // Only the peer needs to confirm. There must still be just one active grant.
                surviving = await ConnectAsync(resumed, currentPeer, kept, peerAssignment);
            }
            await AssertPairAsync(resumed, currentOwner, currentEmployee, currentPeer, withdrawn,
                kept with { Confirmation = "confirmed", AccessUntilRevoked = true }, enabled: true);
            Assert.Equal(ownerAuthorization, await ValidateRenewalOwnerAsync(resumed, currentOwner, AdmissionResource, ownerTokens.Access!));
            Assert.Equal(ownerFamily, await ReadRenewalFamilyIdsAsync(resumed, ownerAuthorization));
            Assert.Equivalent(registration, await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().SingleAsync(), strict: true);
            await AssertOwnerRevokedRequestAsync(db, original, currentOwner, revokedAt);
            await AssertRetirementAsync(resumed);
            await AssertPeerStorageAsync();
            Assert.False(await db.Sessions.AnyAsync());
            AssertNoClusterCalls(resumed);
            AssertNoClusterCalls(setup);

            async Task<PilotConnection> ConnectAsync(WebApplication host, Account account, RequestRow row, Guid path)
            {
                using var consent = ConsentBrowser(host, account);
                using var exchange = CreateRenewalClient(host);
                var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(consent, row));
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(host, tokens.Access!, row, accessOffline: true);
                var input = await ReadLiveRenewalInputAsync(host, tokens.Refresh!,
                    OpenIddict.Abstractions.OpenIddictConstants.TokenTypeIdentifiers.RefreshToken, account.Id);
                var activation = await activations.SingleAsync(a => a.RequestId == row.Id);
                Assert.Equal((row.Version, account.Id, path, binding.Key.ActivationId, input.AuthorizationId),
                    (activation.ApprovedVersion, activation.AccountId, activation.AssignmentId, activation.Id, activation.AuthorizationId));
                var grant = await grants.SingleAsync(g => g.Id == activation.GrantId);
                Assert.Equal(GrantStatus.Active, grant.Status);
                var family = await ReadRenewalFamilyIdsAsync(host, activation.AuthorizationId);
                return new(tokens, input, binding, activation, grant, family);
            }

            async Task AssertPairAsync(WebApplication host, Account manager, Account member, Account colleague,
                RequestRow expectedTarget, RequestRow expectedPeer, bool enabled)
            {
                Assert.Equal(enabled, host.Services.GetService<MemberEntryPilot>() is not null);
                Assert.Equal((owner.Id, owner.PrivateSpaceId), (manager.Id, manager.PrivateSpaceId));
                Assert.Equal((employee.Id, employee.PrivateSpaceId), (member.Id, member.PrivateSpaceId));
                Assert.Equal((peer.Id, peer.PrivateSpaceId), (colleague.Id, colleague.PrivateSpaceId));
                var inbox = await ReadRequestsAsync(manager);
                Assert.False(inbox.RegistrationChanged);
                Assert.Equal(new[] { expectedTarget, expectedPeer }.OrderBy(r => r.Id), inbox.Received.OrderBy(r => r.Id));
                foreach (var (account, expected) in new[] { (member, expectedTarget), (colleague, expectedPeer) })
                {
                    var sent = await ReadRequestsAsync(account);
                    Assert.False(sent.RegistrationChanged);
                    Assert.Equal(expected, Assert.Single(sent.Sent));
                    Assert.Empty(sent.Received);
                    var service = Assert.Single((await ReadServicesAsync(account)).Catalog);
                    Assert.Equal((expected.PublicationId, "Runbooks"), (service.Id, service.Name));
                }
                await AssertRevocationOfferAsync(manager, "received", expectedTarget.Id, expectedTarget.Status == "approved");
                await AssertRevocationOfferAsync(manager, "received", expectedPeer.Id, true);
            }

            async Task AssertRetirementAsync(WebApplication host)
            {
                if (alreadyConfirmed)
                {
                    var retired = await activations.SingleAsync(a => a.RequestId == target.Id);
                    Assert.Equal(previous!.Activation.Id, retired.Id);
                    Assert.Equal(revokedAt, retired.RevokedAt);
                    Assert.Equal("owner_revoked", retired.RevocationReason);
                    var grant = await grants.SingleAsync(g => g.Id == retired.GrantId);
                    Assert.Equal(GrantStatus.Revoked, grant.Status);
                    Assert.Equal(revokedAt, grant.RevokedAt);
                    await AssertRenewalFamilyRetiredAsync(host, previous.Input);
                    var audit = Assert.Single(await db.AuditEvents.AsNoTracking()
                        .Where(e => e.Action == AuditActions.MemberActivationRevoked).ToListAsync());
                    Assert.Equal((owner.Id.ToString("N"), retired.Id.ToString("N")), (audit.ActorId, audit.TargetId));
                    var pending = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
                    Assert.Equal(retired.Id, pending.ActivationId);
                }
                else
                {
                    Assert.False(await activations.AnyAsync(a => a.RequestId == target.Id));
                    Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked));
                    Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
                }
            }

            async Task AssertPeerStorageAsync()
            {
                Assert.Equivalent(peerOriginal, await requests.SingleAsync(r => r.Id == kept.Id), strict: true);
                var count = (previous is null ? 0 : 1) + (surviving is null ? 0 : 1);
                Assert.Equal(count, await activations.CountAsync());
                Assert.Equal(count, await grants.CountAsync());
                if (surviving is null) return;
                Assert.Equivalent(surviving.Activation, await activations.SingleAsync(a => a.RequestId == kept.Id), strict: true);
                Assert.Equivalent(surviving.Grant, await grants.SingleAsync(g => g.Id == surviving.Grant.Id), strict: true);
            }
        }, dcr: false, useHttps: false);

    private sealed record PilotConnection(RenewalResponse Tokens, RenewalInput Input, LiveMemberBinding Binding,
        MemberActivation Activation, GrantRecord Grant, string[] Family)
    {
        public override string ToString() => nameof(PilotConnection);
    }

    private static async Task<string> NoConfirmationAsync(HttpClient browser, RequestRow row)
    {
        var (url, _) = BeginRenewalAuthorization(row.Resource, row.OfflineAccess, clientId: row.ClientId);
        var page = await ReadReturnPageAsync(browser, url);
        Assert.DoesNotContain("member_activate", page);
        return page;
    }
}
