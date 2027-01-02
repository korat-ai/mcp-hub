using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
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
    public Task RequestReturnAfterFormExpiryShowsTheOriginalPendingRequest()
        => WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            var originalUrl = ConsentUrl();
            await SubmitServiceRequestAsync(browser, url: originalUrl);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            await using var db = Database(app);
            var before = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var originalReceipt = await db.Set<MemberConsentDecision>().SingleAsync();
            var sessions = await db.AuthSessions.CountAsync();

            clock.Now += TimeSpan.FromMinutes(6);
            Assert.True(originalReceipt.ExpiresAt < clock.Now);
            var returnUrl = ConsentUrl();
            var originalQuery = QueryHelpers.ParseQuery(new Uri(ConsentOrigin + originalUrl).Query);
            var returnQuery = QueryHelpers.ParseQuery(new Uri(ConsentOrigin + returnUrl).Query);
            Assert.NotEqual(originalQuery["state"].ToString(), returnQuery["state"].ToString());
            Assert.NotEqual(originalQuery["code_challenge"].ToString(), returnQuery["code_challenge"].ToString());
            Assert.Equal("S256", returnQuery["code_challenge_method"].ToString());

            var html = await ReadReturnPageAsync(browser, returnUrl);
            AssertReturnRow(html, pending, "Waiting for the owner");
            Assert.Contains("href=\"/app/catalog\"", html);
            Assert.Contains("The app may time out.", html);
            Assert.DoesNotContain("value=\"member_request\"", html);
            Assert.DoesNotContain("name=\"korat_publication\"", html);
            Assert.DoesNotContain("id=\"publication-hint\"", html);
            Assert.Equivalent(before, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
            Assert.Equal(sessions, await db.AuthSessions.CountAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);
        });

    [Fact]
    public Task RequestReturnOnlyOffersTheUnmatchedNamesakeAndCancellationPreservesBothRequests()
        => WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var keys = new EphemeralDataProtectionProvider();
            await using var first = await StartConsentHostAsync(connection, clock: clock, keys: keys);
            await using var second = await StartConsentHostAsync(connection, clock: clock, keys: keys);
            first.Configuration[RequestSwitch] = second.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(first);
            using var north = await SignInAsync(first, "north");
            using var south = await SignInAsync(first, "south");
            using var reviewer = await SignInAsync(first, "reviewer");
            using var employee = await SignInAsync(first, "employee");
            await ShareForConsentAsync(first, north, reviewer, employee, "North");
            var southPublication = await ShareForConsentAsync(first, south, reviewer, employee, "South");
            using var browser = ConsentBrowser(first, employee);
            using var onSecondReplica = ConsentBrowser(second, employee);
            await SubmitServiceRequestAsync(browser);
            var northPending = Assert.Single((await ReadRequestsAsync(north)).Received);
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.Equal(NoContent, await ActOnRequestAsync(north, northPending, "approve"));
            var northApproved = Assert.Single((await ReadRequestsAsync(north)).Received);
            Assert.Equal("approved", northApproved.Status);
            Assert.Equal(northPending.ExpiresAt, northApproved.ExpiresAt);

            var mixedUrl = ConsentUrl();
            var mixedHtml = await ReadReturnPageAsync(onSecondReplica, mixedUrl);
            AssertReturnRow(mixedHtml, northApproved, "Approved. Connection is still unavailable.");
            var choices = Assert.Single(Regex.Matches(mixedHtml,
                """<fieldset aria-describedby="publication-hint request-permissions-note">.*?</fieldset>""", RegexOptions.Singleline));
            Assert.DoesNotContain("-request-ref", choices.Value);
            AssertRequestIdAbsent(choices.Value, northApproved.Id);
            Assert.Contains("<bdi>South</bdi>", mixedHtml);
            Assert.Equal(2, Regex.Matches(mixedHtml, Regex.Escape(SourceName)).Count);
            Assert.Contains("value=\"member_request\"", mixedHtml);
            var mixedForm = await GetConsentFormAsync(onSecondReplica, mixedUrl);
            Assert.Single(mixedForm.Choices);
            using var sent = await PostConsentAsync(browser, mixedForm.Submit("member_request"));
            Assert.Equal(OK, sent.StatusCode);
            Assert.Null(sent.Headers.Location);

            var southPending = Assert.Single((await ReadRequestsAsync(south)).Received);
            Assert.Equal(southPublication, southPending.PublicationId);
            Assert.Equal("pending", southPending.Status);
            Assert.Equal(northApproved.Name, southPending.Name);
            Assert.NotEqual(northApproved.Id, southPending.Id);
            var allMatchedUrl = ConsentUrl();
            var allMatchedHtml = await ReadReturnPageAsync(onSecondReplica, allMatchedUrl);
            AssertReturnRow(allMatchedHtml, northApproved, "Approved. Connection is still unavailable.");
            AssertReturnRow(allMatchedHtml, southPending, "Waiting for the owner");
            Assert.Contains("href=\"/app/catalog\"", allMatchedHtml);
            Assert.DoesNotContain("value=\"member_request\"", allMatchedHtml);
            Assert.DoesNotContain("id=\"publication-hint\"", allMatchedHtml);
            Assert.Contains("value=\"member_deny\"", allMatchedHtml);
            var allMatchedForm = await GetConsentFormAsync(onSecondReplica, allMatchedUrl);
            Assert.Empty(allMatchedForm.Choices);
            await using var db = Database(second);
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 3);

            using var cancelled = await PostConsentAsync(browser, allMatchedForm.Submit("member_deny", null));
            Assert.Equal(Redirect, cancelled.StatusCode);
            var callback = Assert.IsType<Uri>(cancelled.Headers.Location);
            Assert.Equal(ConsentCallback, callback.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(callback.Query);
            Assert.Equal("access_denied", query["error"].ToString());
            Assert.True(query["state"].ToString() == allMatchedForm.Hidden["state"]);
            Assert.False(query.ContainsKey("code"));
            Assert.Equal(northApproved, Assert.Single((await ReadRequestsAsync(north)).Received));
            Assert.Equal(southPending, Assert.Single((await ReadRequestsAsync(south)).Received));
            using var replay = await PostConsentAsync(browser, allMatchedForm.Submit("member_deny", null));
            Assert.Equal(Conflict, replay.StatusCode);
            var dismissal = await db.Set<MemberConsentDecision>().SingleAsync(d => !d.Approved);
            Assert.Null(dismissal.PublicationId);
            await AssertReturnWritesAsync(db, decisions: 3, requestEvents: 3);
        });

    [Fact]
    public Task RequestReturnNeedsARefreshedFormToSendAgainAfterWithdrawal()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            var unsubmitted = await GetConsentFormAsync(browser, ConsentUrl());
            var originalForm = await GetConsentFormAsync(browser, ConsentUrl());
            using var submitted = await PostConsentAsync(browser, originalForm.Submit("member_request"));
            Assert.Equal(OK, submitted.StatusCode);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            using var duplicate = await PostConsentAsync(browser, unsubmitted.Submit("member_request"));
            Assert.Equal(Conflict, duplicate.StatusCode);
            var returningUrl = ConsentUrl();
            AssertReturnRow(await ReadReturnPageAsync(browser, returningUrl), approved, "Approved. Connection is still unavailable.");
            var returning = await GetConsentFormAsync(browser, returningUrl);
            Assert.Empty(returning.Choices);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approved, "withdraw"));

            using var selectionMissing = await PostConsentAsync(browser, returning.Submit("member_request", null));
            Assert.Equal(BadRequest, selectionMissing.StatusCode);
            var crossAttempt = returning.Submit("member_request", null);
            crossAttempt["korat_publication"] = originalForm.Choices[0];
            using var selectionFromOriginal = await PostConsentAsync(browser, crossAttempt);
            Assert.Equal(BadRequest, selectionFromOriginal.StatusCode);
            var withdrawn = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("withdrawn", withdrawn.Status);
            Assert.Equal(approved.Id, withdrawn.Id);
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 3);

            var freshUrl = ConsentUrl();
            var html = await ReadReturnPageAsync(browser, freshUrl);
            AssertUnmatchedRequest(html, withdrawn.Id);
            await SubmitServiceRequestAsync(browser, url: freshUrl);
            var history = (await ReadRequestsAsync(employee)).Sent;
            var replacement = Assert.Single(history, row => row.Status == "pending");
            Assert.NotEqual(approved.Id, replacement.Id);
            Assert.Equal(approved.PublicationId, replacement.PublicationId);
            Assert.Equal(2, history.Length);
            Assert.Equal(withdrawn, Assert.Single(history, row => row.Id == withdrawn.Id));
            Assert.Equal(history.OrderBy(row => row.Id), (await ReadRequestsAsync(owner)).Received.OrderBy(row => row.Id));
            var replacementPage = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertReturnRow(replacementPage, replacement, "Waiting for the owner");
            AssertRequestIdAbsent(replacementPage, withdrawn.Id);
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 4);
        });

    [Fact]
    public Task RequestReturnRequiresTheSameCallbackScopesRegistrationAndEmployee()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = "true";
            const string alternateCallback = "https://client.example.test/alternate/callback";
            await using var scope = app.Services.CreateAsyncScope();
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var registration = new SpaceMcpOAuthOptions
            {
                ClientId = ConsentClientId, DisplayName = "Synthetic editor", RedirectUris = [ConsentCallback, alternateCallback]
            };
            await SpaceMcpOAuthClientSeeder.UpsertAsync(applications, registration, CancellationToken.None);
            await RegisterConsentClientAsync(app, "another-registered-client");
            await RegisterConsentClientAsync(app, "dynamic-client", dcr: true);
            using var owner = await SignInAsync(app, "owner");
            using var otherOwner = await SignInAsync(app, "other-owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var otherEmployee = await SignInAsync(app, "other-employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            await ShareForConsentAsync(app, otherOwner, reviewer, otherEmployee, "South");
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            AssertReturnRow(await ReadReturnPageAsync(browser, ConsentUrl()), pending, "Waiting for the owner");
            app.Configuration[RequestSwitch] = "false";
            AssertReceiptOnly(await ReadReturnPageAsync(browser, ConsentUrl()), pending.Id);
            app.Configuration[RequestSwitch] = "true";
            app.Configuration[MemberConsentWorkflow.EnabledKey] = "false";
            var consentDisabled = await browser.GetStringAsync(ConsentUrl());
            AssertNoRequestStatus(consentDisabled, pending.Id);
            Assert.DoesNotContain(SourceName, consentDisabled);
            Assert.Contains("name=\"korat_space\"", consentDisabled);
            app.Configuration[MemberConsentWorkflow.EnabledKey] = "true";

            var otherCallback = ConsentUrl().Replace(Uri.EscapeDataString(ConsentCallback),
                Uri.EscapeDataString(alternateCallback), StringComparison.Ordinal);
            var offline = ConsentUrl().Replace("scope=korat%3Amcp", "scope=korat%3Amcp%20offline_access", StringComparison.Ordinal);
            var offlinePage = await ReadReturnPageAsync(browser, offline);
            Assert.Contains("<code>offline_access</code>", offlinePage);
            AssertUnmatchedRequest(offlinePage, pending.Id);
            AssertUnmatchedRequest(await ReadReturnPageAsync(browser, otherCallback), pending.Id);
            AssertUnmatchedRequest(await ReadReturnPageAsync(browser, ConsentUrl(client: "another-registered-client")), pending.Id);

            AssertReceiptOnly(await ReadReturnPageAsync(browser, ConsentUrl(client: "dynamic-client")), pending.Id);

            using var otherBrowser = ConsentBrowser(app, otherEmployee);
            var otherPage = await ReadReturnPageAsync(otherBrowser, ConsentUrl());
            AssertUnmatchedRequest(otherPage, pending.Id);
            Assert.Contains("<bdi>South</bdi>", otherPage);
            Assert.DoesNotContain(pending.PublicationId.ToString("N")[..8], otherPage);
            Assert.DoesNotContain("<bdi>North</bdi>", otherPage);

            await using var db = Database(app);
            var beforeUpsert = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            await SpaceMcpOAuthClientSeeder.UpsertAsync(applications,
                registration with { DisplayName = "Renamed editor" }, CancellationToken.None);
            var afterUpsert = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal(beforeUpsert.Id, afterUpsert.Id);
            Assert.Null(beforeUpsert.RegistrationInvalidatedAt);
            Assert.NotNull(afterUpsert.RegistrationInvalidatedAt);
            AssertUnmatchedRequest(await ReadReturnPageAsync(browser, ConsentUrl()), pending.Id);
            Assert.Equivalent(afterUpsert, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 1);
        });

    [Fact]
    public Task RequestReturnStopsShowingApprovalAtItsOriginalDeadlineWithoutExpiringTheRowOnGet()
        => WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(pending.ExpiresAt, approved.ExpiresAt);

            clock.Now = pending.ExpiresAt.AddSeconds(-1);
            using var renewedEmployee = await SignInAsync(app, "employee");
            Assert.Equal(employee.Id, renewedEmployee.Id);
            using var renewed = ConsentBrowser(app, renewedEmployee);
            AssertReturnRow(await ReadReturnPageAsync(renewed, ConsentUrl()), approved, "Approved. Connection is still unavailable.");
            clock.Now = pending.ExpiresAt;
            var url = ConsentUrl();
            await using var db = Database(app);
            var before = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            AssertUnmatchedRequest(await ReadReturnPageAsync(renewed, url), approved.Id);
            Assert.Equivalent(before, await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(), strict: true);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);

            await SubmitServiceRequestAsync(renewed, url: url);
            var expired = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(row => row.Id == approved.Id);
            Assert.Equal("expired", expired.Status);
            var replacement = Assert.Single((await ReadRequestsAsync(renewedEmployee)).Sent, row => row.Status == "pending");
            Assert.NotEqual(approved.Id, replacement.Id);
            Assert.Equal(approved.PublicationId, replacement.PublicationId);
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 4);
        });

    [Fact]
    public Task RequestReturnDoesNotCarryApprovalToAReplacementAssignmentForTheSameEmployee()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner, "North");
            var review = await InviteAsync(owner, space, reviewer);
            var firstAssignment = await InviteAsync(owner, space, employee);
            await AddSourceAsync(app, space.SpaceId);
            var publication = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, firstAssignment));
            Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            AssertReturnRow(await ReadReturnPageAsync(browser, ConsentUrl()), approved, "Approved. Connection is still unavailable.");

            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{firstAssignment}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            var reassigned = await InviteAsync(owner, space, employee);
            Assert.NotEqual(firstAssignment, reassigned);
            await WithdrawStaleAsync(owner, publication);
            var replacement = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, reassigned));
            Assert.Equal(NoContent, await ActAsync(reviewer, replacement, "approve"));
            var html = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertUnmatchedRequest(html, approved.Id);
            Assert.Contains(SourceName, html);
            Assert.Contains(replacement.ToString("N")[..8], html);
            await using var db = Database(app);
            Assert.Equal(approved.Version, (await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Version);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
        });

    [Fact]
    public Task RequestReferenceRemainsTheSameWhenApprovalBecomesReadyAndIsConsumed()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);

            var url = ConsentUrl();
            var ready = await ReadReturnPageAsync(browser, url);
            AssertReturnRow(ready, approval, "Approved. Ready to connect.", canActivate: true);
            var form = ParseConfirmationForms(ready).Activate;
            using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
            AssertConsentCallback(response, form.Hidden["state"]);

            var confirmed = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(approval.Id, confirmed.Id);
            Assert.Equal(approval.Version, confirmed.Version);
            Assert.Equal("approved", confirmed.Status);
            // This host has no pilot inbox hints. Verify the confirmation against the saved request.
            Assert.Null(confirmed.Confirmation);
            await using var db = Database(app);
            var activation = await db.Set<MemberActivation>().SingleAsync();
            Assert.Equal(confirmed.Id, activation.RequestId);
            Assert.Equal(employee.Id, activation.AccountId);
            var consumed = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertReturnRow(consumed, confirmed with { Status = "consumed" }, "This approval has already been used.");
            Assert.DoesNotContain("value=\"member_activate\"", consumed);
            Assert.DoesNotContain("value=\"member_request\"", consumed);
        });

    private static async Task<string> ReadReturnPageAsync(HttpClient browser, string url)
    {
        using var response = await browser.GetAsync(url);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SourceUrl, html);
        return html;
    }

    private static void AssertReturnRow(string html, RequestRow original, string statusText, bool canActivate = false)
    {
        var rows = Regex.Matches(html, $$"""<li\b[^>]*data-request-status="{{original.Status}}"[^>]*>.*?</li>""",
            RegexOptions.Singleline).Select(match => match.Value);
        var row = Assert.Single(rows, match => match.Contains(original.PublicationId.ToString("N")[..8], StringComparison.Ordinal));
        var text = WebUtility.HtmlDecode(row);
        Assert.Contains(original.Name, text);
        Assert.Contains(original.OrganizationName, text);
        Assert.Contains(original.SpaceName, text);
        Assert.Contains(original.OwnerId.ToString("N")[..8], text);
        Assert.Contains(statusText, text);
        var requestReference = Assert.Single(Regex.Matches(row,
            """<span id="publication-[0-9]+-request-ref">.*?</span>"""));
        Assert.Matches($$"""^<span id="publication-[0-9]+-request-ref">Request reference <code><bdi>{{original.Id:D}}</bdi></code></span>$""",
            requestReference.Value);
        Assert.Single(Regex.Matches(html, original.Id.ToString("D"), RegexOptions.IgnoreCase));
        Assert.DoesNotContain(original.Id.ToString("N"), html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(canActivate, row.Contains("value=\"member_activate\"", StringComparison.Ordinal));
        if (!canActivate)
            Assert.DoesNotContain("<input", row);
        var times = Regex.Matches(row, """<time\b[^>]*data-request-expiry[^>]*>""");
        if (original is { Status: "consumed", AccessUntilRevoked: true })
        {
            Assert.Empty(times);
            Assert.Contains("Access lasts until it is revoked.", text);
            return;
        }
        var time = Assert.Single(times);
        var timestamp = Regex.Match(time.Value, "datetime=\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal(original.ExpiresAt, DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture));
    }

    private static void AssertRequestIdAbsent(string html, Guid requestId)
    {
        Assert.DoesNotContain(requestId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(requestId.ToString("N"), html, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertNoRequestStatus(string response, params Guid[] unmatchedRequestIds)
    {
        // The shared stylesheet includes selectors for every status. Check all other
        // content, including plain error responses and unexpected elements.
        var content = Regex.Replace(response, "<style>.*?</style>", "", RegexOptions.Singleline);
        Assert.DoesNotMatch(@"(?i)\bdata-request-status\s*=", content);
        Assert.DoesNotMatch(@"publication-[0-9]+-request-ref", content);
        foreach (var requestId in unmatchedRequestIds)
            AssertRequestIdAbsent(response, requestId);
    }

    private static void AssertUnmatchedRequest(string html, params Guid[] unmatchedRequestIds)
    {
        AssertNoRequestStatus(html, unmatchedRequestIds);
        Assert.Contains("value=\"member_request\"", html);
        Assert.Contains("name=\"korat_publication\"", html);
    }

    private static void AssertReceiptOnly(string html, params Guid[] unmatchedRequestIds)
    {
        AssertNoRequestStatus(html, unmatchedRequestIds);
        Assert.DoesNotContain("value=\"member_request\"", html);
        Assert.Contains("value=\"member_confirm\"", html);
    }

    private static async Task AssertReturnWritesAsync(KoratDbContext db, int decisions, int requestEvents)
    {
        Assert.Equal(decisions, await db.Set<MemberConsentDecision>().CountAsync());
        Assert.Equal(decisions, await db.AuditEvents.CountAsync(row => row.Action == AuditActions.MemberConsentDecision));
        Assert.Equal(requestEvents, await db.AuditEvents.CountAsync(row => row.Action == AuditActions.MemberServiceRequest));
        Assert.False(await db.Sessions.AnyAsync());
        Assert.False(await db.AccessRequests.AnyAsync());
        await NoCredentialsAsync(db);
    }
}
