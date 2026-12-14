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
            options.Cookie.Name = "__Secure-korat_xsrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            // A client opens consent as a top-level navigation. Lax keeps the
            // cookie stable across those GETs. Every POST still needs the matching
            // request token. The separate organization proof stays Strict.
            options.Cookie.SameSite = SameSiteMode.Lax;
        });
    }
}
