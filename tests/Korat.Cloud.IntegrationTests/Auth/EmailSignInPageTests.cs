using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Korat.Cloud.IntegrationTests.Auth;

/// <summary>
/// Somebody opens a console page while signed out and signs in with the emailed link. The link opens
/// that page in any browser, without naming it in the letter.
/// </summary>
public sealed class EmailSignInPageTests : IClassFixture<KoratIntegrationFixture>, IAsyncDisposable
{
    private readonly KoratIntegrationFixture _fixture;
    private readonly Mailbox _mailbox = new();
    private readonly WebApplicationFactory<Program> _hub;

    public EmailSignInPageTests(KoratIntegrationFixture fixture)
    {
        _fixture = fixture;
        // A hub of its own also has its own limit on requested links.
        _hub = fixture.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(_mailbox);
        }));
    }

    public async ValueTask DisposeAsync() => await _hub.DisposeAsync();

    [Fact]
    public async Task TheLinkOpensThePageInAnotherBrowser()
    {
        var email = NewAddress();
        await RequestLinkAsync(email, "/app/approve/r1");
        // Anybody can ask for a link to this address. A later request sends no letter, so it must
        // not change where the letter already sent leads.
        await RequestLinkAsync(email, "/app/grants");

        var link = Assert.Single(_mailbox.Links);
        Assert.Equal(["token"], System.Web.HttpUtility.ParseQueryString(link.Query).AllKeys);

        using var anotherBrowser = NewBrowser();
        using var response = await anotherBrowser.GetAsync(link.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/app/approve/r1", response.Headers.Location?.OriginalString);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));

        // The first letter has been used, so the next request sends another one, with its own page.
        await RequestLinkAsync(email, "/app/grants");
        Assert.Equal(2, _mailbox.Links.Count);
        using var next = await anotherBrowser.GetAsync(_mailbox.Links.Last().PathAndQuery);
        Assert.Equal("/app/grants", next.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://evil.example/app/")]
    [InlineData("/connect/authorize?client_id=somebody-elses-app")]
    public async Task AnyOtherAddressLeadsToTheOverview(string? page)
    {
        await RequestLinkAsync(NewAddress(), page);

        using var browser = NewBrowser();
        using var response = await browser.GetAsync(Assert.Single(_mailbox.Links).PathAndQuery);
        Assert.Equal("/app/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ThePageSurvivesTheStepThatLinksTwoAccounts()
    {
        var email = NewAddress();
        await _fixture.SeedUserAsync(email, "Signed up another way");
        await RequestLinkAsync(email, "/app/approve/r1");

        using var browser = NewBrowser();
        using var response = await browser.GetAsync(Assert.Single(_mailbox.Links).PathAndQuery);
        Assert.Equal("/app/signin/link-confirm", response.Headers.Location?.OriginalString);
        Assert.Equal("/app/approve/r1", await PageAfterLinkingAsync(PendingCookie(response.Headers.GetValues("Set-Cookie"))));
    }

    [Fact]
    public async Task RefusingThatStepLinksNothing_AndTheNextLetterOpensItsOwnPage()
    {
        var email = NewAddress();
        await _fixture.SeedUserAsync(email, "Signed up another way");
        await RequestLinkAsync(email, "/app/approve/r1");
        using var browser = NewBrowser();
        using var first = await browser.GetAsync(Assert.Single(_mailbox.Links).PathAndQuery);

        _fixture.AttachAntiforgeryTokens(browser, _hub);
        using var refused = await browser.PostAsync("/api/auth/pending-link/cancel", null);
        Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        Assert.Equal("", PendingCookie(refused.Headers.GetValues("Set-Cookie")));
        Assert.DoesNotContain(first.Headers.GetValues("Set-Cookie").Concat(refused.Headers.GetValues("Set-Cookie")),
            c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));

        // The accounts are still separate, so the next letter leads to the same question.
        await RequestLinkAsync(email, "/app/grants");
        using var second = await browser.GetAsync(_mailbox.Links.Last().PathAndQuery);
        Assert.Equal("/app/signin/link-confirm", second.Headers.Location?.OriginalString);
        Assert.Equal("/app/grants", await PageAfterLinkingAsync(PendingCookie(second.Headers.GetValues("Set-Cookie"))));
    }

    [Theory]
    [InlineData("/app/approve/r1", "/app/approve/r1")]
    [InlineData("/connect/authorize?client_id=app", "/connect/authorize?client_id=app")]
    [InlineData("https://evil.example/app/", "/app/")]
    public async Task AProviderSignInKeepsThePageThroughThatStepToo(string page, string expected)
    {
        Assert.Equal(expected, await PageAfterLinkingAsync(await ProviderSignInAsync(page)));
    }

    [Fact]
    public async Task APageTooLongForTheCookieIsDroppedAndTheStepStillWorks()
    {
        var cookie = await ProviderSignInAsync("/connect/authorize?" + new string('&', 2000));

        // Browsers refuse a cookie over 4096 bytes together with its name and attributes.
        Assert.InRange(cookie.Length, 1, 3900);
        Assert.Equal("/app/", await PageAfterLinkingAsync(cookie));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static string NewAddress() => $"page-{Guid.NewGuid():N}@example.com";

    private HttpClient NewBrowser() => _hub.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false,
    });

    private async Task RequestLinkAsync(string email, string? returnUrl)
    {
        using var browser = NewBrowser();
        _fixture.AttachAntiforgeryTokens(browser, _hub);
        using var response = await browser.PostAsJsonAsync("/signin/magic-link", new { email, returnUrl });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>A GitHub sign-in with the address of an existing account. Returns the cookie of the linking step.</summary>
    private async Task<string> ProviderSignInAsync(string returnUrl)
    {
        var email = NewAddress();
        await _fixture.SeedUserAsync(email, "Signed up another way");
        using var scope = _hub.Services.CreateScope();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        await scope.ServiceProvider.GetRequiredService<CanonicalSigninHandler>().CompleteAsync(ctx,
            new CanonicalSigninRequest(LoginProvider.GitHub, $"gh-{Guid.NewGuid():N}", email, true, "Somebody", returnUrl), default);
        return PendingCookie(ctx.Response.Headers.SetCookie!);
    }

    private static string PendingCookie(IEnumerable<string?> setCookies) =>
        Microsoft.Net.Http.Headers.SetCookieHeaderValue.ParseList(setCookies.OfType<string>().ToList())
            .Single(c => c.Name == CanonicalSigninHandler.PendingLinkCookieName).Value.Value!;

    /// <summary>What the console reads before it asks to link the accounts.</summary>
    private async Task<string?> PageAfterLinkingAsync(string cookie)
    {
        using var browser = NewBrowser();
        browser.DefaultRequestHeaders.Add("Cookie", $"{CanonicalSigninHandler.PendingLinkCookieName}={cookie}");
        var pending = await browser.GetFromJsonAsync<JsonElement>("/api/auth/pending-link");
        return pending.TryGetProperty("returnUrl", out var page) ? page.GetString() : null;
    }

    private sealed class Mailbox : IEmailSender
    {
        public ConcurrentQueue<Uri> Links { get; } = new();

        public Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
        {
            Links.Enqueue(consumeUrl);
            return Task.CompletedTask;
        }
    }
}
