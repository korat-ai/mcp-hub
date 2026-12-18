using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;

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
            using var browser = OrganizationSsoHost.CreateClient(app);
            browser.BaseAddress = new Uri(ConsentOrigin);
            var original = ConsentUrl();
            using var first = await browser.GetAsync(original);
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
            var page = new Uri(browser.BaseAddress, first.Headers.Location!);
            Assert.Equal(ConsentOrigin + "/app/signin", page.GetLeftPart(UriPartial.Path));
            string? target = Assert.Single(QueryHelpers.ParseQuery(page.Query)["returnUrl"]);
            Assert.True(target == original);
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
}
