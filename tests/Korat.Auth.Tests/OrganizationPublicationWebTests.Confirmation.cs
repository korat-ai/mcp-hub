using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberConfirmationCommitsTheRedirectCodeBeforeHeadersAndConsumesTheApproval(bool offline) =>
        WithFreshDatabaseAsync(async connection =>
        {
            RequestRow? approved = null;
            var observed = 0;
            async Task ObserveRedirect(HttpContext context)
            {
                if (context.Request.Path != ConsentEndpoint || !HttpMethods.IsPost(context.Request.Method) ||
                    context.Response.StatusCode != (int)Redirect) return;
                var callback = new Uri(context.Response.Headers.Location.ToString());
                var code = QueryHelpers.ParseQuery(callback.Query)["code"].ToString();
                Assert.NotNull(approved);
                await AssertConfirmationCommittedAsync(context.RequestServices, approved, code);
                observed++;
            }

            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, issuance: true, clock: clock, onStarting: ObserveRedirect);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            string Intent() => offline
                ? ConsentUrl().Replace("scope=korat%3Amcp", "scope=korat%3Amcp%20offline_access", StringComparison.Ordinal)
                : ConsentUrl();
            var initial = Intent();
            approved = await ApproveConfirmationAsync(app, owner, employee, browser, initial);
            Assert.Equal(offline, approved.OfflineAccess);
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, initial));
            var url = QueryHelpers.AddQueryString(Intent(), "response_mode", "query");
            var (form, cancel) = await ConfirmationFormsAsync(browser, url);
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
            var fields = form.Submit("member_activate", null);
            using var response = await PostConsentAsync(browser, fields);
            AssertConsentCallback(response, fields["state"]);
            Assert.Equal(1, observed);
            var code = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].ToString();
            foreach (var repeated in new[] { fields, cancel.Submit("member_deny", null) })
            {
                using var replay = await PostConsentAsync(browser, repeated);
                Assert.Equal(Conflict, replay.StatusCode);
                Assert.Null(replay.Headers.Location);
            }
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, url));
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, Intent()));
            Assert.Equal(1, observed);
            await AssertConfirmationCommittedAsync(app.Services, approved, code);
        });

    [Fact]
    public Task MemberConfirmationCancellationConsumesTheWholePageButLeavesTheApprovalForAFreshRequest() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var url = ConsentUrl();
            var (form, cancel) = await ConfirmationFormsAsync(browser, url);
            var anotherTab = await ConfirmationFormAsync(browser, url);
            using var denial = await PostConsentAsync(browser, cancel.Submit("member_deny", null));
            Assert.Equal(Redirect, denial.StatusCode);
            var callback = Assert.IsType<Uri>(denial.Headers.Location);
            Assert.Equal(ConsentCallback, callback.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(callback.Query);
            Assert.Equal("access_denied", query["error"].ToString());
            Assert.True(query["state"].ToString() == form.Hidden["state"]);
            Assert.False(query.ContainsKey("code"));
            foreach (var stale in new[] { form, anotherTab })
            {
                using var response = await PostConsentAsync(browser, stale.Submit("member_activate", null));
                Assert.Equal(Conflict, response.StatusCode);
                Assert.Null(response.Headers.Location);
            }
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, url));
            Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.Null((await db.Set<MemberConsentDecision>().SingleAsync(d => !d.Approved)).PublicationId);
            await AssertReturnWritesAsync(db, decisions: 2, requestEvents: 2);
            var next = await ConfirmationFormAsync(browser, ConsentUrl());
            using var responseToFresh = await PostConsentAsync(browser, next.Submit("member_activate", null));
            AssertConsentCallback(responseToFresh, next.Hidden["state"]);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberConfirmationTwoReplicasCompetingForOneApprovalReturnOnlyOneCode(bool waitAtApproval) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var start = new ConfirmationStartBarrier();
            var keys = new EphemeralDataProtectionProvider();
            await using var first = await StartConsentHostAsync(connection, issuance: true, keys: keys, observer: start);
            await using var second = await StartConsentHostAsync(connection, issuance: true, keys: keys, observer: start);
            first.Configuration[RequestSwitch] = second.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(first);
            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, "employee");
            using var a = ConsentBrowser(first, employee);
            using var b = ConsentBrowser(second, employee);
            var approval = await ApproveConfirmationAsync(first, owner, employee, a);
            var one = await ConfirmationFormAsync(a, ConsentUrl());
            var two = await ConfirmationFormAsync(b, ConsentUrl());

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var db = Database(first);
            // Exercise the regular HTTP race and two blocked activations while the approval is held.
            await using var blocker = waitAtApproval ? await db.Database.BeginTransactionAsync(timeout.Token) : null;
            if (blocker is not null)
            {
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {approval.Id} FOR UPDATE
                    """, timeout.Token);
                start.Enable(timeout.Token);
            }
            HttpResponseMessage[] results;
            try
            {
                var left = PostConsentAsync(b, one.Submit("member_activate", null));
                var right = PostConsentAsync(a, two.Submit("member_activate", null));
                if (blocker is not null)
                {
                    await WaitForActivationLockAsync(db, 2, timeout.Token, left, right);
                    Assert.Equal(2, start.Arrivals);
                    await blocker.CommitAsync(timeout.Token);
                }
                results = await Task.WhenAll(left, right).WaitAsync(timeout.Token);
            }
            finally
            {
                // An early response can end the test while its peer is still waiting at the barrier.
                await timeout.CancelAsync();
            }
            using var responseA = results[0];
            using var responseB = results[1];
            var winner = Assert.Single(results, r => r.StatusCode == Redirect);
            var loser = Assert.Single(results, r => r.StatusCode == Conflict);
            Assert.Null(loser.Headers.Location);
            AssertConsentCallback(winner, (winner == responseA ? one : two).Hidden["state"]);
            var code = QueryHelpers.ParseQuery(winner.Headers.Location!.Query)["code"].ToString();
            await AssertConfirmationCommittedAsync(second.Services, approval, code);
        });

    // Both HTTP requests refresh the same browser session. Wait until both refreshes
    // finish before either transaction takes its snapshot.
    private sealed class ConfirmationStartBarrier : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken deadline;
        private int arrivals;

        public int Arrivals => Volatile.Read(ref arrivals);
        public void Enable(CancellationToken timeout) => deadline = timeout;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (deadline.CanBeCanceled && eventData.IsolationLevel == IsolationLevel.Serializable)
            {
                if (Interlocked.Increment(ref arrivals) == 2) bothReady.TrySetResult();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
                await bothReady.Task.WaitAsync(stop.Token);
            }
            return result;
        }
    }

    [Fact]
    public Task MemberConfirmationIsOptInAndLeavesOwnerAuthorizationAlone() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var keys = new EphemeralDataProtectionProvider();
            await using var app = await StartConsentHostAsync(connection, issuance: true, keys: keys);
            await using var standard = await StartConsentHostAsync(connection, keys: keys);
            app.Configuration[RequestSwitch] = standard.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            using var ordinary = ConsentBrowser(standard, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var url = ConsentUrl();
            var activation = await ConfirmationFormAsync(browser, url);
            var page = await ReadReturnPageAsync(ordinary, url);
            AssertReturnRow(page, approval, "Approved. Connection is still unavailable.");
            Assert.DoesNotContain("member_activate", page);
            using var disabled = await PostConsentAsync(ordinary, activation.Submit("member_activate", null));
            Assert.True(disabled.StatusCode is BadRequest or Forbidden);
            Assert.Null(disabled.Headers.Location);
            foreach (var flag in new[] { RequestSwitch, MemberConsentWorkflow.EnabledKey })
            {
                app.Configuration[flag] = "false";
                Assert.DoesNotContain("member_activate", await browser.GetStringAsync(url));
                using var denied = await PostConsentAsync(browser, activation.Submit("member_activate", null));
                Assert.True(denied.StatusCode is BadRequest or Forbidden);
                Assert.Null(denied.Headers.Location);
                app.Configuration[flag] = "true";
            }
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
            var own = await GetConsentFormAsync(browser, url, "owned-consent");
            var fields = own.Submit("allow", null);
            fields["korat_space"] = employee.PrivateSpaceId;
            using var personal = await PostConsentAsync(browser, fields);
            AssertConsentCallback(personal, own.Hidden["state"]);
            using var ownerBrowser = ConsentBrowser(app, owner);
            var fixedSpace = await GetConsentFormAsync(ownerBrowser, ConsentUrl(owner.PrivateSpaceId), null);
            using var fixedResult = await PostConsentAsync(ownerBrowser, fixedSpace.Submit("allow", null));
            AssertConsentCallback(fixedResult, fixedSpace.Hidden["state"]);
            var authorizations = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().ToListAsync();
            Assert.Equal(2, authorizations.Count);
            Assert.Single(authorizations, a => a.Subject == employee.Id.ToString("N") && a.Properties!.Contains(employee.PrivateSpaceId));
            Assert.Single(authorizations, a => a.Subject == owner.Id.ToString("N") && a.Properties!.Contains(owner.PrivateSpaceId));
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.False(await db.Grants.AnyAsync());
        });

    [Fact]
    public Task MemberConfirmationConsumesOnlyTheSelectedNamesakeAndFencesOtherActionsOnThatPage() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var north = await SignInAsync(app, "north");
            using var south = await SignInAsync(app, "south");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            await ShareForConsentAsync(app, north, reviewer, employee, "North");
            await ShareForConsentAsync(app, south, reviewer, employee, "South");
            foreach (var owner in new[] { north, south })
            {
                await SubmitServiceRequestAsync(browser);
                var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
                Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            }

            var approved = (await ReadRequestsAsync(employee)).Sent;
            var selected = Assert.Single(approved, r => r.OwnerId == south.Id);
            var other = Assert.Single(approved, r => r.OwnerId == north.Id);
            Assert.Equal(selected.Name, other.Name);
            var page = await ReadReturnPageAsync(browser, ConsentUrl());
            var rows = Regex.Matches(page, """<li\b[^>]*data-request-status="approved"[^>]*>.*?</li>""",
                RegexOptions.Singleline).Select(m => m.Value).ToArray();
            Assert.Equal(2, rows.Length);
            PageForm ActionFor(RequestRow request)
            {
                var row = Assert.Single(rows, r => r.Contains($"<bdi>{request.OrganizationName}</bdi>", StringComparison.Ordinal));
                Assert.Contains(request.PublicationId.ToString("N")[..8], row);
                Assert.Contains("value=\"member_activate\"", row);
                return ParseConsentForm(row);
            }
            var chosen = ActionFor(selected);
            var sibling = ActionFor(other);
            Assert.True(chosen.Hidden["korat_activation"] != sibling.Hidden["korat_activation"]);
            using var issued = await PostConsentAsync(browser, chosen.Submit("member_activate", null));
            AssertConsentCallback(issued, chosen.Hidden["state"]);
            using var replay = await PostConsentAsync(browser, sibling.Submit("member_activate", null));
            Assert.Equal(Conflict, replay.StatusCode);
            Assert.Null(replay.Headers.Location);

            await using var db = Database(app);
            var activation = await db.Set<MemberActivation>().SingleAsync();
            Assert.Equal(selected.Id, activation.RequestId);
            Assert.Equal(south.PrivateSpaceId, (await db.Grants.SingleAsync()).SpaceId);
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync());
            var remaining = await ConfirmationFormAsync(browser, ConsentUrl());
            using var next = await PostConsentAsync(browser, remaining.Submit("member_activate", null));
            AssertConsentCallback(next, remaining.Hidden["state"]);
            Assert.Equal(2, await db.Set<MemberActivation>().CountAsync());
            Assert.True(await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == other.Id));
            Assert.True(await db.Grants.AnyAsync(g => g.SpaceId == north.PrivateSpaceId));
        });
}
