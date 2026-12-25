using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("normal", 0)]
    [InlineData("audit", 0)]
    [InlineData("history", 0)]
    [InlineData("normal", -1)]
    [InlineData("normal", 1)]
    public Task MemberPilotReconfirmsOnlyTheRepublishedServiceOnTheSameAssignment(
        string scenario, int withdrawalClockOffset) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            var fixture = await PreparePilotWebAsync(start, CancellationToken.None);
            await using var pilot = await start(pilot: settings => SetPilot(settings, fixture.Space.OrganizationId!.Value,
                fixture.Space.SpaceId, fixture.Server, fixture.Revision));
            using var employee = await SignInAsync(pilot, "employee");
            using var owner = await SignInAsync(pilot, "owner");
            using var reviewer = await SignInAsync(pilot, "reviewer");
            using var peer = await SignInAsync(pilot, "peer");
            using var browser = ConsentBrowser(pilot, employee);
            await using var db = Database(pilot);
            using var otherBrowser = ConsentBrowser(pilot, peer);
            using var exchange = CreateRenewalClient(pilot);
            var peerIssue = await IssueOwnerTransactionActivationAsync(pilot, owner, peer, otherBrowser,
                exchange, fixture.PeerPublication);
            clock.Now += TimeSpan.FromSeconds(2);
            var first = await IssueOwnerTransactionActivationAsync(pilot, owner, employee, browser,
                exchange, fixture.Publication);
            var original = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == first.Id);
            var initial = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("confirmed", initial.Confirmation);
            var employeeIdentity = await ValidateRenewalAccessAsync(pilot, first.Tokens.Access!, employee.Id,
                initial.Resource, offline: true);
            async Task AssertPreviousAccessClosedAsync()
            {
                await using var scope = pilot.Services.CreateAsyncScope();
                var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                Assert.Null(await publications.ResolveMemberAccessAsync(employeeIdentity, new Uri(ConsentOrigin),
                    initial.Resource, default));
            }

            // The owner may withdraw from a host whose clock differs from the issuer's.
            var offset = TimeSpan.FromSeconds(withdrawalClockOffset);
            clock.Now += offset;
            Assert.Equal(NoContent, await ActAsync(owner, fixture.Publication, "withdraw"));
            clock.Now -= offset;
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            await AssertPreviousAccessClosedAsync();
            var published = await PublishForRenewalAsync(owner, reviewer, fixture.Review, fixture.Assignment, fixture.Server);
            clock.Now += TimeSpan.FromSeconds(2);
            Assert.NotEqual(fixture.Publication, published);
            var withdrawn = await db.Set<OrganizationPublication>().AsNoTracking()
                .SingleAsync(p => p.Id == fixture.Publication);
            var replacement = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == published);
            Assert.Equal(original.IssuedAt + offset, withdrawn.WithdrawnAt);
            Assert.Equal(replacement.AssignedAt + offset, withdrawn.WithdrawnAt);
            Assert.Equal(published, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            var next = await RequestRenewalApprovalAsync(browser, owner, employee, published, offline: true);
            Assert.NotEqual(original.RequestId, next.Id);
            Assert.Equal("returnToApp", next.Confirmation);
            Assert.Equal(next, Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == next.Id));
            Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == next.Id));
            Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id)).RevokedAt);

            await AssertPreviousAccessClosedAsync();
            if (scenario == "history")
            {
                // A partially restored copy may have the withdrawn flag without the operation.
                // Keep the earlier form open while simulating that gap in this disposable database.
                var attempt = BeginRenewalAuthorization(next.Resource, offline: true);
                var form = await ConfirmationFormAsync(browser, attempt.Url);
                Assert.Equal(1, await db.Set<OrganizationPublicationChange>().Where(c =>
                    c.PublicationId == withdrawn.Id && c.Version == withdrawn.Version && c.Action == "withdraw")
                    .ExecuteDeleteAsync());
                Assert.Equal("otherConfirmed", Assert.Single((await ReadRequestsAsync(employee)).Sent).Confirmation);
                Assert.Equal("otherConfirmed", Assert.Single((await ReadRequestsAsync(owner)).Received,
                    r => r.Id == next.Id).Confirmation);
                using var closed = await PostConsentAsync(browser, form.Submit("member_activate", null));
                Assert.Equal(Conflict, closed.StatusCode);
                Assert.Null(closed.Headers.Location);
                Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == next.Id));
                Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id)).RevokedAt);
                Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked));
                await AssertPreviousAccessClosedAsync();
                await AssertRenewalGrantStatusAsync(pilot, peerIssue.Id, GrantStatus.Active);
                return;
            }
            if (scenario == "audit")
            {
                // Reject the replacement audit after staging the old retirement.
                // Both changes must roll back so a fresh form can complete the approval.
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_republication
                    CHECK ("Action" <> 'organization.member_activation') NOT VALID
                    """);
                var attempt = BeginRenewalAuthorization(next.Resource, offline: true);
                var form = await ConfirmationFormAsync(browser, attempt.Url);
                using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
                Assert.Equal(Conflict, response.StatusCode);
                Assert.Null(response.Headers.Location);
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_republication""");
                Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == next.Id));
                Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id)).RevokedAt);
                Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked));
                Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync(p => p.ActivationId == original.Id));
                Assert.Equal(next, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            }

            var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, next));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(pilot, tokens.Access!, next, accessOffline: true);
            var current = await db.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.AccountId == employee.Id && a.RevokedAt == null);
            Assert.Equal((next.Id, fixture.Assignment, binding.Key.ActivationId),
                (current.RequestId, current.AssignmentId, current.Id));
            Assert.NotEqual(original.Id, current.Id);
            Assert.NotEqual(original.GrantId, current.GrantId);
            Assert.NotEqual(original.AuthorizationId, current.AuthorizationId);
            Assert.Equal("confirmed", Assert.Single((await ReadRequestsAsync(employee)).Sent).Confirmation);
            var fresh = BeginRenewalAuthorization(next.Resource, offline: true);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, fresh.Url));
            await AssertRetiredAsync(db, original, "publication_withdrawn");
            Assert.Equal(original.Id, await db.Set<MemberInvalidationProgress>().Select(p => p.ActivationId).SingleAsync());
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            await AssertRenewalGrantStatusAsync(pilot, peerIssue.Id, GrantStatus.Active);
            var peerRequest = Assert.Single((await ReadRequestsAsync(peer)).Sent);
            Assert.Equal("confirmed", peerRequest.Confirmation);
            var peerBinding = await ValidateRenewalMemberAsync(pilot, peerIssue.Tokens.Access!, peerRequest, accessOffline: true);
            Assert.Equal(peerIssue.Id, peerBinding.Key.ActivationId);
        }, dcr: false, useHttps: true);
}
