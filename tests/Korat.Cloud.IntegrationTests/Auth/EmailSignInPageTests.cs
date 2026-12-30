using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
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
        await RequestLinkAsync(email, "/app/approve/r1?filter=mine#pending");
        // Anybody can ask for a link to this address. A later request sends no letter, so it must
        // not change where the letter already sent leads.
        await RequestLinkAsync(email, "/app/grants");

        var link = Assert.Single(_mailbox.Links);
        Assert.Equal("token", Assert.Single(System.Web.HttpUtility.ParseQueryString(link.Query).AllKeys));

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
        Assert.Equal("/app/approve/r1", await ConfirmAndReadPageAsync(PendingCookies(response.Headers.GetValues("Set-Cookie"))));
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
        using var cleared = await browser.GetAsync("/api/auth/pending-link");
        Assert.Equal(HttpStatusCode.NotFound, cleared.StatusCode);
        Assert.DoesNotContain(first.Headers.GetValues("Set-Cookie").Concat(refused.Headers.GetValues("Set-Cookie")),
            c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));

        // The accounts are still separate, so the next letter leads to the same question.
        await RequestLinkAsync(email, "/app/grants");
        using var second = await browser.GetAsync(_mailbox.Links.Last().PathAndQuery);
        Assert.Equal("/app/signin/link-confirm", second.Headers.Location?.OriginalString);
        Assert.Equal("/app/grants", await ConfirmAndReadPageAsync(PendingCookies(second.Headers.GetValues("Set-Cookie"))));
    }

    [Theory]
    [InlineData(LoginProvider.GitHub, "/app/approve/r1", "/app/approve/r1")]
    [InlineData(LoginProvider.Google, "/app/approve/r1", "/app/approve/r1")]
    [InlineData(LoginProvider.GitHub, "/connect/authorize?client_id=app", "/connect/authorize?client_id=app")]
    [InlineData(LoginProvider.Google, "/connect/authorize?client_id=app", "/connect/authorize?client_id=app")]
    [InlineData(LoginProvider.GitHub, "https://evil.example/app/", "/app/")]
    public async Task AProviderSignInKeepsThePageThroughThatStepToo(LoginProvider provider, string page, string expected)
    {
        Assert.Equal(expected, await ConfirmAndReadPageAsync(await ProviderSignInAsync(provider, page)));
    }

    [Fact]
    public async Task APageTooLongForTheCookieIsDroppedAndTheStepStillWorks()
    {
        var cookie = await ProviderSignInAsync(LoginProvider.GitHub, "/connect/authorize?" + new string('&', 2000));

        // Browsers refuse a cookie over 4096 bytes together with its name and attributes.
        Assert.Equal(2, cookie.Count);
        Assert.All(cookie.GetAllCookies().Cast<Cookie>(), c => Assert.InRange(c.Value.Length, 1, 3900));
        Assert.Equal("/app/", await ConfirmAndReadPageAsync(cookie));
    }

    [Theory]
    [InlineData("confirm", false)]
    [InlineData("cancel", false)]
    [InlineData("confirm", true)]
    [InlineData("cancel", true)]
    public async Task ADecisionInAnOlderTabLeavesTheNewerPageAlone(string decision, bool beforeUpgrade)
    {
        using var first = NewBrowser();
        var original = beforeUpgrade ? await PreUpgradeQuestionAsync()
            : await ProviderSignInAsync(LoginProvider.GitHub, "/app/grants");
        first.DefaultRequestHeaders.Add("Cookie", original.GetCookieHeader(Origin));
        var shown = await first.GetFromJsonAsync<JsonElement>("/api/auth/pending-link");
        Assert.Equal("/app/grants", shown.GetProperty("returnUrl").GetString());
        Assert.True(Guid.TryParseExact(shown.GetProperty("promptId").GetString(), "N", out _));

        // The other tab started a different ordinary sign-in before the first tab answered.
        var current = await ProviderSignInAsync(LoginProvider.Google, "/app/servers", original);
        using var browser = NewBrowser();
        browser.DefaultRequestHeaders.Add("Cookie", current.GetCookieHeader(Origin));
        var replacement = await browser.GetFromJsonAsync<JsonElement>("/api/auth/pending-link");
        Assert.NotEqual(shown.GetProperty("promptId").GetString(), replacement.GetProperty("promptId").GetString());
        _fixture.AttachAntiforgeryTokens(browser, _hub);
        browser.DefaultRequestHeaders.Add("X-Korat-Link-Prompt", shown.GetProperty("promptId").GetString());
        using var stale = await browser.PostAsync($"/api/auth/pending-link/{decision}", null);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal("replaced", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        if (stale.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            Assert.DoesNotContain(cookies, c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal)
                || c.StartsWith(CanonicalSigninHandler.PendingLinkCookieName, StringComparison.Ordinal));
            PendingCookies(cookies, current);
        }
        using var scope = _hub.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        var firstAddress = shown.GetProperty("email").GetString();
        var nextAddress = replacement.GetProperty("email").GetString();
        var links = db.ExternalLogins.Where(x => x.EmailAtLink == firstAddress || x.EmailAtLink == nextAddress);
        Assert.False(await links.AnyAsync());
        Assert.Equal("/app/servers", await ConfirmAndReadPageAsync(current));
        Assert.Equal(nextAddress, (await links.SingleAsync()).EmailAtLink);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("cancel")]
    public async Task OlderConsoleCanStillAnswerWithoutSendingAnIdentifier(string decision)
    {
        var jar = await ProviderSignInAsync(LoginProvider.Google, "/app/grants");
        using var browser = NewBrowser();
        browser.DefaultRequestHeaders.Add("Cookie", jar.GetCookieHeader(Origin));
        using var question = await browser.GetAsync("/api/auth/pending-link");
        Assert.True(question.Headers.CacheControl?.NoStore);
        var shown = await question.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("/app/grants", shown.GetProperty("returnUrl").GetString());
        _fixture.AttachAntiforgeryTokens(browser, _hub);
        using var answer = await browser.PostAsync($"/api/auth/pending-link/{decision}", null);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        var cookies = answer.Headers.GetValues("Set-Cookie");
        Assert.Equal(decision == "confirm", cookies.Any(c =>
            c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal)));
        PendingCookies(cookies, jar);
        using var next = NewBrowser();
        next.DefaultRequestHeaders.Add("Cookie", jar.GetCookieHeader(Origin));
        using var cleared = await next.GetAsync("/api/auth/pending-link");
        Assert.Equal(HttpStatusCode.NotFound, cleared.StatusCode);
    }

    [Theory]
    [InlineData("confirm", false)]
    [InlineData("cancel", false)]
    [InlineData("confirm", true)]
    [InlineData("cancel", true)]
    public async Task ALateDecisionResponseKeepsTheNewerPage(string decision, bool beforeUpgrade)
    {
        var jar = beforeUpgrade ? await PreUpgradeQuestionAsync()
            : await ProviderSignInAsync(LoginProvider.GitHub, "/app/grants");
        using var first = NewBrowser();
        first.DefaultRequestHeaders.Add("Cookie", jar.GetCookieHeader(Origin));
        var shown = await first.GetFromJsonAsync<JsonElement>("/api/auth/pending-link");
        first.DefaultRequestHeaders.Add("X-Korat-Link-Prompt", shown.GetProperty("promptId").GetString());
        _fixture.AttachAntiforgeryTokens(first, _hub);
        using var response = await first.PostAsync($"/api/auth/pending-link/{decision}", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // Apply the response to the shared browser only after the next prompt arrived.
        await ProviderSignInAsync(LoginProvider.Google, "/app/servers", jar);
        PendingCookies(response.Headers.GetValues("Set-Cookie"), jar);
        Assert.Equal("/app/servers", await ConfirmAndReadPageAsync(jar));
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

    // The old server stored only the protected question, without an identifier.
    private async Task<CookieContainer> PreUpgradeQuestionAsync()
    {
        var email = NewAddress();
        var user = await _fixture.SeedUserAsync(email, "Signed up another way");
        using var scope = _hub.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IPendingLinkService>();
        var value = service.Issue(new PendingLink(user.UserId, LoginProvider.GitHub, $"subject-{Guid.NewGuid():N}",
            email, "Somebody", DateTimeOffset.UtcNow.AddMinutes(10)) { ReturnUrl = "/app/grants" });
        return PendingCookies([$"{CanonicalSigninHandler.PendingLinkCookieName}={value}; Path=/; Secure; HttpOnly"]);
    }

    /// <summary>A provider sign-in with the address of an existing account. Returns the cookies of the linking step.</summary>
    private async Task<CookieContainer> ProviderSignInAsync(LoginProvider provider, string returnUrl, CookieContainer? jar = null)
    {
        var email = NewAddress();
        await _fixture.SeedUserAsync(email, "Signed up another way");
        using var scope = _hub.Services.CreateScope();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (jar is not null) ctx.Request.Headers.Cookie = jar.GetCookieHeader(Origin);
        await scope.ServiceProvider.GetRequiredService<CanonicalSigninHandler>().CompleteAsync(ctx,
            new CanonicalSigninRequest(provider, $"subject-{Guid.NewGuid():N}", email, true, "Somebody", returnUrl), default);
        return PendingCookies(ctx.Response.Headers.SetCookie!, jar);
    }

    private static readonly Uri Origin = new("https://localhost");

    private static CookieContainer PendingCookies(IEnumerable<string?> setCookies, CookieContainer? jar = null)
    {
        jar ??= new CookieContainer();
        foreach (var header in setCookies.OfType<string>()) jar.SetCookies(Origin, header);
        return jar;
    }

    /// <summary>The console reads the destination, then explicitly confirms the link.</summary>
    private async Task<string?> ConfirmAndReadPageAsync(CookieContainer cookie)
    {
        using var browser = NewBrowser();
        browser.DefaultRequestHeaders.Add("Cookie", cookie.GetCookieHeader(Origin));
        var pending = await browser.GetFromJsonAsync<JsonElement>("/api/auth/pending-link");
        Assert.False(pending.TryGetProperty("workReturnUrl", out _));
        var promptId = pending.GetProperty("promptId").GetString();
        Assert.True(Guid.TryParseExact(promptId, "N", out _));
        browser.DefaultRequestHeaders.Add("X-Korat-Link-Prompt", promptId);
        _fixture.AttachAntiforgeryTokens(browser, _hub);
        using var confirmed = await browser.PostAsync("/api/auth/pending-link/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        Assert.Contains(confirmed.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));
        return pending.GetProperty("returnUrl").GetString();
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
