using System.Net;
using System.Text.RegularExpressions;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string ConnectsForAnHour = "The connection lasts about an hour.";
    private const string RenewsConnection = "the app can renew its connection without you";

    [Fact]
    public Task DeniedRequestForRenewalLeavesTheOrdinaryConnectionAndShowsEachLimitBeforeSending() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start(pilot: ConfigureLiveTeams);
            using var client = CreateRenewalClient(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");

            // Nobody can confirm access with another registered callback, so its form promises nothing.
            var elsewhere = BeginRenewalAuthorization(AdmissionResource, offline: true).Url.Replace(
                Uri.EscapeDataString(ConsentCallback), Uri.EscapeDataString(LiveTeamsAlternateCallback), StringComparison.Ordinal);
            AssertLimitsBeforeSending(await ReadReturnPageAsync(browser, elsewhere), access: false, connection: null);

            var ordinary = await SendAsync(offline: false);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, ordinary, "approve"));
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, ordinary));
            AssertRenewalSuccess(tokens, offline: false);
            var binding = await ValidateRenewalMemberAsync(app, tokens.Access!, ordinary, accessOffline: false);
            var before = Assert.Single((await ReadRequestsAsync(employee)).Sent);

            // Asking for renewal is a new request. A refusal concerns only that request.
            var wider = await SendAsync(offline: true);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, wider, "deny"));
            var sent = (await ReadRequestsAsync(employee)).Sent;
            Assert.Equal("denied", Assert.Single(sent, row => row.Id == wider.Id).Status);
            Assert.Equal(before, Assert.Single(sent, row => row.Id == ordinary.Id));
            Assert.Equal(binding, await ValidateRenewalMemberAsync(app, tokens.Access!, ordinary, accessOffline: false));
            await AssertRenewalGrantStatusAsync(app, binding.Key.ActivationId, GrantStatus.Active);
            await using var db = Database(app);
            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync());

            async Task<RequestRow> SendAsync(bool offline)
            {
                var url = BeginRenewalAuthorization(AdmissionResource, offline).Url;
                var limit = offline ? RenewsConnection : ConnectsForAnHour;
                AssertLimitsBeforeSending(await ReadReturnPageAsync(browser, url), access: true, connection: limit);
                await SubmitServiceRequestAsync(browser, url: url);
                var waiting = await ReadReturnPageAsync(browser, url);
                Assert.Contains("data-request-status=\"pending\"", waiting);
                Assert.Contains(limit, waiting);
                Assert.DoesNotContain(offline ? ConnectsForAnHour : RenewsConnection, waiting);
                var row = Assert.Single((await ReadRequestsAsync(owner)).Received, request => request.Status == "pending");
                Assert.Equal(offline, row.OfflineAccess);
                return row;
            }
        });

    /// <summary>The block that the button for sending the request announces, on a page the server has answered with.</summary>
    private static void AssertLimitsBeforeSending(string page, bool access, string? connection)
    {
        Assert.Contains("value=\"member_request\" class=\"primary\" aria-describedby=\"member-effect\"", page);
        var effect = WebUtility.HtmlDecode(Assert.Single(Regex.Matches(page,
            "<div id=\"member-effect\" class=\"effect\">(.*?)</div>", RegexOptions.Singleline)).Value);
        Assert.Contains("The request expires 24 hours after you send it.", effect);
        Assert.Equal(access, effect.Contains("Confirmed access lasts until it is revoked.", StringComparison.Ordinal));
        Assert.Equal(!access, effect.Contains("Check the catalog for the owner’s decision and next steps.", StringComparison.Ordinal));
        foreach (var limit in new[] { ConnectsForAnHour, RenewsConnection })
            Assert.Equal(limit == connection, effect.Contains(limit, StringComparison.Ordinal));
    }
}
