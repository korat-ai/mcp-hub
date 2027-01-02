using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task DeniedRequestForRenewalLeavesTheOrdinaryConnectionAndShowsEachLimitBeforeSending() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            const string hour = "The connection lasts about an hour.";
            const string renewal = "the app can renew its connection without you";
            await using var app = await start(pilot: ConfigureLiveTeams);
            using var client = CreateRenewalClient(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            await ShareForConsentAsync(app, owner, reviewer, employee, "North");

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
                AssertLimit(await ReadReturnPageAsync(browser, url), "value=\"member_request\"");
                await SubmitServiceRequestAsync(browser, url: url);
                AssertLimit(await ReadReturnPageAsync(browser, url), "data-request-status=\"pending\"");
                var row = Assert.Single((await ReadRequestsAsync(owner)).Received, request => request.Status == "pending");
                Assert.Equal(offline, row.OfflineAccess);
                return row;

                void AssertLimit(string page, string state)
                {
                    Assert.Contains(state, page);
                    Assert.Contains(offline ? renewal : hour, page);
                    Assert.DoesNotContain(offline ? hour : renewal, page);
                }
            }
        });
}
