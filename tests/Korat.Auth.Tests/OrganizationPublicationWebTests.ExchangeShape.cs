using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public async Task ExchangeShapeKeepsTheOriginalDecisionOnANarrowerRefresh()
    {
        // Observe the real principal. No altered copy re-enters the endpoint.
        var observed = new List<bool>();
        await WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, "employee");
            using var browser = ConsentBrowser(first, employee);
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            var initial = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline: true);
            var approval = await ApproveConfirmationAsync(first, owner, employee, browser, initial.Url);
            var code = await ConfirmRenewalAsync(browser, approval);
            var firstResult = await ExchangeRenewalCodeAsync(b, code);
            AssertRenewalSuccess(firstResult, offline: true);
            var secondResult = await RotateRenewalAsync(a, firstResult.Refresh!, narrow: true);
            AssertRenewalSuccess(secondResult, offline: true);
            Assert.Equal([false, true], observed);
        }, options => options.AddEventHandler<HandleTokenRequestContext>(h => h
            .SetOrder(MemberTokenExchange.CaptureDescriptor.Order - 10)
            .UseInlineHandler(ctx =>
            {
                var principal = ctx.Principal!;
                var issuer = ctx.Options.Issuer!;
                var request = ctx.Request;
                var input = Assert.IsType<ExchangeInput>(ExchangeInput.Parse(principal, issuer, request));
                observed.Add(input.Refresh);
                Assert.NotNull(input.ActivationId);
                Assert.True(input.OfflineAccess);
                Assert.Equal(!input.Refresh, input.AccessOffline);
                Assert.Equal(nameof(ExchangeInput), input.ToString());

                var claims = principal.Claims.ToArray();
                for (var i = 0; i < claims.Length; ++i)
                {
                    var duplicate = new ClaimsIdentity(claims.Append(claims[i]), "test");
                    Assert.Null(ExchangeInput.Parse(new ClaimsPrincipal(duplicate), issuer, request));
                    // Removing offline from a code could still describe online
                    // approval. The store checks the exact grant separately.
                    if (!input.Refresh && claims[i].Type == Claims.Private.Scope &&
                        claims[i].Value == Scopes.OfflineAccess) continue;
                    var missing = new ClaimsIdentity(claims.Where((_, j) => j != i), "test");
                    Assert.Null(ExchangeInput.Parse(new ClaimsPrincipal(missing), issuer, request));
                }

                var copy = new OpenIddictRequest(request.GetParameters());
                copy[Parameters.Resource] = input.Resource;
                Assert.True(input == ExchangeInput.Parse(principal, issuer, copy));
                copy[Parameters.Resource] = input.Resource + "/other";
                Assert.Null(ExchangeInput.Parse(principal, issuer, copy));
                copy[Parameters.Resource] = new Microsoft.Extensions.Primitives.StringValues([input.Resource, input.Resource]);
                Assert.Null(ExchangeInput.Parse(principal, issuer, copy));
                Assert.Null(ExchangeInput.Parse(principal, new Uri("https://other.example/"), request));
                return ValueTask.CompletedTask;
            })));
    }
}
