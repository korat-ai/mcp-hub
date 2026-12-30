using System.Net;
using Korat.Cloud.Web.Auth;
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

    private PendingLink Open(string? path, Guid prompt, LoginProvider provider = LoginProvider.GitHub)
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

    private PendingLink OpenBeforeUpgrade()
    {
        var original = new PendingLink(new UserId(Guid.NewGuid()), LoginProvider.GitHub, "example",
            "user@example.test", null, DateTimeOffset.UtcNow.AddMinutes(10)) { ReturnUrl = "/app/" };
        // A pre-upgrade browser has just the original cookie, with no prompt field in the payload.
        _jar.SetCookies(Origin, $"{CanonicalSigninHandler.PendingLinkCookieName}={_links.Issue(original)}; Path=/; Secure; HttpOnly");
        return original;
    }

    [Fact]
    public void AnExistingOrdinaryPromptStillOpensAndCanBeDismissed()
    {
        var original = OpenBeforeUpgrade();
        var ctx = Request();
        var pending = PendingLinkCookies.Read(ctx, _links);
        Assert.Equal(original, pending);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(ctx, pending));
        PendingLinkCookies.Clear(ctx, pending);
        Receive(ctx);
        Assert.Null(PendingLinkCookies.Read(Request(), _links));
    }

    [Fact]
    public void UpgradedConsoleIdentifiesThePreUpgradeQuestionAcrossRequests()
    {
        var original = OpenBeforeUpgrade();
        var first = Request();
        var displayed = PendingLinkCookies.DisplayId(first, original);
        Assert.True(Guid.TryParseExact(displayed, "N", out _));
        var next = Request();
        next.Request.Headers["X-Korat-Link-Prompt"] = displayed;
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(next, PendingLinkCookies.Read(next, _links)));

        var other = OpenBeforeUpgrade();
        var changed = Request();
        changed.Request.Headers["X-Korat-Link-Prompt"] = displayed;
        Assert.NotEqual(displayed, PendingLinkCookies.DisplayId(changed, other));
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(changed, PendingLinkCookies.Read(changed, _links)));

        Open("/app/grants", Guid.NewGuid());
        var current = Request();
        current.Request.Headers["X-Korat-Link-Prompt"] = displayed;
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(current, PendingLinkCookies.Read(current, _links)));
    }

    [Fact]
    public void ADelayedResponseFromBeforeTheUpgradeCannotClearANewQuestion()
    {
        var original = OpenBeforeUpgrade();
        var decision = Request();
        PendingLinkCookies.Clear(decision, original);
        var second = Open("/app/servers", Guid.NewGuid(), LoginProvider.Google);
        Assert.Equal(second, PendingLinkCookies.Read(Request(), _links));
        Receive(decision);
        Assert.Equal(second, PendingLinkCookies.Read(Request(), _links));
    }

    [Fact]
    public void AQuestionWithTheOriginalPointerNameSurvivesAnUpgrade()
    {
        var id = Guid.NewGuid();
        var link = new PendingLink(new UserId(Guid.NewGuid()), LoginProvider.Google, "example",
            "user@example.test", null, DateTimeOffset.UtcNow.AddMinutes(10)) { ReturnUrl = "/app/", PromptId = id };
        const string name = CanonicalSigninHandler.PendingLinkCookieName;
        _jar.SetCookies(Origin, $"{name}={id:N}; Path=/; Secure; HttpOnly");
        _jar.SetCookies(Origin, $"{name}_{id:N}={_links.Issue(link)}; Path=/; Secure; HttpOnly");
        Assert.Equal(link, PendingLinkCookies.Read(Request(), _links));
        var next = Open("/app/servers", Guid.NewGuid());
        Assert.Equal(2, _jar.Count);
        Assert.Equal(next, PendingLinkCookies.Read(Request(), _links));
    }

    [Fact]
    public void AnOrdinaryAnswerDoesNotCarryOverToAnApplicationQuestion()
    {
        var first = Open("/app/grants", Guid.NewGuid());
        var application = first with
        {
            Provider = LoginProvider.KoratSso,
            ReturnUrl = null,
            PromptId = null,
            WorkAppAttempt = Guid.NewGuid(),
        };
        var next = Request();
        PendingLinkCookies.Issue(next, application, _links.Issue(application));
        Receive(next);
        Assert.Null(PendingLinkCookies.Read(Request(), _links));
        var appRequest = Request();
        appRequest.Request.Headers["X-Korat-Link-Attempt"] = application.WorkAppAttempt.Value.ToString("N");
        var shown = PendingLinkCookies.Read(appRequest, _links);
        Assert.Equal(application, shown);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(appRequest, shown));
        appRequest.Request.Headers["X-Korat-Link-Prompt"] = first.PromptId!.Value.ToString("N");
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(appRequest, shown));

        var last = Open("/app/servers", Guid.NewGuid());
        var previous = Request();
        previous.Request.Headers["X-Korat-Link-Attempt"] = application.WorkAppAttempt.Value.ToString("N");
        Assert.Null(PendingLinkCookies.Read(previous, _links));
        Assert.Equal(last, PendingLinkCookies.Read(Request(), _links));
    }

    [Fact]
    public void ConsecutiveQuestionsForTheSamePageHaveIndependentAnswers()
    {
        var first = Open("/app/grants", Guid.NewGuid());
        var second = Open("/app/grants", Guid.NewGuid());
        var ctx = Request();
        var current = PendingLinkCookies.Read(ctx, _links);
        Assert.Equal(second, current);
        Assert.Equal(2, _jar.Count);
        Assert.True(PendingLinkCookies.MatchesDisplayedPrompt(ctx, current)); // older console
        ctx.Request.Headers["X-Korat-Link-Prompt"] = first.PromptId!.Value.ToString("N");
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(ctx, current));
        ctx.Request.Headers.Append("X-Korat-Link-Prompt", second.PromptId!.Value.ToString("N"));
        Assert.False(PendingLinkCookies.MatchesDisplayedPrompt(ctx, current));
    }
}
