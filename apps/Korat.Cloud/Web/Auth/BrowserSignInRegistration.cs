using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Korat.Cloud.Web.Auth;

internal static class BrowserSignInRegistration
{
    // Capture whether the handler was actually installed. Late configuration
    // changes must never expose sharing in the absence of the SSO handler.
    internal static bool AddBrowserSignIn(this WebApplicationBuilder builder)
    {
        var authBuilder = builder.Services.AddAuthentication(opts =>
            {
                opts.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                opts.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie(opts =>
            {
                // Ephemeral cookie bridging the OAuth callback to CanonicalSigninHandler (Task 14).
                // The final long-lived session cookie '__Host-korat_session' is set by Task 14's flow.
                opts.Cookie.Name = CanonicalSigninHandler.IntermediateSessionCookieName;
                opts.Cookie.HttpOnly = true;
                opts.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                opts.Cookie.SameSite = SameSiteMode.Lax;
                opts.Cookie.Path = "/";
                opts.LoginPath = "/app/signin";
                opts.ExpireTimeSpan = TimeSpan.FromMinutes(10);
            });

        // Gate each external OAuth handler on the presence of its credentials.
        // In dev / testing the credentials are typically absent (no secrets in repo), so we skip
        // registration — OAuthOptions.Validate() would throw "Provide ClientId" on the first
        // request if we registered with an empty ClientId. The prod security property is preserved
        // by the SEC-HIGH-3 / SEC-HIGH-4 startup guards in Program, which throw before any request
        // reaches the middleware when running in a non-Dev / non-Testing environment with missing
        // credentials.
        var githubClientId = builder.Configuration["GitHubAuth:ClientId"];
        var githubClientSecret = builder.Configuration["GitHubAuth:ClientSecret"];
        if (!string.IsNullOrEmpty(githubClientId) && !string.IsNullOrEmpty(githubClientSecret))
        {
            authBuilder.AddGitHubOAuth(opts =>
            {
                opts.ClientId = githubClientId;
                opts.ClientSecret = githubClientSecret;
                // TODO(SP4-hardening): tighten Action<OAuthOptions> contract to Action<GitHubAuthOptions>
                // so callers can't accidentally clobber Events.OnCreatingTicket or Scope list.
                // Today the only caller is this lambda; future callers might silently break email verification.
            });
        }

        // ── Вход через провайдер входа Korat ────────────────────────────────────────
        // Тот же шов, что у GitHub и Google: обработчик кладёт результат в промежуточную cookie,
        // а решение «кто это и что с ним делать» принимает CanonicalSigninHandler. Так вход через
        // SSO получает ровно те же связывание, заведение учётки с пространством по умолчанию и
        // экран подтверждения привязки, что и остальные способы, — а не свою копию всего этого.
        //
        // Клиента и секрет отдельно от Sso:Issuer: издатель нужен и валидатору токенов, который
        // работает без всякого клиента, — он только проверяет чужие подписи.
        var ssoIssuer = builder.Configuration["Sso:Issuer"];
        var ssoClientId = builder.Configuration["Sso:ClientId"];
        var ssoClientSecret = builder.Configuration["Sso:ClientSecret"];
        var ssoRegistered = !string.IsNullOrWhiteSpace(ssoIssuer)
            && !string.IsNullOrWhiteSpace(ssoClientId)
            && !string.IsNullOrWhiteSpace(ssoClientSecret);
        if (ssoRegistered)
        {
            authBuilder.AddOpenIdConnect(KoratSsoDefaults.Scheme, opts =>
            {
                opts.Authority = ssoIssuer;
                opts.ClientId = ssoClientId;
                opts.ClientSecret = ssoClientSecret;
                opts.CallbackPath = "/signin/korat/callback";
                opts.ResponseType = "code";
                opts.UsePkce = true;
                opts.SaveTokens = false;
                opts.GetClaimsFromUserInfoEndpoint = false;

                opts.Scope.Clear();
                opts.Scope.Add("openid");
                opts.Scope.Add("email");
                opts.Scope.Add("profile");

                // Как у остальных провайдеров: возврат — межсайтовый переход верхнего уровня,
                // и при значении по умолчанию correlation-cookie не приходит обратно.
                opts.CorrelationCookie.SameSite = SameSiteMode.None;
                opts.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                opts.NonceCookie.SameSite = SameSiteMode.None;
                opts.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;

                // email_verified приходит в токене личности, но в утверждения принципала штатно
                // не переносится. Без него любой вход через SSO считался бы неподтверждённым и
                // не мог бы присоединиться к учётке — то же место, на котором спотыкались Google
                // и GitHub.
                opts.ClaimActions.MapJsonKey("email_verified", "email_verified");

                opts.Events.OnTokenValidated = OrganizationSsoProof.OnTokenValidatedAsync;

                opts.Events.OnRemoteFailure = ctx =>
                {
                    var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("KoratSso");
                    log.LogWarning("Korat SSO federation failed: {Failure}", ctx.Failure?.Message);
                    ctx.Response.Redirect("/app/signin?error=sso");
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        }

        var googleClientId = builder.Configuration["GoogleAuth:ClientId"];
        var googleClientSecret = builder.Configuration["GoogleAuth:ClientSecret"];
        if (!string.IsNullOrEmpty(googleClientId) && !string.IsNullOrEmpty(googleClientSecret))
        {
            authBuilder.AddGoogle(opts =>
            {
                opts.ClientId = googleClientId;
                opts.ClientSecret = googleClientSecret;
                opts.CallbackPath = "/signin/google/callback";
                opts.UsePkce = true;
                // Correlation cookie must survive Google's cross-site redirect back to the callback.
                opts.CorrelationCookie.SameSite = SameSiteMode.None;
                opts.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                opts.SaveTokens = false;
                opts.Scope.Add("openid");
                opts.Scope.Add("email");
                opts.Scope.Add("profile");
                // Native email_verified claim from Google's OIDC ID token — map onto principal so
                // CanonicalSigninHandler (Task 14) can read it identically to the GitHub-handler-set claim.
                opts.ClaimActions.MapJsonKey("email_verified", "email_verified");
                opts.Events.OnRemoteFailure = ctx =>
                {
                    var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GoogleOAuth");
                    log.LogWarning("Google federation failed: {Failure}", ctx.Failure?.Message);
                    ctx.Response.Redirect("/app/signin?error=google");
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        }

        return ssoRegistered;
    }
}
