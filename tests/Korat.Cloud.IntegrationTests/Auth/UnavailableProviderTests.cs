using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Korat.Cloud.IntegrationTests.Auth;

public sealed class UnavailableProviderTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    [Theory]
    [InlineData("github")]
    [InlineData("google")]
    [InlineData("korat")]
    public async Task ProviderWithoutCredentials_LeadsBackToSignIn(string provider)
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync($"/signin/{provider}?returnUrl=/app/grants");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/app/signin?error=provider_unavailable", response.Headers.Location?.OriginalString);
    }
}
