using System.Net;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace Korat.Auth.Tests;

public sealed class PendingLinkBrowserTests
{
    private static readonly Uri Origin = new("https://localhost");
    private readonly CookieContainer _jar = new();
    private readonly PendingLinkService _links = new(new EphemeralDataProtectionProvider(), TimeProvider.System);

    private DefaultHttpContext Request()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = _jar.GetCookieHeader(Origin);
        return ctx;
    }

    private void Receive(HttpContext ctx)
    {
        foreach (var cookie in ctx.Response.Headers.SetCookie)
            _jar.SetCookies(Origin, cookie!);
    }

    private PendingLink Open(string? path, Guid? prompt, LoginProvider provider = LoginProvider.GitHub)
    {
        var link = new PendingLink(new UserId(Guid.NewGuid()), provider, "example",
            "user@example.test", null, DateTimeOffset.UtcNow.AddMinutes(10)) { PromptId = prompt, ReturnUrl = path };
        var ctx = Request();
        PendingLinkCookies.Issue(ctx, link, _links.Issue(link));
        Receive(ctx);
        return link;
    }

    [Theory]
    [InlineData(LoginProvider.GitHub)]
    [InlineData(LoginProvider.KoratSso)]
    public void OpeningAnotherPageBeforeOrAfterADecisionKeepsItsOwnPrompt(LoginProvider provider)
    {
        var first = Open(provider == LoginProvider.KoratSso ? null : "/app/grants", Guid.NewGuid(), provider);
        var decision = Request();
        decision.Request.Headers["X-Korat-Link-Prompt"] = first.PromptId!.Value.ToString("N");
        var shown = PendingLinkCookies.Read(decision, _links);
        Assert.Equal(first, shown);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(decision, shown));
        PendingLinkCookies.Clear(decision, shown);

        var second = Open("/app/servers", Guid.NewGuid(), LoginProvider.MagicLink);
        var olderTab = Request();
        olderTab.Request.Headers["X-Korat-Link-Prompt"] = first.PromptId.Value.ToString("N");
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(olderTab, PendingLinkCookies.Read(olderTab, _links)));

        Receive(decision);
        var current = Request();
        current.Request.Headers["X-Korat-Link-Prompt"] = second.PromptId!.Value.ToString("N");
        var pending = PendingLinkCookies.Read(current, _links);
        Assert.Equal(second, pending);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(current, pending));
        PendingLinkCookies.Clear(current, pending);
        Receive(current);
        Assert.Null(PendingLinkCookies.Read(Request(), _links));
    }

    [Fact]
    public void AnExistingOrdinaryPromptStillOpensAndCanBeDismissed()
    {
        var original = Open("/app/", null);
        var ctx = Request();
        var pending = PendingLinkCookies.Read(ctx, _links);
        Assert.Equal(original, pending);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(ctx, pending));
        PendingLinkCookies.Clear(ctx, pending);
        Receive(ctx);
        Assert.Null(PendingLinkCookies.Read(Request(), _links));
    }
}
