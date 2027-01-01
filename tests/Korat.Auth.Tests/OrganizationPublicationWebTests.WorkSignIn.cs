using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task AssertSignInOptionsAsync(WebApplication app, bool expected)
    {
        using var client = OrganizationSsoHost.CreateClient(app);
        client.BaseAddress = new Uri(ConsentOrigin);
        using var response = await client.GetAsync("/api/auth/signin-options");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var option = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("workSignIn", option.Name);
        Assert.Equal(expected, option.Value.GetBoolean());
    }

    [Theory]
    [InlineData("Organizations:Enabled", "false")]
    [InlineData("Organizations:LinkedAccountsIssuer", "https://other.example.test")]
    [InlineData("Sso:ClientId", null)]
    public Task WorkSignInIsHiddenWithoutOrganizationSetup(string key, string? value) =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start();
            await AssertSignInOptionsAsync(app, false);
            // Later settings cannot add a missing handler or mapped sharing routes.
            app.Configuration["Organizations:Enabled"] = "true";
            app.Configuration["Organizations:LinkedAccountsIssuer"] = OrganizationSsoHost.Issuer;
            app.Configuration["Sso:ClientId"] = OrganizationSsoHost.ClientId;
            await AssertSignInOptionsAsync(app, false);
            AssertNoClusterCalls(app);
        }, configureStartup: settings => settings[key] = value);

    [Fact]
    public Task WorkSignInReturnsToTheSameAppRequestWithoutIssuingAccess() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start();
            var original = ConsentUrl();
            var target = await WorkSignInReturnTargetAsync(app, original);
            await AssertSignInOptionsAsync(app, true);

            using var signedIn = await OrganizationSsoHost.SignInAsync(app, "employee", target);
            var consent = await ReadReturnPageAsync(signedIn, original);
            Assert.Contains("<bdi>" + ConsentClientId + "</bdi>", consent);
            Assert.DoesNotContain("/signin/korat?returnUrl=", consent);
            using var sharing = await signedIn.GetAsync(Sharing);
            Assert.Equal(HttpStatusCode.OK, sharing.StatusCode);
            await using var db = Database(app);
            await NoCredentialsAsync(db);
            AssertNoClusterCalls(app);

            app.Configuration["Organizations:Enabled"] = "false";
            await AssertSignInOptionsAsync(app, false);
        });

    [Fact]
    public Task WorkSignInAfterOwnerRevocationKeepsOnlyTheColleagueApproval() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var app = await start();
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var peer = await SignInAsync(app, "peer");
            using var browser = ConsentBrowser(app, employee);
            using var peerBrowser = ConsentBrowser(app, peer);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var peerAssignment = await InviteAsync(owner, space, peer);
            var source = await AddSourceAsync(app, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, source.Id.Value);
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: false);
            var peerApproval = await RequestRenewalApprovalAsync(peerBrowser, owner, peer, peerPublication, offline: false);
            Assert.NotEqual(approval.Id, peerApproval.Id);
            Assert.NotEqual(publication, peerPublication);
            Assert.Equal(ConsentClientId, approval.ClientId);
            Assert.Equal(approval.ClientId, peerApproval.ClientId);

            await AssertOnlyApprovalAsync(browser, approval, peerApproval);
            await AssertOnlyApprovalAsync(peerBrowser, peerApproval, approval);
            await using var db = Database(app);
            var before = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == approval.Id);
            clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds() + 1);
            Assert.Equal(HttpStatusCode.NoContent, await ActOnRequestAsync(owner, approval, "revoke"));
            var revokedAt = clock.Now;

            // A fresh work sign-in must not submit a new request or reinstate the previous one.
            var original = ConsentUrl();
            var target = await WorkSignInReturnTargetAsync(app, original);
            await AssertSignInOptionsAsync(app, true);
            using var returning = await SignInAsync(app, "employee", target);
            Assert.Equal(employee.Id, returning.Id);
            using var signedIn = ConsentBrowser(app, returning);
            var consent = await ReadReturnPageAsync(signedIn, original);
            AssertUnmatchedRequest(consent, approval.Id, peerApproval.Id);
            Assert.DoesNotContain("value=\"member_activate\"", consent);
            var withdrawn = await AssertWithdrawalCheckAsync(owner, returning, approval.Id, "no_grants");
            Assert.Equal(2, await db.Set<MemberServiceRequest>().CountAsync());
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 5);
            await AssertOnlyApprovalAsync(peerBrowser, peerApproval, approval);

            // Submit the exact form returned on this visit. No second GET and no new peer sign-in.
            var form = Assert.Single(Regex.Matches(consent, @"<form\b.*?</form>", RegexOptions.Singleline),
                m => m.Value.Contains("id=\"member-consent\"")).Value;
            var request = ParseConsentForm(form);
            Assert.True(OffersConsentAction(form, "member_request", Assert.Single(request.Choices)));
            using var receipt = await PostConsentAsync(signedIn, request.Submit("member_request"));
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            Assert.Null(receipt.Headers.Location);
            var history = (await ReadRequestsAsync(returning)).Sent;
            Assert.Equal(2, history.Length);
            Assert.Equal(withdrawn, Assert.Single(history, row => row.Id == approval.Id));
            var replacement = Assert.Single(history, row => row.Status == "pending");
            Assert.NotEqual(approval.Id, replacement.Id);
            Assert.Equal((publication, approval.ClientId), (replacement.PublicationId, replacement.ClientId));
            Assert.Equal(peerApproval, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            var expected = new[] { withdrawn, replacement, peerApproval };
            Assert.Equal(expected.OrderBy(r => r.Id), (await ReadRequestsAsync(owner)).Received.OrderBy(r => r.Id));
            await AssertOwnerRevokedRequestAsync(db, before, owner, revokedAt);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 3, requestEvents: 6);
            AssertNoClusterCalls(app);

            static async Task AssertOnlyApprovalAsync(HttpClient client, RequestRow own, RequestRow other)
            {
                var page = await ReadReturnPageAsync(client, ConsentUrl());
                AssertReturnRow(page, own, "Approved. Connection is still unavailable.");
                Assert.Single(Regex.Matches(page, """<li\b[^>]*data-request-status="[^"]+"[^>]*>"""));
                AssertRequestIdAbsent(page, other.Id);
                Assert.DoesNotContain("value=\"member_request\"", page);
                Assert.DoesNotContain("value=\"member_activate\"", page);
            }
        });

    private static async Task<string> WorkSignInReturnTargetAsync(WebApplication app, string original)
    {
        using var browser = OrganizationSsoHost.CreateClient(app);
        browser.BaseAddress = new Uri(ConsentOrigin);
        using var first = await browser.GetAsync(original);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var page = new Uri(browser.BaseAddress, first.Headers.Location!);
        Assert.Equal(ConsentOrigin + "/app/signin", page.GetLeftPart(UriPartial.Path));
        var field = Assert.Single(QueryHelpers.ParseQuery(page.Query));
        Assert.Equal("returnUrl", field.Key);
        var target = Assert.Single(field.Value);
        Assert.NotNull(target);
        Assert.True(target == original);
        return target;
    }
}
