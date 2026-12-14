using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberConfirmationRequiresAnExactRegisteredCallbackStateQueryAndS256() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            const string alternate = "https://client.example.test/other";
            await using var scope = app.Services.CreateAsyncScope();
            await SpaceMcpOAuthClientSeeder.UpsertAsync(scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>(),
                new SpaceMcpOAuthOptions
                {
                    ClientId = ConsentClientId, DisplayName = "Synthetic editor",
                    RedirectUris = [ConsentCallback, alternate]
                }, CancellationToken.None);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            await ApproveConfirmationAsync(app, owner, employee, browser);
            var valid = ConsentUrl();
            var form = await ConfirmationFormAsync(browser, valid);
            foreach (var (name, value) in new (string, string?)[]
            {
                ("redirect_uri", alternate), ("state", null), ("state", "   "),
                ("response_mode", "form_post"), ("response_mode", "fragment"),
                ("code_challenge", null), ("code_challenge_method", "plain"),
                ("code_challenge", new string('A', 42) + "B")
            })
            {
                var parameters = QueryHelpers.ParseQuery(new Uri(ConsentOrigin + valid).Query);
                if (value == null) parameters.Remove(name);
                else parameters[name] = value;
                using var response = await browser.GetAsync(QueryHelpers.AddQueryString(ConsentEndpoint, parameters));
                Assert.True(response.StatusCode is OK or BadRequest or Redirect, name);
                Assert.DoesNotContain("member_activate", await response.Content.ReadAsStringAsync());
                if (response.StatusCode == Redirect)
                {
                    var callback = Assert.IsType<Uri>(response.Headers.Location);
                    Assert.Equal(ConsentCallback, callback.GetLeftPart(UriPartial.Path));
                    var query = QueryHelpers.ParseQuery(callback.Query);
                    Assert.True(query.ContainsKey("error") && !query.ContainsKey("code"));
                }
            }

            // Both addresses are registered. The second is valid for the app,
            // but was not the one the owner reviewed.
            var changed = form.Submit("member_activate", null);
            changed["redirect_uri"] = alternate;
            using var post = await PostConsentAsync(browser, changed);
            Assert.Equal(Forbidden, post.StatusCode);
            Assert.Null(post.Headers.Location);
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
        });

    [Fact]
    public Task MemberConfirmationRejectsSessionIntentAndFormSwapsBeforeIssuance() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            await RegisterConsentClientAsync(app, "second-app");
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var url = ConsentUrl();
            var (form, cancel) = await ConfirmationFormsAsync(browser, url);
            var second = await ConfirmationFormAsync(browser, url);
            var other = await GetConsentFormAsync(browser, ConsentUrl(client: "second-app"));
            var owned = await GetConsentFormAsync(browser, url, "owned-consent");
            using var nextSession = await SignInAsync(app, "employee");
            Assert.Equal(employee.Id, nextSession.Id);
            foreach (var account in new[] { owner, nextSession })
            {
                using var different = ConsentBrowser(app, account);
                var own = await GetConsentFormAsync(different, url, account == owner ? null : "owned-consent");
                var swapped = form.Submit("member_activate", null);
                swapped["__RequestVerificationToken"] = own.Hidden["__RequestVerificationToken"];
                using var mismatch = await PostConsentAsync(different, swapped);
                Assert.Equal(Forbidden, mismatch.StatusCode);
                Assert.Null(mismatch.Headers.Location);
            }

            foreach (var (key, value) in new (string, string?)[]
            {
                ("state", other.Hidden["state"]), ("client_id", "second-app"),
                ("code_challenge", other.Hidden["code_challenge"]), ("scope", "korat:mcp offline_access"),
                ("resource", ConsentOrigin + "/mcp/" + employee.PrivateSpaceId),
                ("korat_activation", null), ("korat_activation", second.Hidden["korat_activation"]),
                ("korat_activation", other.Choices.Single()), ("korat_member_attempt", null),
                ("korat_member_attempt", cancel.Hidden["korat_member_attempt"]),
                ("korat_member_attempt", second.Hidden["korat_member_attempt"]),
                ("korat_publication", other.Choices.Single()), ("korat_space", employee.PrivateSpaceId),
                ("submit", "allow"), ("submit", "member_deny"), ("submit", "member_request"),
                ("submit", "member_confirm"), ("__RequestVerificationToken", null)
            })
            {
                var fields = form.Submit("member_activate", null);
                if (value == null) fields.Remove(key);
                else fields[key] = value;
                using var invalid = await PostConsentAsync(browser, fields);
                Assert.True(invalid.StatusCode is BadRequest or Forbidden, key + " / " + invalid.StatusCode);
                Assert.Null(invalid.Headers.Location);
                Assert.True(invalid.Headers.CacheControl?.NoStore);
                Assert.DoesNotContain(SourceName, await invalid.Content.ReadAsStringAsync());
            }

            foreach (var key in new[] { "submit", "korat_activation", "korat_member_attempt" })
            {
                var fields = form.Submit("member_activate", null);
                using var duplicate = await PostConsentAsync(browser, fields.Append(new(key, fields[key])));
                Assert.Equal(BadRequest, duplicate.StatusCode);
                Assert.Null(duplicate.Headers.Location);
            }
            // Even without the attempt field, an activation input cannot enter
            // the owner's "allow" path or its stale-CSRF redirect.
            var mixed = owned.Submit("allow", null);
            mixed["korat_space"] = employee.PrivateSpaceId;
            mixed["korat_activation"] = form.Hidden["korat_activation"];
            foreach (var removeCsrf in new[] { false, true })
            {
                if (removeCsrf) mixed.Remove("__RequestVerificationToken");
                using var invalid = await PostConsentAsync(browser, mixed);
                Assert.Equal(BadRequest, invalid.StatusCode);
                Assert.Null(invalid.Headers.Location);
            }
            clock.Now += TimeSpan.FromMinutes(5);
            using var expired = await PostConsentAsync(browser, form.Submit("member_activate", null));
            Assert.Equal(BadRequest, expired.StatusCode);
            Assert.Null(expired.Headers.Location);
            Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
        });

    [Theory]
    [InlineData("state")]
    [InlineData("code_challenge")]
    [InlineData("both")]
    public Task MemberConfirmationRequiresFreshStateAndChallengeEvenWhenTheRequestDigestChanges(string reused) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);

            string Reuse(string url)
            {
                if (reused == "both") return QueryHelpers.AddQueryString(url, "response_mode", "query");
                var parameters = QueryHelpers.ParseQuery(new Uri(ConsentOrigin + ConsentUrl()).Query);
                parameters[reused] = QueryHelpers.ParseQuery(new Uri(ConsentOrigin + url).Query)[reused];
                return QueryHelpers.AddQueryString(ConsentEndpoint, parameters);
            }

            var initial = ConsentUrl();
            await ApproveConfirmationAsync(app, owner, employee, browser, initial);
            var afterRequest = await ReadReturnPageAsync(browser, Reuse(initial));

            // A second tab keeps a differently protected form with overlapping
            // OAuth parameters. Denial of the first tab must also fence that POST.
            var fresh = ConsentUrl();
            var staleUrl = Reuse(fresh);
            var (_, cancel) = await ConfirmationFormsAsync(browser, fresh);
            var stale = await ConfirmationFormAsync(browser, staleUrl);
            using var denial = await PostConsentAsync(browser, cancel.Submit("member_deny", null));
            Assert.Equal(Redirect, denial.StatusCode);
            var afterDenial = await ReadReturnPageAsync(browser, staleUrl);
            using var response = await PostConsentAsync(browser, stale.Submit("member_activate", null));
            Assert.Equal(Conflict, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.DoesNotContain("member_activate", afterRequest);
            Assert.DoesNotContain("member_activate", afterDenial);
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 2);
        });

    [Fact]
    public Task MemberConfirmationWithoutOriginalProofIsUnavailableEvenForAPreviouslyRenderedForm() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var stale = await ConfirmationFormAsync(browser, ConsentUrl());
            await using var db = Database(app);
            // Simulate an approval from before independent digests were recorded.
            Assert.Equal(1, await db.Set<MemberConsentProof>().ExecuteDeleteAsync());
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, ConsentUrl()));
            using var response = await PostConsentAsync(browser, stale.Submit("member_activate", null));
            Assert.Equal(Conflict, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
        });

    [Fact]
    public Task MemberConfirmationScopesSpentStateAndChallengeToTheAccountAndRegisteredApplication() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            await RegisterConsentClientAsync(app, "second-app");
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            using var otherOwner = await SignInAsync(app, "second-owner");
            using var otherEmployee = await SignInAsync(app, "second-employee");
            using var reviewer = await SignInAsync(app, "second-reviewer");
            await ShareForConsentAsync(app, otherOwner, reviewer, otherEmployee, "South");
            using var another = ConsentBrowser(app, otherEmployee);
            var url = ConsentUrl();
            var otherClient = url.Replace(ConsentClientId, "second-app", StringComparison.Ordinal);
            foreach (var (client, target) in new[] { (another, url), (browser, otherClient) })
            {
                var page = await GetConsentFormAsync(client, target);
                using var denied = await PostConsentAsync(client, page.Submit("member_deny", null));
                Assert.Equal(Redirect, denied.StatusCode);
                Assert.Equal("access_denied", QueryHelpers.ParseQuery(denied.Headers.Location!.Query)["error"].ToString());
            }

            await using var db = Database(app);
            Assert.Equal(3, await db.Set<MemberConsentProof>().CountAsync());
            var form = await ConfirmationFormAsync(browser, url);
            using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
            AssertConsentCallback(response, form.Hidden["state"]);
            Assert.Equal(approval.Id, (await db.Set<MemberActivation>().SingleAsync()).RequestId);
            var proofs = await db.Set<MemberConsentProof>().ToListAsync();
            Assert.Equal(4, proofs.Count);
            Assert.Equal(4, proofs.Select(p => p.StateDigest).Distinct().Count());
            Assert.Equal(4, proofs.Select(p => p.ChallengeDigest).Distinct().Count());
        });
}
