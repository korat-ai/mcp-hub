using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string Requests = Sharing + "/service-requests";
    private const string RequestSwitch = "Organizations:MemberRequestsEnabled";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Inbox(Guid AccountId, RequestRow[] Sent, RequestRow[] Received, bool RegistrationChanged);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RequestRow(Guid Id, Guid Version, string Status, Guid EmployeeId, string? EmployeeName,
        Guid OwnerId, string? OwnerName, string ClientId, string ClientName, string OrganizationName, string SpaceName,
        Guid PublicationId, Guid Revision, string Name, string Mode, DateTimeOffset ApprovedAt, string Resource,
        bool OfflineAccess, DateTimeOffset SubmittedAt, DateTimeOffset ExpiresAt, int? CallbackNumber, string? Confirmation = null,
        string? WithdrawalCheck = null, bool? ConnectionAttemptRecorded = null, bool? CanRevokeApproval = null,
        bool? AccessUntilRevoked = null);

    private static async Task<Inbox> ReadRequestsAsync(Account account)
    {
        using var response = await account.Client.GetAsync(Requests);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(text.Contains(SourceUrl, StringComparison.Ordinal));
        var inbox = Assert.IsType<Inbox>(JsonSerializer.Deserialize<Inbox>(text, WebJson));
        Assert.Equal(account.Id, inbox.AccountId);
        Assert.All(inbox.Sent, row => Assert.Equal(account.Id, row.EmployeeId));
        Assert.All(inbox.Received, row => Assert.Equal(account.Id, row.OwnerId));
        using var document = JsonDocument.Parse(text);
        foreach (var row in document.RootElement.GetProperty("sent").EnumerateArray()
                     .Concat(document.RootElement.GetProperty("received").EnumerateArray()))
        {
            if (row.TryGetProperty("canRevokeApproval", out var revoke))
            {
                Assert.Equal(JsonValueKind.True, revoke.ValueKind);
                Assert.Equal(account.Id, row.GetProperty("ownerId").GetGuid());
                Assert.Equal("approved", row.GetProperty("status").GetString());
            }
            if (row.TryGetProperty("connectionAttemptRecorded", out var attempt))
            {
                Assert.Equal(JsonValueKind.True, attempt.ValueKind);
                Assert.Equal("approved", row.GetProperty("status").GetString());
                Assert.Equal("confirmed", row.GetProperty("confirmation").GetString());
            }
            if (row.GetProperty("status").GetString() != "withdrawn")
                Assert.False(row.TryGetProperty("withdrawalCheck", out _));
            else if (row.TryGetProperty("withdrawalCheck", out var check))
                Assert.Contains(check.GetString(), new[] { "no_grants", "pending", "incomplete", "completed" });
        }
        // These fixtures compare the common request facts across both roles.
        // OwnerRevocation also asserts the owner-only offer on the wire.
        return inbox with { Received = inbox.Received.Select(r => r with { CanRevokeApproval = null }).ToArray() };
    }

    private static Task<HttpStatusCode> ActOnRequestAsync(Account actor, RequestRow row, string action) =>
        PostAsync(actor.Client, $"{Requests}/{row.Id}/{action}", new { AccountId = actor.Id, row.Version });

    private static async Task SubmitServiceRequestAsync(HttpClient browser, int option = 0, string? url = null)
    {
        var form = await GetConsentFormAsync(browser, url ?? ConsentUrl(), requestOption: option);
        using var receipt = await PostConsentAsync(browser, form.Submit("member_request", option));
        Assert.Equal(OK, receipt.StatusCode);
        Assert.Null(receipt.Headers.Location);
        Assert.True(receipt.Headers.CacheControl?.NoStore);
        var html = await receipt.Content.ReadAsStringAsync();
        Assert.True(html.Contains("/app/catalog", StringComparison.Ordinal));
        Assert.False(html.Contains(form.Hidden["state"], StringComparison.Ordinal));
    }

    [Fact]
    public Task RequestNamesOnePublicationAndOneOwnerAndStaysSeparateFromAccess()
        => WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var north = await SignInAsync(app, "north");
            using var south = await SignInAsync(app, "south");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, north, reviewer, employee, "North");
            var selected = await ShareForConsentAsync(app, south, reviewer, employee, "South");
            using var browser = ConsentBrowser(app, employee);
            var url = ConsentUrl();
            var page = await browser.GetStringAsync(url);
            Assert.True(page.Contains("member_request", StringComparison.Ordinal),
                "The member cannot request owner review of a service from the client form.");
            await SubmitServiceRequestAsync(browser, 1, url);

            var row = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(row, Assert.Single((await ReadRequestsAsync(south)).Received));
            Assert.Equal("pending", row.Status);
            Assert.Equal(selected, row.PublicationId);
            Assert.Equal(south.Id, row.OwnerId);
            Assert.Equal(employee.Id, row.EmployeeId);
            Assert.Equal("South", row.OrganizationName);
            Assert.Equal(SourceName, row.Name);
            Assert.Equal("anonymousHttp", row.Mode);
            Assert.Equal(ConsentClientId, row.ClientId);
            Assert.Equal(ConsentOrigin + "/mcp", row.Resource);
            Assert.False(row.OfflineAccess);
            Assert.Null(row.CallbackNumber);
            Assert.Equal(TimeSpan.FromHours(24), row.ExpiresAt - row.SubmittedAt);
            Assert.NotEqual(Guid.Empty, row.Revision);
            Assert.NotEqual(Guid.Empty, row.Version);
            foreach (var outsider in new[] { north, reviewer })
            {
                var inbox = await ReadRequestsAsync(outsider);
                Assert.Empty(inbox.Received);
                Assert.Empty(inbox.Sent);
            }
            // The owner reviews after the originating form has expired.
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.Equal(NoContent, await ActOnRequestAsync(south, row, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("approved", approved.Status);
            Assert.NotEqual(row.Version, approved.Version);
            Assert.Equal(row.ExpiresAt, approved.ExpiresAt);
            Assert.Equal(Conflict, await ActOnRequestAsync(south, row, "deny"));

            clock.Now += OrganizationSsoProof.Lifetime;
            using var expired = await south.Client.GetAsync(Requests);
            Assert.Equal(Forbidden, expired.StatusCode);
            Assert.Equal(Forbidden, await ActOnRequestAsync(employee, approved, "withdraw"));
            using var renewedOwner = await SignInAsync(app, "south");
            using var renewedEmployee = await SignInAsync(app, "employee");
            Assert.Equal(approved, Assert.Single((await ReadRequestsAsync(renewedOwner)).Received));
            Assert.Equal(NoContent, await ActOnRequestAsync(renewedEmployee, approved, "withdraw"));
            var withdrawn = Assert.Single((await ReadRequestsAsync(renewedOwner)).Received);
            Assert.Equal("withdrawn", withdrawn.Status);
            using var laterEmployee = await SignInAsync(app, "employee");
            Assert.Equal(withdrawn, Assert.Single((await ReadRequestsAsync(laterEmployee)).Sent));

            await using var db = Database(app);
            var receipt = await db.Set<MemberConsentDecision>().SingleAsync();
            Assert.Equal(selected, receipt.PublicationId);
            Assert.Equal(row.Revision, receipt.CandidateId);
            Assert.Empty(await db.AccessRequests.ToListAsync());
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation()
        => WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            var fixture = await PreparePilotWebAsync(start, CancellationToken.None);
            await using var app = await start(pilot: settings => SetPilot(settings, fixture.Space.OrganizationId!.Value,
                fixture.Space.SpaceId, fixture.Server, fixture.Revision));
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var peer = await SignInAsync(app, "peer");
            using var browser = ConsentBrowser(app, employee);

            // This entry connects one service. The list can have others, so access is not promised before the choice.
            AssertLimitsBeforeSending(await ReadReturnPageAsync(browser, ConsentUrl()), access: false, connection: ConnectsForAnHour);
            await SubmitServiceRequestAsync(browser);
            var original = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal("pending", original.Status);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, original, "deny"));
            var denied = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(original.Id, denied.Id);
            Assert.Equal("denied", denied.Status);

            // Give the two requests distinguishable deadlines even on the test clock.
            clock.Now += TimeSpan.FromMinutes(1);
            await SubmitServiceRequestAsync(browser);
            var received = (await ReadRequestsAsync(owner)).Received;
            Assert.Equal(2, received.Length);
            Assert.Contains(denied, received);
            var replacement = Assert.Single(received, row => row.Status == "pending");
            Assert.NotEqual(denied.Id, replacement.Id);
            Assert.NotEqual(denied.ExpiresAt, replacement.ExpiresAt);
            Assert.Equal(denied.Revision, replacement.Revision);
            Assert.All(received, row =>
            {
                Assert.Equal(employee.Id, row.EmployeeId);
                Assert.Equal(ConsentClientId, row.ClientId);
                Assert.Equal(fixture.Publication, row.PublicationId);
            });
            var sent = (await ReadRequestsAsync(employee)).Sent;
            Assert.Equal(2, sent.Length);
            Assert.Contains(denied, sent);
            Assert.Contains(replacement, sent);

            var pendingPage = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertReturnRow(pendingPage, replacement, "Waiting for the owner");
            Assert.DoesNotContain("member_activate", pendingPage);
            // Use the current denied version so an outdated version cannot explain the conflict.
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, denied, "approve"));
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, replacement, "approve"));
            var decided = (await ReadRequestsAsync(employee)).Sent;
            Assert.Equal(2, decided.Length);
            Assert.Contains(denied, decided);
            var approved = Assert.Single(decided, row => row.Status == "approved");
            Assert.Equal(replacement.Id, approved.Id);
            Assert.Equal(replacement.ExpiresAt, approved.ExpiresAt);
            Assert.Equal("returnToApp", approved.Confirmation);
            Assert.Empty((await ReadRequestsAsync(peer)).Sent);
            var ready = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertReturnRow(ready, approved, "Approved. Ready to connect.", canActivate: true);
            AssertRequestIdAbsent(ready, denied.Id);
            var form = ParseConfirmationForms(ready).Activate;

            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 4);

            // Submit the form we actually checked. A second GET creates a different attempt.
            using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
            AssertConsentCallback(response, form.Hidden["state"]);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            Assert.Equal(approved.Id, activation.RequestId);
            Assert.Equal(approved.Version, activation.ApprovedVersion);
            Assert.Equal(employee.Id, activation.AccountId);
            var history = (await ReadRequestsAsync(employee)).Sent;
            Assert.Equal(2, history.Length);
            Assert.Contains(denied, history);
            Assert.Equal(approved with { Confirmation = "confirmed", AccessUntilRevoked = true }, Assert.Single(history, row => row.Id == approved.Id));
            Assert.Empty((await ReadRequestsAsync(peer)).Sent);
            var consumed = await ReadReturnPageAsync(browser, ConsentUrl());
            AssertReturnRow(consumed, approved with { Status = "consumed", AccessUntilRevoked = true }, "This approval has already been used.");
            AssertRequestIdAbsent(consumed, denied.Id);
            Assert.DoesNotContain("value=\"member_activate\"", consumed);
            Assert.DoesNotContain("value=\"member_request\"", consumed);
            Assert.False(await db.Sessions.AnyAsync());
        });

    [Fact]
    public Task RequestNeedsAnExplicitFreshFormAndStableClientAndCanBeDisabled()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await RegisterConsentClientAsync(app);
            await RegisterConsentClientAsync(app, "temporary", dcr: true);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            using var disabled = await owner.Client.GetAsync(Requests);
            Assert.Equal(NotFound, disabled.StatusCode);
            using var withoutProof = app.GetTestClient();
            withoutProof.BaseAddress = new Uri(ConsentOrigin);
            using var beforeAuthentication = await withoutProof.GetAsync(Requests);
            Assert.Equal(NotFound, beforeAuthentication.StatusCode);
            var ordinary = await GetConsentFormAsync(browser, ConsentUrl());
            using var saved = await PostConsentAsync(browser, ordinary.Submit());
            Assert.Equal(OK, saved.StatusCode);
            var openedBefore = await GetConsentFormAsync(browser, ConsentUrl());

            app.Configuration[RequestSwitch] = "true";
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            using var upgraded = await PostConsentAsync(browser, openedBefore.Submit("member_request"));
            Assert.Equal(BadRequest, upgraded.StatusCode);
            var temporary = ConsentUrl(client: "temporary");
            Assert.False((await browser.GetStringAsync(temporary)).Contains("member_request", StringComparison.Ordinal));
            var dcrForm = await GetConsentFormAsync(browser, temporary);
            using var notEligible = await PostConsentAsync(browser, dcrForm.Submit("member_request"));
            Assert.Equal(BadRequest, notEligible.StatusCode);
            using var dcrReceipt = await PostConsentAsync(browser, dcrForm.Submit());
            Assert.Equal(OK, dcrReceipt.StatusCode);

            var implicitUri = ConsentUrl().Replace("&redirect_uri=" + Uri.EscapeDataString(ConsentCallback), "", StringComparison.Ordinal);
            Assert.DoesNotContain("redirect_uri", implicitUri);
            var implicitForm = await GetConsentFormAsync(browser, implicitUri);
            using var noCallback = await PostConsentAsync(browser, implicitForm.Submit("member_request"));
            Assert.Equal(BadRequest, noCallback.StatusCode);

            var preview = await GetConsentFormAsync(browser, ConsentUrl());
            using var changed = await PostConsentAsync(browser, preview.Submit("member_confirm"));
            Assert.Equal(BadRequest, changed.StatusCode);
            using var missing = await PostConsentAsync(browser, preview.Submit("member_request", null));
            Assert.Equal(BadRequest, missing.StatusCode);
            using var cancel = await PostConsentAsync(browser, preview.Submit("member_deny", null));
            Assert.Equal(Redirect, cancel.StatusCode);
            Assert.True(cancel.Headers.Location!.Query.Contains("error=access_denied", StringComparison.Ordinal));
            using var replay = await PostConsentAsync(browser, preview.Submit("member_request"));
            Assert.Equal(Conflict, replay.StatusCode);
            Assert.Empty((await ReadRequestsAsync(owner)).Received);

            var late = await GetConsentFormAsync(browser, ConsentUrl());
            app.Configuration[RequestSwitch] = "false";
            using var blocked = await PostConsentAsync(browser, late.Submit("member_request"));
            Assert.True(blocked.StatusCode is BadRequest or Forbidden);
            app.Configuration[RequestSwitch] = "true";
            app.Configuration[MemberConsentWorkflow.EnabledKey] = "false";
            using var alsoDisabled = await employee.Client.GetAsync(Requests);
            Assert.Equal(NotFound, alsoDisabled.StatusCode);
            await using var db = Database(app);
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.Equal(3, await db.Set<MemberConsentDecision>().CountAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberServiceRequest));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestDecisionsCheckBrowserIdentityVersionAndCurrentPublication()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var stranger = await SignInAsync(app, "stranger");
            var publication = await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var row = Assert.Single((await ReadRequestsAsync(owner)).Received);
            var approve = $"{Requests}/{row.Id}/approve";
            var command = new { AccountId = owner.Id, row.Version };
            using var visitor = app.GetTestClient();
            visitor.BaseAddress = new Uri(ConsentOrigin);
            using var signedOut = await visitor.GetAsync(Requests);
            Assert.Equal(Unauthorized, signedOut.StatusCode);
            var session = owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ")
                .Single(c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));
            visitor.DefaultRequestHeaders.Add("Cookie", session);
            using var noProof = await visitor.GetAsync(Requests);
            Assert.Equal(Forbidden, noProof.StatusCode);
            using var api = ConsentBrowser(app, owner);
            Assert.Equal(BadRequest, await PostAsync(api, approve, command));
            api.DefaultRequestHeaders.Add(CsrfHeader, owner.Client.DefaultRequestHeaders.GetValues(CsrfHeader).Single());
            api.DefaultRequestHeaders.Add("Authorization", "Bearer synthetic");
            using var mixed = await api.GetAsync(Requests);
            Assert.Equal(Forbidden, mixed.StatusCode);
            Assert.Equal(Forbidden, await PostAsync(api, approve, command));
            Assert.Equal(BadRequest, await PostAsync(owner.Client, approve, new { AccountId = owner.Id, row.Version, Extra = true }));
            Assert.Equal(BadRequest, await PostAsync(owner.Client, approve, new { AccountId = owner.Id }));
            Assert.Equal(Conflict, await PostAsync(owner.Client, approve, new { AccountId = employee.Id, row.Version }));
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, row with { Version = Guid.NewGuid() }, "approve"));
            foreach (var other in new[] { reviewer, stranger, employee })
            {
                Assert.Equal(NotFound, await ActOnRequestAsync(other, row, "approve"));
                Assert.Equal(NotFound, await ActOnRequestAsync(other, row, "deny"));
            }
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, row, "withdraw"));
            app.Configuration[RequestSwitch] = "false";
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, row, "approve"));
            app.Configuration[RequestSwitch] = "true";
            Assert.Equal(row, Assert.Single((await ReadRequestsAsync(employee)).Sent));

            Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            var lost = await ActOnRequestAsync(owner, row, "approve");
            Assert.True(lost is NotFound or Conflict);
            await using var db = Database(app);
            var stored = await db.Set<MemberServiceRequest>().SingleAsync();
            Assert.Null(stored.DecidedBy);
            Assert.Null(stored.DecidedAt);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestAcrossTwoHostsCommitsOneSubmissionAndOneOwnerDecision()
        => WithFreshDatabaseAsync(async connection =>
        {
            var keys = new EphemeralDataProtectionProvider();
            await using var first = await StartConsentHostAsync(connection, keys: keys, catalog: new CatalogReader());
            await using var other = await StartConsentHostAsync(connection, keys: keys);
            first.Configuration[RequestSwitch] = other.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(first);
            using var owner = await SignInAsync(first, "owner");
            using var otherOwner = await SignInAsync(other, "owner");
            Assert.Equal(owner.Id, otherOwner.Id);
            using var reviewer = await SignInAsync(first, "reviewer");
            using var employee = await SignInAsync(first, "employee");
            var publication = await ShareForConsentAsync(first, owner, reviewer, employee, "North");
            using var a = ConsentBrowser(first, employee);
            using var b = ConsentBrowser(other, employee);
            await using var db = Database(other);
            // A recipient can request an approved service without owning a Space.
            Assert.Equal(1, await db.Spaces.Where(s => s.Id == employee.PrivateSpaceId).ExecuteDeleteAsync());
            using var personalCatalog = await employee.Client.GetAsync(CatalogPath);
            Assert.Equal(Forbidden, personalCatalog.StatusCode);
            using var unavailable = JsonDocument.Parse(await personalCatalog.Content.ReadAsStringAsync());
            Assert.Equal("no_default_space", unavailable.RootElement.GetProperty("error").GetString());
            static string Offline() => ConsentUrl().Replace("scope=korat%3Amcp",
                "scope=korat%3Amcp%20offline_access", StringComparison.Ordinal);
            var left = await GetConsentFormAsync(a, Offline());
            var right = await GetConsentFormAsync(b, Offline());
            var sends = await Task.WhenAll(PostConsentAsync(a, left.Submit("member_request")),
                PostConsentAsync(b, right.Submit("member_request")));
            using var one = sends[0];
            using var two = sends[1];
            Assert.True((one.StatusCode, two.StatusCode) is (OK, Conflict) or (Conflict, OK));
            var pending = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.True(pending.OfflineAccess);
            Assert.Equal(pending, Assert.Single((await ReadRequestsAsync(otherOwner)).Received));
            var decisions = await Task.WhenAll(ActOnRequestAsync(owner, pending, "approve"),
                ActOnRequestAsync(otherOwner, pending, "deny"));
            Assert.True((decisions[0], decisions[1]) is (NoContent, Conflict) or (Conflict, NoContent));
            var approved = decisions[0] == NoContent;
            var result = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(approved ? "approved" : "denied", result.Status);
            Assert.Equal(result, Assert.Single((await ReadRequestsAsync(owner)).Received));
            var request = await db.Set<MemberServiceRequest>().SingleAsync();
            Assert.Equal(pending.Id, request.Id);
            Assert.Equal(publication, request.PublicationId);
            Assert.Equal(pending.Version, request.ReviewedVersion);
            Assert.Equal(owner.Id, request.DecidedBy);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ConsentCallback))), request.RedirectDigest);
            Assert.Equal(request.ConsentRevision, (await db.Set<MemberConsentDecision>().SingleAsync()).Revision);
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberConsentDecision));
            var events = await db.AuditEvents.Where(e => e.Action == AuditActions.MemberServiceRequest).ToListAsync();
            Assert.Equal(2, events.Count);
            var actions = new List<string>();
            foreach (var entry in events)
            {
                Assert.Equal(request.Id.ToString("N"), entry.TargetId);
                using var details = JsonDocument.Parse(entry.DetailsJson!);
                var payload = details.RootElement;
                Assert.Equal(["action", "candidateId", "publicationId"], payload.EnumerateObject().Select(p => p.Name).Order());
                Assert.Equal(request.PublicationId, payload.GetProperty("publicationId").GetGuid());
                Assert.Equal(request.CandidateId, payload.GetProperty("candidateId").GetGuid());
                actions.Add(payload.GetProperty("action").GetString()!);
            }
            Assert.Contains("submit", actions);
            Assert.Contains(approved ? "approve" : "deny", actions);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestAfterApplicationChangeNeedsFreshConsentEvenWithTheSamePublicId()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, catalog: new CatalogReader());
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            using var catalog = await employee.Client.GetAsync(CatalogPath);
            Assert.Equal(OK, catalog.StatusCode);
            Assert.True((await catalog.Content.ReadAsStringAsync()).Contains(pending.PublicationId.ToString(), StringComparison.Ordinal));
            await using var db = Database(app);
            foreach (var prior in new[] { "pending", "approved" })
            {
                var current = Assert.Single((await ReadRequestsAsync(employee)).Sent);
                Assert.Equal(prior, current.Status);
                await using var scope = app.Services.CreateAsyncScope();
                var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
                await SpaceMcpOAuthClientSeeder.UpsertAsync(manager, new SpaceMcpOAuthOptions
                {
                    ClientId = ConsentClientId, DisplayName = $"Synthetic editor {prior}", RedirectUris = [ConsentCallback]
                }, CancellationToken.None);
                var ownerView = await ReadRequestsAsync(owner);
                Assert.Empty(ownerView.Received);
                Assert.False(ownerView.RegistrationChanged);
                var employeeView = await ReadRequestsAsync(employee);
                Assert.Empty(employeeView.Sent);
                Assert.True(employeeView.RegistrationChanged);
                Assert.False((await ReadRequestsAsync(reviewer)).RegistrationChanged);
                Assert.True(await ActOnRequestAsync(owner, current, "approve") is NotFound or Conflict);
                Assert.NotNull((await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == current.Id))
                    .RegistrationInvalidatedAt);
                await SubmitServiceRequestAsync(browser);
                Assert.False((await ReadRequestsAsync(employee)).RegistrationChanged);
                var replacement = Assert.Single((await ReadRequestsAsync(owner)).Received);
                Assert.NotEqual(current.Id, replacement.Id);
                Assert.Equal("pending", replacement.Status);
                if (prior == "pending") Assert.Equal(NoContent, await ActOnRequestAsync(owner, replacement, "approve"));
                else Assert.Equal(NoContent, await ActOnRequestAsync(owner, replacement, "deny"));
            }
            var declined = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("denied", declined.Status);
            Assert.Equal(Conflict, await ActOnRequestAsync(employee, declined, "withdraw"));
            await NoCredentialsAsync(db);
        });


    [Theory]
    [InlineData("publisher")]
    [InlineData("reviewer")]
    [InlineData("recipient")]
    public Task RequestCannotSurviveRemovingAndRestoringAParticipant(string role) =>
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
            app.Configuration[RequestSwitch] = "true";
            await SubmitServiceRequestAsync(browser);
            var original = Assert.Single((await ReadRequestsAsync(owner)).Received);
            var revoked = assignments[role];
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{revoked}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            assignments[role] = await InviteAsync(owner, space, roles[role]);
            Assert.NotEqual(revoked, assignments[role]);

            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            Assert.Empty((await ReadRequestsAsync(member)).Sent);
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, original, "approve"));
            await WithdrawStaleAsync(owner, old);
            var current = await PublishAsync();
            Assert.NotEqual(old, current);
            Assert.Empty((await ReadRequestsAsync(owner)).Received);
            Assert.Empty((await ReadRequestsAsync(member)).Sent);
            Assert.Equal(NotFound, await ActOnRequestAsync(owner, original, "approve"));
            await SubmitServiceRequestAsync(browser);
            var replacement = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.NotEqual(original.Id, replacement.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, replacement, "approve"));
            await using var db = Database(app);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestDistinguishesTwoRegisteredCallbacksWithoutDisclosingAddressesInTheInbox()
        => WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = "true";
            await using var scope = app.Services.CreateAsyncScope();
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            const string second = "https://client.example.test/other/callback";
            await SpaceMcpOAuthClientSeeder.UpsertAsync(manager, new SpaceMcpOAuthOptions
            {
                ClientId = ConsentClientId, DisplayName = "Synthetic editor", RedirectUris = [ConsentCallback, second]
            }, CancellationToken.None);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");
            using var browser = ConsentBrowser(app, employee);
            browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-MX");
            var first = ConsentUrl();
            var other = ConsentUrl().Replace(Uri.EscapeDataString(ConsentCallback),
                Uri.EscapeDataString(second), StringComparison.Ordinal);
            Assert.NotEqual(first, other);
            var form = await GetConsentFormAsync(browser, first);
            var command = form.Submit("member_request");
            command["redirect_uri"] = second;
            using var changed = await PostConsentAsync(browser, command);
            Assert.Equal(Forbidden, changed.StatusCode);
            Assert.Empty((await ReadRequestsAsync(owner)).Received);

            var numbers = new HashSet<int>();
            foreach (var url in new[] { first, other })
            {
                var page = await browser.GetStringAsync(url);
                Assert.True(page.Contains("Solicitar acceso al servicio", StringComparison.Ordinal));
                var number = Enumerable.Range(1, 2).Single(n =>
                    page.Contains($"<dt>Número de URL de retorno</dt><dd>{n}</dd>", StringComparison.Ordinal));
                Assert.True(numbers.Add(number));
                await SubmitServiceRequestAsync(browser, url: url);
                var inbox = (await ReadRequestsAsync(owner)).Received;
                Assert.Equal(numbers.Count, inbox.Length);
                Assert.Equal(number, inbox[0].CallbackNumber);
                Assert.Contains(inbox[0], (await ReadRequestsAsync(employee)).Sent);
            }
            var body = await owner.Client.GetStringAsync(Requests);
            Assert.False(body.Contains("client.example.test", StringComparison.Ordinal));
            await using var db = Database(app);
            Assert.Equal(2, await db.Set<MemberServiceRequest>().Select(r => r.RedirectDigest).Distinct().CountAsync());
            await NoCredentialsAsync(db);
        });

}
