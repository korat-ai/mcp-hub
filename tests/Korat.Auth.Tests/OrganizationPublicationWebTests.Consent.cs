using System.Net;
using System.Text.RegularExpressions;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.EntityFrameworkCore.Models;
using Microsoft.EntityFrameworkCore;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConsentListsOnlyTheActualRecipientPublicationAlongsideOwnedSpaces() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            await ShareForConsentAsync(app, owner, reviewer, recipient, "North");
            var url = ConsentUrl();
            using var browser = ConsentBrowser(app, recipient);
            using var response = await browser.GetAsync(url);
            Assert.Equal(OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.True(html.Contains("korat_member_attempt", StringComparison.Ordinal),
                "No employee choice was rendered for the approved recipient.");
            Assert.Contains("North", html);
            Assert.Contains(SourceName, html);
            Assert.Contains("korat_space", html);
            Assert.DoesNotContain(SourceUrl, html);
            Assert.True(response.Headers.CacheControl?.NoStore);
            foreach (var other in new[] { owner, reviewer })
            {
                using var unrelated = ConsentBrowser(app, other);
                var page = await unrelated.GetStringAsync(url);
                Assert.Contains("korat_space", page);
                Assert.DoesNotContain("korat_member_attempt", page);
                Assert.DoesNotContain(SourceName, page);
            }
            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
        });

    private sealed record PageForm(Dictionary<string, string> Hidden, string[] Choices)
    {
        public Dictionary<string, string> Submit(string action = "member_confirm", int? selection = 0)
        {
            var fields = new Dictionary<string, string>(Hidden) { ["submit"] = action };
            if (selection.HasValue) fields.Add("korat_publication", Choices[selection.Value]);
            return fields;
        }

        public override string ToString() => nameof(PageForm);
    }

    private static async Task<PageForm> GetConsentFormAsync(HttpClient browser, string url,
        string? formId = "member-consent", int? requestOption = null)
    {
        using var response = await browser.GetAsync(url);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        var forms = Regex.Matches(html, @"<form\b.*?</form>", RegexOptions.Singleline)
            .Select(m => m.Value).Where(f => formId == null || f.Contains($"id=\"{formId}\"")).ToArray();
        var form = Assert.Single(forms);
        var parsed = ParseConsentForm(form);
        if (requestOption is int option)
            Assert.True(OffersConsentAction(form, "member_request", parsed.Choices[option]),
                "The request needs an enabled publication choice and submit button in the same form.");
        return parsed;
    }

    // Check the controls emitted by MemberConsentPage before simulating a normal submission.
    // Keep PageForm.Submit separate for tests that intentionally send invalid selections.
    private static bool OffersConsentAction(string form, string action, string? publication = null)
    {
        static bool Enabled(string tag) =>
            !Regex.IsMatch(tag, """\s(?:(?:disabled|hidden|inert|form|formaction|formmethod)(?=[\s=>])|aria-(?:hidden|disabled)="true")""",
                RegexOptions.IgnoreCase);
        var start = Regex.Match(form, @"^<form\b[^>]*>").Value;
        if (!start.Contains(" method=\"post\"") || !start.Contains($" action=\"{ConsentEndpoint}\"") ||
            !Enabled(start) || Regex.Matches(form, @"<fieldset\b[^>]*>").Any(m => !Enabled(m.Value)))
            return false;
        var buttons = Regex.Matches(form, """<button type="submit" name="submit" value="([^"]+)"[^>]*>""")
            .Where(m => m.Groups[1].Value == action).ToArray();
        if (buttons.Length != 1 || !Enabled(buttons[0].Value)) return false;
        if (publication is null) return true;
        var radios = Regex.Matches(form, """<input type="radio" name="korat_publication" value="([^"]+)"[^>]*>""")
            .Where(m => WebUtility.HtmlDecode(m.Groups[1].Value) == publication).ToArray();
        return radios.Length == 1 && Enabled(radios[0].Value);
    }

    [Fact]
    public void EmployeeFormRequiresAnAvailableSubmitAndTheChosenRadio()
    {
        static string Form(string content) =>
            $"<form method=\"post\" action=\"{ConsentEndpoint}\">{content}</form>";
        const string send = """<button type="submit" name="submit" value="member_request">Send</button>""";
        const string connect = """<button type="submit" name="submit" value="member_activate">Connect</button>""";
        const string choice = """<input type="radio" name="korat_publication" value="a" required>""";
        Assert.True(OffersConsentAction(Form(choice + send), "member_request", "a"));
        Assert.False(OffersConsentAction(Form(choice), "member_request", "a"));
        Assert.False(OffersConsentAction(Form(choice + send), "member_request", "b"));
        Assert.False(OffersConsentAction(Form(choice.Replace("required", "disabled") + send), "member_request", "a"));
        Assert.False(OffersConsentAction(Form($"<fieldset disabled>{choice}</fieldset>{send}"), "member_request", "a"));
        Assert.True(OffersConsentAction(Form(connect), "member_activate"));
        Assert.False(OffersConsentAction(Form(connect + connect), "member_activate"));
        Assert.False(OffersConsentAction(Form(connect.Replace("<button", "<button disabled")), "member_activate"));
        Assert.False(OffersConsentAction(Form(connect.Replace("submit", "button")), "member_activate"));
        Assert.False(OffersConsentAction(Form(connect.Replace("name=\"submit\"", "name=\"other\"")), "member_activate"));
    }

    private static PageForm ParseConsentForm(string form)
    {
        var inputs = Regex.Matches(form, """<input type="(hidden|radio)" name="([^"]+)" value="([^"]*)"[^>]*>""");
        var hidden = inputs.Where(m => m.Groups[1].Value == "hidden")
            .ToDictionary(m => WebUtility.HtmlDecode(m.Groups[2].Value), m => WebUtility.HtmlDecode(m.Groups[3].Value));
        Assert.True(hidden.ContainsKey("__RequestVerificationToken"));
        var choices = inputs.Where(m => m.Groups[1].Value == "radio" && m.Groups[2].Value == "korat_publication")
            .Select(m => WebUtility.HtmlDecode(m.Groups[3].Value)).ToArray();
        return new(hidden, choices);
    }

    private static Task<HttpResponseMessage> PostConsentAsync(HttpClient browser,
        IEnumerable<KeyValuePair<string, string>> fields) =>
        browser.PostAsync(ConsentEndpoint, new FormUrlEncodedContent(fields));

    private static async Task NoCredentialsAsync(KoratDbContext db)
    {
        Assert.False(await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AnyAsync());
        Assert.False(await db.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync());
        Assert.False(await db.Grants.AnyAsync());
        Assert.False(await db.AgentClients.AnyAsync());
    }

    [Fact]
    public Task ConsentExplicitChoiceBindsOneOfTwoNamesakesAndCannotBeReplayed() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app, dcr: true);
            using var first = await SignInAsync(app, "first");
            using var second = await SignInAsync(app, "second");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, first, reviewer, member, "North");
            var selected = await ShareForConsentAsync(app, second, reviewer, member, "South");
            using var browser = ConsentBrowser(app, member);
            var form = await GetConsentFormAsync(browser, ConsentUrl());
            Assert.Equal(2, form.Choices.Length);
            browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-MX");
            using var receipt = await PostConsentAsync(browser, form.Submit(selection: 1));
            Assert.Equal(OK, receipt.StatusCode);
            Assert.Null(receipt.Headers.Location);
            Assert.True(receipt.Headers.CacheControl?.NoStore);
            var text = await receipt.Content.ReadAsStringAsync();
            Assert.Contains("Consentimiento guardado", text);
            Assert.DoesNotContain(SourceName, text);
            Assert.DoesNotContain(form.Hidden["state"], text);

            using var replay = await PostConsentAsync(browser, form.Submit(selection: 0));
            Assert.Equal(Conflict, replay.StatusCode);
            await using var db = Database(app);
            var result = await db.Set<MemberConsentDecision>().SingleAsync();
            Assert.True(result.Approved);
            Assert.Equal(selected, result.PublicationId);
            Assert.Equal(second.PrivateSpaceId, result.SpaceId);
            Assert.Equal(member.Id, result.AccountId);
            var audit = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberConsentDecision);
            Assert.Equal(result.Revision.ToString("N"), audit.TargetId);
            Assert.Equal(member.Id, Guid.Parse(audit.ActorId));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentDenialWithoutPickingConsumesTheWholeAttemptAndReturnsOnlyDenial() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var form = await GetConsentFormAsync(browser, ConsentUrl());
            using var deny = await PostConsentAsync(browser, form.Submit("member_deny", null));
            Assert.Equal(Redirect, deny.StatusCode);
            var callback = Assert.IsType<Uri>(deny.Headers.Location);
            Assert.Equal(ConsentCallback, callback.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(callback.Query);
            Assert.Equal("access_denied", query["error"].ToString());
            Assert.True(query["state"].ToString() == form.Hidden["state"]);
            Assert.False(query.ContainsKey("code"));
            using var second = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(Conflict, second.StatusCode);
            await using var db = Database(app);
            var result = await db.Set<MemberConsentDecision>().SingleAsync();
            Assert.False(result.Approved);
            Assert.Null(result.PublicationId);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentTwoHostsSharingKeysCommitOneDecisionAcrossConcurrentChoices() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var keys = new EphemeralDataProtectionProvider();
            await using var first = await StartConsentHostAsync(connection, keys: keys);
            await using var other = await StartConsentHostAsync(connection, keys: keys);
            await RegisterConsentClientAsync(first);
            using var owner = await SignInAsync(first, "owner");
            using var reviewer = await SignInAsync(first, "reviewer");
            using var member = await SignInAsync(first, "member");
            await ShareForConsentAsync(first, owner, reviewer, member, "North");
            using var a = ConsentBrowser(first, member);
            using var b = ConsentBrowser(other, member);
            var url = ConsentUrl();
            var control = await GetConsentFormAsync(a, url);
            using var proof = await PostConsentAsync(b, control.Submit());
            Assert.Equal(OK, proof.StatusCode);
            var form = await GetConsentFormAsync(a, ConsentUrl());
            var both = await Task.WhenAll(PostConsentAsync(a, form.Submit()), PostConsentAsync(b, form.Submit("member_deny", null)));
            using var confirm = both[0];
            using var decline = both[1];
            Assert.True((confirm.StatusCode, decline.StatusCode) is (OK, Conflict) or (Conflict, Redirect));
            await using var db = Database(other);
            Assert.Equal(2, await db.Set<MemberConsentDecision>().CountAsync());
            Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberConsentDecision));
            Assert.Equal(confirm.StatusCode == OK ? 2 : 1, await db.Set<MemberConsentDecision>().CountAsync(r => r.Approved));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentStaysBoundToTheOriginalSessionEmployeeAndProof() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var url = ConsentUrl();
            var original = await GetConsentFormAsync(browser, url);
            using var anotherSession = await SignInAsync(app, "member");
            Assert.Equal(member.Id, anotherSession.Id);
            foreach (var changed in new[] { anotherSession, reviewer })
            {
                using var other = ConsentBrowser(app, changed);
                var ownForm = await GetConsentFormAsync(other, url, changed == reviewer ? null : "member-consent");
                // The other session supplies its own valid antiforgery pair.
                var fields = original.Submit();
                fields["__RequestVerificationToken"] = ownForm.Hidden["__RequestVerificationToken"];
                using var response = await PostConsentAsync(other, fields);
                Assert.Equal(Forbidden, response.StatusCode);
            }

            var cookies = browser.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ");
            browser.DefaultRequestHeaders.Remove("Cookie");
            browser.DefaultRequestHeaders.Add("Cookie", string.Join("; ",
                cookies.Where(cookie => !cookie.StartsWith(OrganizationSsoProof.CookieName + "=", StringComparison.Ordinal))));
            var html = await browser.GetStringAsync(url);
            Assert.Contains("/signin/korat?returnUrl=", html);
            Assert.Contains(WebUtility.HtmlEncode(url), html);
            Assert.DoesNotContain(SourceName, html);
            Assert.DoesNotContain("korat_member_attempt", html);
            using var noProof = await PostConsentAsync(browser, original.Submit());
            Assert.Equal(Forbidden, noProof.StatusCode);
            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentRechecksAtSubmissionAndRejectsExpiredAndWithdrawnChoices() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            var id = await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var form = await GetConsentFormAsync(browser, ConsentUrl());
            clock.Now += TimeSpan.FromMinutes(5);
            using var expired = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(BadRequest, expired.StatusCode);

            form = await GetConsentFormAsync(browser, ConsentUrl());
            Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
            using var withdrawn = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(Conflict, withdrawn.StatusCode);
            Assert.DoesNotContain(SourceName, await withdrawn.Content.ReadAsStringAsync());

            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberConsentDecision));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentFormRejectsAmbiguityAndChangesToTheOriginalRequestWithoutMintingCredentials() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            await RegisterConsentClientAsync(app, "second-app");
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var form = await GetConsentFormAsync(browser, ConsentUrl());
            var other = await GetConsentFormAsync(browser, ConsentUrl());
            foreach (var (key, value) in new (string, string?)[]
            {
                ("state", "unrelated-request"), ("client_id", "second-app"),
                ("code_challenge", other.Hidden["code_challenge"]), ("scope", "korat:mcp offline_access"),
                ("resource", ConsentOrigin + "/mcp/" + member.PrivateSpaceId),
                ("korat_publication", other.Choices.Single()), ("korat_member_attempt", other.Hidden["korat_member_attempt"]),
                ("korat_publication", null), ("korat_member_attempt", null),
                ("korat_space", member.PrivateSpaceId), ("submit", "allow"), ("__RequestVerificationToken", null)
            })
            {
                var fields = form.Submit();
                if (value == null) fields.Remove(key);
                else fields[key] = value;
                using var response = await PostConsentAsync(browser, fields);
                Assert.True(response.StatusCode is BadRequest or Forbidden, key + " / " + response.StatusCode);
                Assert.Null(response.Headers.Location);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.DoesNotContain(SourceName, await response.Content.ReadAsStringAsync());
            }

            foreach (var field in new[] { "korat_publication", "korat_member_attempt", "submit" })
            {
                var fields = form.Submit();
                using var duplicate = await PostConsentAsync(browser, fields.Append(new(field, fields[field])));
                Assert.Equal(BadRequest, duplicate.StatusCode);
                Assert.Null(duplicate.Headers.Location);
            }
            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ConsentRolloutCanBeDisabledBetweenGetAndPostAndRequiresRealSharing() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var keys = new EphemeralDataProtectionProvider();
            await using var app = await StartConsentHostAsync(connection, keys: keys);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var url = ConsentUrl();
            var form = await GetConsentFormAsync(browser, url);
            app.Configuration[MemberConsentWorkflow.EnabledKey] = null;
            await using var disabled = await StartConsentHostAsync(connection, keys: keys, sharingEnabled: false);
            using var another = ConsentBrowser(disabled, member);
            foreach (var current in new[] { browser, another })
            {
                var html = await current.GetStringAsync(url);
                Assert.DoesNotContain("korat_member_attempt", html);
                Assert.DoesNotContain(SourceName, html);
                Assert.Contains("korat_space", html);
                using var response = await PostConsentAsync(current, form.Submit());
                Assert.Equal(Forbidden, response.StatusCode);
                Assert.Null(response.Headers.Location);
            }
            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnerCanChooseTheRightSpaceAndAppWhenBothNamesMatch(bool hasMemberOffer) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            const string secondClient = "second-rehearsal-editor";
            await RegisterConsentClientAsync(app);
            await RegisterConsentClientAsync(app, secondClient);
            using var person = await SignInAsync(app, "recipient");
            using var colleague = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            if (hasMemberOffer)
                await ShareForConsentAsync(app, colleague, reviewer, person, "North");

            await using var db = Database(app);
            var original = await db.Spaces.SingleAsync(s => s.Id == person.PrivateSpaceId);
            var selected = new SpaceRecord
            {
                Id = Guid.NewGuid().ToString("N"), OwnerUserId = original.OwnerUserId,
                DisplayName = original.DisplayName, CreatedAt = original.CreatedAt, UpdatedAt = original.UpdatedAt,
            };
            db.Spaces.Add(selected);
            await db.SaveChangesAsync();
            using var browser = ConsentBrowser(app, person);
            var html = await browser.GetStringAsync(ConsentUrl(client: secondClient));
            Assert.Equal(hasMemberOffer, html.Contains("id=\"member-consent\"", StringComparison.Ordinal));
            Assert.Contains($"<bdi>{secondClient}</bdi>", html);
            var form = Assert.Single(Regex.Matches(html, @"<form\b.*?</form>", RegexOptions.Singleline),
                item => item.Value.Contains("name=\"korat_space\"", StringComparison.Ordinal)).Value;
            Assert.DoesNotContain(colleague.PrivateSpaceId, form);
            var choices = new[] { original, selected }.OrderBy(s => s.Id, StringComparer.Ordinal)
                .Select(s => new KoratAuthorizeEndpoints.SpaceChoice(s.Id, s.DisplayName)).ToArray();
            WebLanguageTests.AssertOwnerChoices(form, choices, singleDefault: false);
            var chosenRow = Assert.Single(Regex.Matches(form, @"<label\b.*?</label>", RegexOptions.Singleline),
                item => item.Value.Contains($">{selected.Id}<", StringComparison.Ordinal));
            var selection = Regex.Match(chosenRow.Value, "name=\"korat_space\" value=\"([^\"]+)\"");
            Assert.True(selection.Success);
            var fields = ParseConsentForm(form).Submit("allow", null);
            fields.Add("korat_space", selection.Groups[1].Value);
            using var response = await PostConsentAsync(browser, fields);
            AssertConsentCallback(response, fields["state"]);

            var consent = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .Include(item => item.Application).SingleAsync();
            Assert.Equal(person.Id.ToString("N"), consent.Subject);
            Assert.Equal(secondClient, consent.Application!.ClientId);
            using var properties = System.Text.Json.JsonDocument.Parse(consent.Properties!);
            Assert.Equal(selected.Id, properties.RootElement.GetProperty(KoratOAuthConstants.AuthorizationSpaceProperty).GetString());
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsentDoesNotChangeOwnedOrFixedSpaceAuthorizationForTheSameApplication(bool requestEnabled) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = requestEnabled.ToString();
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");

            using var browser = ConsentBrowser(app, member);
            using var forbidden = await browser.GetAsync(ConsentUrl(owner.PrivateSpaceId));
            Assert.Equal(Redirect, forbidden.StatusCode);
            var denial = QueryHelpers.ParseQuery(forbidden.Headers.Location!.Query);
            Assert.Equal("access_denied", denial["error"].ToString());
            Assert.False(denial.ContainsKey("code"));
            var common = ConsentUrl();
            var own = await GetConsentFormAsync(browser, common, "owned-consent");
            Assert.False(own.Hidden.ContainsKey("korat_member_attempt"));
            var ownFields = own.Submit("allow", null);
            ownFields["korat_space"] = member.PrivateSpaceId;
            using var personal = await PostConsentAsync(browser, ownFields);
            AssertConsentCallback(personal, own.Hidden["state"]);
            using var other = ConsentBrowser(app, owner);
            var fixedForm = await GetConsentFormAsync(other, ConsentUrl(owner.PrivateSpaceId), null);
            using var response = await PostConsentAsync(other, fixedForm.Submit("allow", null));
            AssertConsentCallback(response, fixedForm.Hidden["state"]);

            await using var db = Database(app);
            if (requestEnabled)
            {
                var grants = db.Set<OpenIddictEntityFrameworkCoreAuthorization>().Select(a => new { a.Id, a.Status }).OrderBy(a => a.Id);
                var tokens = db.Set<OpenIddictEntityFrameworkCoreToken>().Select(a => new { a.Id, a.Status }).OrderBy(a => a.Id);
                var before = await grants.ToListAsync();
                var previous = await tokens.ToListAsync();
                await SubmitServiceRequestAsync(browser);
                var original = Assert.Single((await ReadRequestsAsync(owner)).Received);
                Assert.Equal(NoContent, await ActOnRequestAsync(owner, original, "approve"));
                Assert.Equal(NoContent, await ActOnRequestAsync(member, original, "withdraw"));
                Assert.Equal(before, await grants.ToListAsync());
                Assert.Equal(previous, await tokens.ToListAsync());
            }
            var authorizations = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().ToListAsync();
            Assert.Equal(2, authorizations.Count);
            Assert.Single(authorizations, a => a.Subject == member.Id.ToString("N") && a.Properties!.Contains(member.PrivateSpaceId));
            Assert.Single(authorizations, a => a.Subject == owner.Id.ToString("N") && a.Properties!.Contains(owner.PrivateSpaceId));
            Assert.Equal(requestEnabled ? 1 : 0, await db.Set<MemberConsentDecision>().CountAsync());
        });

    private static void AssertConsentCallback(HttpResponseMessage response, string state)
    {
        Assert.Equal(Redirect, response.StatusCode);
        var callback = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal(ConsentCallback, callback.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.True(query["state"].ToString() == state);
        Assert.False(query.ContainsKey("error"));
        Assert.True(query["code"].Count == 1 && !string.IsNullOrEmpty(query["code"][0]));
    }

    [Fact]
    public Task ConsentWorksWithoutAnyPersonalSpaceAndShowsOnlyTheScopesRequested() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            var published = await ShareForConsentAsync(app, owner, reviewer, member, "North");
            await using var db = Database(app);
            // This fixture is deliberately a recipient-only account.
            Assert.Equal(1, await db.Spaces.Where(s => s.Id == member.PrivateSpaceId).ExecuteDeleteAsync());
            using var browser = ConsentBrowser(app, member);
            var online = ConsentUrl();
            var offline = online.Replace("scope=korat%3Amcp", "scope=korat%3Amcp%20offline_access", StringComparison.Ordinal);
            Assert.True(online != offline);
            foreach (var requested in new[] { online, offline })
            {
                var html = await browser.GetStringAsync(requested);
                Assert.Contains("member-consent", html);
                Assert.DoesNotContain("korat_space", html);
                var visible = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", ""));
                Assert.Contains(ConsentOrigin + "/mcp", visible);
                Assert.Contains(KoratOAuthConstants.McpScope, visible);
                Assert.Equal(requested == offline, visible.Contains("offline_access", StringComparison.Ordinal));
            }
            var form = await GetConsentFormAsync(browser, offline);
            using var result = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(OK, result.StatusCode);
            Assert.Equal(published, (await db.Set<MemberConsentDecision>().SingleAsync()).PublicationId);
            await NoCredentialsAsync(db);
        });

    [Theory]
    [InlineData("member_confirm")]
    [InlineData("member_deny")]
    public Task ConsentHandlesAnEndedSessionWithoutRedirectingToAnEmptyRequest(string action) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app, dcr: true);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);
            var page = await GetConsentFormAsync(browser, ConsentUrl());
            await using var db = Database(app);
            Assert.Equal(1, await db.AuthSessions.Where(s => s.UserId == new Korat.Domain.Auth.UserId(member.Id))
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, DateTimeOffset.UtcNow)));

            using var response = await PostConsentAsync(browser, page.Submit(action, action == "member_deny" ? null : 0));
            Assert.Equal(Forbidden, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            await NoCredentialsAsync(db);
        });

    [Theory]
    [InlineData("publisher")]
    [InlineData("reviewer")]
    [InlineData("recipient")]
    public Task ConsentDoesNotSurviveReassignmentOfAnyPublicationRole(string role) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            var space = await EnableAsync(owner, "North");
            var roles = new Dictionary<string, Account>
                { ["publisher"] = publisher, ["reviewer"] = reviewer, ["recipient"] = member };
            var assignments = new Dictionary<string, Guid>();
            foreach (var (name, account) in roles) assignments[name] = await InviteAsync(owner, space, account);
            await AddSourceAsync(app, space.SpaceId);
            async Task<Guid> PublishAsync()
            {
                var policy = await AssignmentAsync(owner, assignments["reviewer"], assignments["recipient"], assignments["publisher"]);
                var publication = await SubmitAsync(owner, publisher, policy);
                Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
                return publication;
            }

            var old = await PublishAsync();
            using var browser = ConsentBrowser(app, member);
            var form = await GetConsentFormAsync(browser, ConsentUrl());
            var revoked = assignments[role];
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{revoked}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            assignments[role] = await InviteAsync(owner, space, roles[role]);
            Assert.NotEqual(revoked, assignments[role]);

            using var stale = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(Conflict, stale.StatusCode);
            await using var db = Database(app);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberConsentDecision));

            // Even a new approval with the same names and people requires a fresh form.
            await WithdrawStaleAsync(owner, old);
            var current = await PublishAsync();
            Assert.NotEqual(old, current);
            using var replaced = await PostConsentAsync(browser, form.Submit());
            Assert.Equal(Conflict, replaced.StatusCode);
            var fresh = await GetConsentFormAsync(browser, ConsentUrl());
            using var accepted = await PostConsentAsync(browser, fresh.Submit());
            Assert.Equal(OK, accepted.StatusCode);
            Assert.Equal(current, (await db.Set<MemberConsentDecision>().SingleAsync()).PublicationId);
            await NoCredentialsAsync(db);
        });
}
