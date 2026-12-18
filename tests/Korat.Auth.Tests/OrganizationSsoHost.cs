using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace Korat.Auth.Tests;

/// <summary>Only the identity provider is synthetic. Use the real remote handler, protected
/// state, nonce, intermediate cookie, canonical finish endpoint and session service in memory.</summary>
internal static class OrganizationSsoHost
{
    public const string Issuer = "https://issuer.example.test";
    internal const string ClientId = "test-browser";

    internal static WebApplicationBuilder CreateProviderBuilder(string environment = "Testing", PilotWebListener? listener = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        if (listener == null) builder.WebHost.UseTestServer();
        else
        {
            listener.Configure(builder);
            builder.Services.AddSingleton(listener);
        }
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Organizations:Enabled"] = "true", ["Sso:Issuer"] = Issuer,
            ["Organizations:LinkedAccountsIssuer"] = Issuer,
        });
        return builder;
    }

    internal static void UseSyntheticProvider(WebApplicationBuilder builder)
    {
        var idp = new TestIdentityProvider();
        builder.Services.AddSingleton(idp);
        builder.Services.Configure<OpenIdConnectOptions>(KoratSsoDefaults.Scheme, options =>
        {
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = Issuer,
                AuthorizationEndpoint = Issuer + "/authorize",
                TokenEndpoint = Issuer + "/token",
                SigningKeys = { idp.Key },
            };
            options.BackchannelHttpHandler = idp;
        });
    }

    public static WebApplicationBuilder CreateBuilder()
    {
        var builder = CreateProviderBuilder();
        var services = builder.Services;
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IOAuthStateProtector, OAuthStateProtector>();
        services.AddScoped<IPendingLinkService, PendingLinkService>();
        services.AddScoped<IUserProvisioningService, UserProvisioningService>();
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<IAuthResolver, BrowserResolver>();
        services.AddScoped<CanonicalSigninHandler>();
        services.AddScoped<OrganizationSsoProof>();

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.Cookie.Name = CanonicalSigninHandler.IntermediateSessionCookieName)
            .AddOpenIdConnect(KoratSsoDefaults.Scheme, options =>
            {
                options.Authority = Issuer;
                options.ClientId = ClientId;
                options.ClientSecret = "synthetic";
                options.CallbackPath = "/signin/korat/callback";
                options.ResponseType = "code";
                options.UsePkce = true;
                options.ClaimActions.MapJsonKey("email_verified", "email_verified");
                options.Events.OnTokenValidated = OrganizationSsoProof.OnTokenValidatedAsync;
            });
        UseSyntheticProvider(builder);
        return builder;
    }

    public static void Map(WebApplication app)
    {
        app.UseAuthentication();
        app.MapSigninInitiationEndpoints();
    }

    internal static HttpClient CreateClient(WebApplication app) =>
        app.Services.GetService<PilotWebListener>()?.CreateClient(app) ?? app.GetTestClient();

    public static Task<HttpClient> SignInAsync(WebApplication app, string subject) =>
        SignInAsync(app, subject, null);

    internal static string ProviderCallback(WebApplication app, string subject, Uri challenge, params Claim[] profileClaims)
    {
        var query = QueryHelpers.ParseQuery(challenge.Query);
        var code = app.Services.GetRequiredService<TestIdentityProvider>()
            .Issue(subject, query["nonce"].ToString(), profileClaims);
        return QueryHelpers.AddQueryString("/signin/korat/callback",
            new Dictionary<string, string?> { ["code"] = code, ["state"] = query["state"].ToString() });
    }

    internal static async Task<HttpClient> SignInAsync(WebApplication app, string subject, string? returnUrl,
        params Claim[] profileClaims)
    {
        var client = CreateClient(app);
        client.BaseAddress = new Uri("https://hub.example.test");
        var path = returnUrl is null ? "/signin/korat" : QueryHelpers.AddQueryString("/signin/korat", "returnUrl", returnUrl);
        using var challenge = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        client.DefaultRequestHeaders.Add("Cookie", Cookies(challenge));
        using var callback = await client.GetAsync(ProviderCallback(app, subject, challenge.Headers.Location!, profileClaims));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", Cookies(callback));
        using var finish = await client.GetAsync(callback.Headers.Location);
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
        Assert.True((returnUrl ?? "/app/") == finish.Headers.Location?.OriginalString, "Unexpected destination after work sign-in.");
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", Cookies(finish));
        var proof = finish.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value))
            .SingleOrDefault(cookie => cookie.Name == OrganizationSsoProof.CookieName);
        if (proof is not null)
        {
            Assert.True(proof.Secure && proof.HttpOnly);
            Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, proof.SameSite);
            Assert.Equal("/", proof.Path.Value);
            Assert.False(proof.Domain.HasValue);
            Assert.NotNull(proof.Expires);
        }
        return client;
    }

    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value))
            .Where(cookie => cookie.Value.HasValue && cookie.Value.Length > 0)
            .Select(cookie => $"{cookie.Name}={cookie.Value}"));

    private sealed class BrowserResolver(ISessionService sessions) : IAuthResolver
    {
        public async Task<ResolvedIdentity?> ResolveAsync(HttpContext ctx, CancellationToken ct) =>
            Guid.TryParse(ctx.Request.Cookies[CanonicalSigninHandler.SessionCookieName], out var id) &&
            await sessions.ValidateAndBumpAsync(id, ct) is { } session ? new(session.UserId) : null;
    }

    private sealed class TestIdentityProvider : HttpMessageHandler
    {
        internal readonly SymmetricSecurityKey Key = new(RandomNumberGenerator.GetBytes(64));
        private readonly ConcurrentDictionary<string, (string Subject, string Nonce, Claim[] ProfileClaims)> _codes = new();

        internal string Issue(string subject, string nonce, params Claim[] profileClaims)
        {
            var code = Guid.NewGuid().ToString("N");
            _codes[code] = (subject, nonce, profileClaims);
            return code;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(Issuer + "/token", request.RequestUri!.AbsoluteUri);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            Assert.True(_codes.TryRemove(form["code"].ToString(), out var grant));
            var handler = new JwtSecurityTokenHandler();
            var token = handler.CreateEncodedJwt(new SecurityTokenDescriptor
            {
                Issuer = Issuer, Audience = ClientId,
                Subject = new ClaimsIdentity([
                    new Claim("sub", grant.Subject), new Claim("nonce", grant.Nonce),
                    new Claim("email", grant.Subject + "@example.test"),
                    new Claim("email_verified", "true", ClaimValueTypes.Boolean),
                    .. grant.ProfileClaims,
                ]),
                SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = token, access_token = "test-only", token_type = "Bearer" }),
            };
        }
    }
}
