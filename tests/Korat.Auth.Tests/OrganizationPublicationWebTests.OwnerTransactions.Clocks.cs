using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("complete")]
    [InlineData("late-receipt")]
    [InlineData("wrong-invitation")]
    [InlineData("unexplained-boundary")]
    public Task OwnerAssignmentCloseOnTwoServicesRequiresEvidenceForEarlyReplacement(string evidence) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var original = await AddSourceAsync(writer, space.SpaceId, name: "Release instructions");
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, original.Id.Value);
            var first = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            var second = await AddSourceAsync(writer, space.SpaceId, name: "Deployment handbook");
            var sibling = await PublishForRenewalAsync(owner, reviewer, review, assignment, second.Id.Value);
            var siblingApproval = await RequestRenewalApprovalAsync(browser, owner, employee, sibling, offline: true);
            // The second issuance commits on a faster host. The original
            // service can be requested again before that clock catches up.
            clock.Now += TimeSpan.FromSeconds(2);
            var tokens = await ExchangeRenewalCodeAsync(exchange, await ConfirmRenewalAsync(browser, siblingApproval));
            AssertRenewalSuccess(tokens, offline: true);
            var later = await ValidateRenewalMemberAsync(reader, tokens.Access!, siblingApproval, accessOffline: true);
            clock.Now -= TimeSpan.FromSeconds(1);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, assignment, new Operation(owner.Id, Guid.NewGuid())));
            await WithdrawStaleAsync(owner, publication);
            var next = await InviteAsync(owner, space, employee);
            var updated = await PublishForRenewalAsync(owner, reviewer, review, next, original.Id.Value);
            var request = await RequestRenewalApprovalAsync(browser, owner, employee, updated, offline: true);
            clock.Now += TimeSpan.FromSeconds(2);
            await using var db = Database(reader);
            var commits = new[] { first.Id, later.Key.ActivationId };
            var originalClose = await ReadOwnerAssignmentCloseAsync(db, assignment);
            var submitted = await db.Set<MemberServiceRequest>().Where(r => r.Id == request.Id)
                .Select(r => r.SubmittedAt).SingleAsync();
            Assert.True(originalClose > submitted);
            Assert.Equal(originalClose, await db.Set<MemberActivation>().Where(a => a.Id == later.Key.ActivationId)
                .Select(a => a.IssuedAt).SingleAsync());

            // In the disposable database, withhold one piece of historical
            // evidence at a time. A failed confirmation must change no family.
            switch (evidence)
            {
                case "late-receipt":
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSharingChanges" SET "RecordedAt" = {submitted.AddMilliseconds(1)}
                        WHERE "InvitationId" = {assignment} AND "Action" = 'revoke'
                        """));
                    break;
                case "wrong-invitation":
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSharingChanges" SET "InvitationId" = {next}
                        WHERE "InvitationId" = {assignment} AND "Action" = 'revoke'
                        """));
                    break;
                case "unexplained-boundary":
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSpaceInvitations" SET "ClosedAt" = "ClosedAt" + interval '1 millisecond'
                        WHERE "Id" = {assignment}
                        """));
                    break;
                default:
                    Assert.Equal("complete", evidence);
                    break;
            }

            async Task<string[]> TokenStates() => await db.Set<OpenIddictEntityFrameworkCoreToken>()
                .AsNoTracking().OrderBy(t => t.Id).Select(t => t.Id + "/" + t.Status).ToArrayAsync();
            var states = await TokenStates();
            Assert.NotEmpty(states);
            var (url, verifier) = BeginRenewalAuthorization(request.Resource, request.OfflineAccess);
            var form = await ConfirmationFormAsync(browser, url);
            using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
            Assert.Equal(commits.Order(), (await db.Set<MemberInvalidationProgress>().Select(i => i.ActivationId)
                .ToListAsync()).Order());
            if (evidence != "complete")
            {
                Assert.Equal(Conflict, response.StatusCode);
                Assert.Null(response.Headers.Location);
                await AssertOwnerTransactionActivationsAsync(db, commits);
                Assert.Equal(states, await TokenStates());
                return;
            }

            var replacement = await ExchangeRenewalCodeAsync(exchange, ReadRenewalCode(response, form, verifier));
            AssertRenewalSuccess(replacement, offline: true);
            await AssertEntryStatusAsync(reader, replacement.Access, BadRequest);
            Assert.Equal("assignment_closed", await db.Set<MemberActivation>().Where(a => a.Id == first.Id)
                .Select(a => a.RevocationReason).SingleAsync());
            Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == later.Key.ActivationId)
                .Select(a => a.RevokedAt).SingleAsync());
        });
}
