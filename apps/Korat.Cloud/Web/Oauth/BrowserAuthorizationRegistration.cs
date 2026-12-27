namespace Korat.Cloud.Web.Oauth;

internal static class BrowserAuthorizationRegistration
{
    internal static void AddBrowserAuthorizationProtection(this IServiceCollection services)
    {
        // The server dispatcher includes the full OAuth request and any
        // additional form fields in Information-level messages. Keep warnings
        // and errors. Hosting's request-start event also includes the query.
        services.AddLogging(logging => logging
            .AddFilter("OpenIddict.Server", LogLevel.Warning)
            .AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));

        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-XSRF-TOKEN";
            options.Cookie = new AlwaysSecureCookie
            {
                Name = "__Secure-korat_xsrf",
                HttpOnly = true,
                IsEssential = true,
                // A client opens consent as a top-level navigation. Lax keeps the
                // cookie stable across those GETs. Every POST still needs the matching
                // request token. The separate organization proof stays Strict.
                SameSite = SameSiteMode.Lax,
            };
        });
    }

    /// <summary>
    /// Marks the cookie Secure whatever the request scheme is. CookieSecurePolicy.Always does that
    /// too, but antiforgery then throws on every plain-HTTP request. That took the whole console
    /// down at http://localhost, where browsers do accept Secure cookies.
    /// </summary>
    private sealed class AlwaysSecureCookie : CookieBuilder
    {
        public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
        {
            var options = base.Build(context, expiresFrom);
            options.Secure = true;
            return options;
        }
    }
}
