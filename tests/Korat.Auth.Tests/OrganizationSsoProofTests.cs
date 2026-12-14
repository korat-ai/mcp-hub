using System.Net;
using System.Security.Claims;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Korat.Auth.Tests;

public sealed class OrganizationSsoProofTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = OrganizationSsoHost.CreateBuilder();
        var name = Guid.NewGuid().ToString();
        builder.Services.AddDbContextFactory<KoratDbContext>(options => options.UseInMemoryDatabase(name));
        configure?.Invoke(builder);
        var app = builder.Build();
        OrganizationSsoHost.Map(app);
        app.MapGet("/proof", async (HttpContext ctx, OrganizationSsoProof proof, CancellationToken ct) =>
            await proof.ResolveAsync(ctx, ct) is { } caller
                ? Results.Text(caller.Identity.Subject)
                : Results.Unauthorized());
        await app.StartAsync();
        return app;
    }

    private static string Cookie(HttpClient client, string name) =>
        client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ")
            .Single(c => c.StartsWith(name + "=", StringComparison.Ordinal));

    private static void ReplaceCookies(HttpClient client, params string[] cookies)
    {
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", cookies));
    }

    private static async Task DeniedAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/proof");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RealOidcHandlerAndCanonicalFinishIssueBrowserProof()
    {
        await using var app = await StartAsync();
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        Assert.Equal("alice", await client.GetStringAsync("/proof"));
        Assert.Equal("alice", await client.GetStringAsync("/proof"));
        app.Configuration["Sso:Issuer"] = OrganizationSsoHost.Issuer + "/";
        await DeniedAsync(client);
    }

    [Fact]
    public async Task PersonalSigninStillWorksWithoutOrganizationServices()
    {
        var builder = OrganizationSsoHost.CreateBuilder();
        builder.Configuration["Organizations:Enabled"] = null;
        builder.Services.RemoveAll<OrganizationSsoProof>();
        var name = Guid.NewGuid().ToString();
        builder.Services.AddDbContextFactory<KoratDbContext>(options => options.UseInMemoryDatabase(name));
        await using var app = builder.Build();
        OrganizationSsoHost.Map(app);
        await app.StartAsync();
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        Assert.NotEmpty(Cookie(client, CanonicalSigninHandler.SessionCookieName));
        Assert.DoesNotContain(OrganizationSsoProof.CookieName, client.DefaultRequestHeaders.GetValues("Cookie").Single());
    }

    [Theory]
    [InlineData("wrong-issuer")]
    [InlineData("missing-issuer-pin")]
    [InlineData("changed-issuer-pin")]
    [InlineData("wrong-remote-scheme")]
    [InlineData("no-token-validation-stamp")]
    [InlineData("wrong-subject")]
    [InlineData("different-finish-state")]
    [InlineData("feature-off")]
    public async Task EvenASuccessfulPersonalSessionCannotSubstituteForTrustedSso(string scenario)
    {
        await using var app = await StartAsync(builder =>
        {
            if (scenario == "missing-issuer-pin") builder.Configuration["Organizations:LinkedAccountsIssuer"] = null;
            if (scenario == "changed-issuer-pin") builder.Configuration["Organizations:LinkedAccountsIssuer"] = "https://other.invalid";
            if (scenario == "feature-off") builder.Configuration["Organizations:Enabled"] = null;
            if (scenario == "wrong-issuer") builder.Configuration["Sso:Issuer"] = OrganizationSsoHost.Issuer + "/";
            builder.Services.PostConfigure<OpenIdConnectOptions>(KoratSsoDefaults.Scheme, options =>
            {
                if (scenario == "no-token-validation-stamp")
                    options.Events.OnTokenValidated = _ => Task.CompletedTask;
                options.Events.OnTicketReceived = ctx =>
                {
                    if (scenario == "wrong-remote-scheme") ctx.Properties!.Items[".AuthScheme"] = "Google";
                    if (scenario == "different-finish-state") ctx.ReturnUri += "&extra=1";
                    if (scenario == "wrong-subject")
                    {
                        var identity = (ClaimsIdentity)ctx.Principal!.Identity!;
                        identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier)!);
                        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "bob"));
                    }
                    return Task.CompletedTask;
                };
            });
        });
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        Assert.NotEmpty(Cookie(client, CanonicalSigninHandler.SessionCookieName));
        Assert.DoesNotContain(OrganizationSsoProof.CookieName, client.DefaultRequestHeaders.GetValues("Cookie").Single());
        await DeniedAsync(client);
    }

    [Fact]
    public async Task ProofLifetimeStartsAtValidationAndDoesNotSlideWithSession()
    {
        var clock = new Clock();
        await using var app = await StartAsync(builder =>
        {
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.PostConfigure<OpenIdConnectOptions>(KoratSsoDefaults.Scheme, options =>
                options.Events.OnTicketReceived = _ =>
                {
                    clock.Now += TimeSpan.FromMinutes(2);
                    return Task.CompletedTask;
                });
        });
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        clock.Now += TimeSpan.FromMinutes(7);
        Assert.Equal("alice", await client.GetStringAsync("/proof"));
        clock.Now += TimeSpan.FromMinutes(1);
        await DeniedAsync(client);
    }

    [Theory]
    [InlineData("alice")]
    [InlineData("bob")]
    public async Task ProofCannotBeReplayedWithAnotherLiveSession(string otherSubject)
    {
        await using var app = await StartAsync();
        using var alice = await OrganizationSsoHost.SignInAsync(app, "alice");
        using var other = await OrganizationSsoHost.SignInAsync(app, otherSubject);
        Assert.Equal("alice", await alice.GetStringAsync("/proof"));
        Assert.Equal(otherSubject, await other.GetStringAsync("/proof"));
        ReplaceCookies(other, Cookie(other, CanonicalSigninHandler.SessionCookieName),
            Cookie(alice, OrganizationSsoProof.CookieName));
        await DeniedAsync(other);
    }

    [Fact]
    public async Task MissingOrDamagedCookieAndBearerNeverSuffice()
    {
        await using var app = await StartAsync();
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        var session = Cookie(client, CanonicalSigninHandler.SessionCookieName);
        var proof = Cookie(client, OrganizationSsoProof.CookieName);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-cli");
        ReplaceCookies(client, session);
        await DeniedAsync(client);
        ReplaceCookies(client, proof);
        await DeniedAsync(client);
        ReplaceCookies(client, session, proof[..^12] + "broken");
        await DeniedAsync(client);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("suspend")]
    [InlineData("relink")]
    [InlineData("change-subject")]
    [InlineData("change-provider")]
    [InlineData("change-account")]
    [InlineData("change-session-owner")]
    public async Task LiveSessionAndOriginalActiveAccountLinkAreRequired(string change)
    {
        await using var app = await StartAsync();
        using var client = await OrganizationSsoHost.SignInAsync(app, "alice");
        Assert.Equal("alice", await client.GetStringAsync("/proof"));
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        var link = await db.ExternalLogins.SingleAsync();
        switch (change)
        {
            case "revoke":
                var sessions = scope.ServiceProvider.GetRequiredService<ISessionService>();
                await sessions.RevokeAsync((await db.AuthSessions.SingleAsync()).Id, default);
                break;
            case "suspend":
                var user = await db.Users.SingleAsync();
                db.Entry(user).CurrentValues.SetValues(user with { Status = UserStatus.Suspended });
                break;
            case "relink":
                db.Remove(link);
                await db.SaveChangesAsync();
                db.Add(link with { Id = Guid.NewGuid() });
                break;
            case "change-subject":
                db.Entry(link).CurrentValues.SetValues(link with { ProviderUserId = "bob" });
                break;
            case "change-provider":
                db.Entry(link).CurrentValues.SetValues(link with { Provider = LoginProvider.Google });
                break;
            case "change-session-owner":
            case "change-account":
            {
                using var bob = await OrganizationSsoHost.SignInAsync(app, "bob");
                var other = await db.Users.SingleAsync(u => u.Id != link.UserId);
                if (change == "change-account")
                    db.Entry(link).CurrentValues.SetValues(link with { UserId = other.Id });
                else
                {
                    var login = await db.AuthSessions.SingleAsync(s => s.UserId == link.UserId);
                    db.Entry(login).CurrentValues.SetValues(login with { UserId = other.Id });
                }
                break;
            }
        }
        await db.SaveChangesAsync();
        await DeniedAsync(client);
    }
}
