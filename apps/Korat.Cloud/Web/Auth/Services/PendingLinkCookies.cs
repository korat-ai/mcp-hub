using Korat.Domain.Auth;

namespace Korat.Cloud.Web.Auth.Services;

internal static class PendingLinkCookies
{
    private const string Legacy = CanonicalSigninHandler.PendingLinkCookieName;
    private const string Latest = Legacy + "_work";
    private const string AttemptHeader = "X-Korat-Link-Attempt";
    private static string Payload(Guid id) => $"{Latest}_{id:N}";

    private static CookieOptions Options() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax
    };

    internal static void Issue(HttpContext ctx, PendingLink link, string value)
    {
        var options = Options();
        options.MaxAge = TimeSpan.FromMinutes(10);
        var cookies = ctx.Response.Cookies;
        var prior = Guid.TryParseExact(ctx.Request.Cookies[Latest], "N", out var previous);
        if (prior) cookies.Delete(Payload(previous), Options());
        if (link.WorkAppAttempt is Guid attempt)
        {
            if (ctx.Request.Cookies.ContainsKey(Legacy)) cookies.Delete(Legacy, Options());
            cookies.Append(Latest, attempt.ToString("N"), options);
            cookies.Append(Payload(attempt), value, options);
        }
        else
        {
            if (prior) cookies.Delete(Latest, Options());
            cookies.Append(Legacy, value, options);
        }
    }

    internal static PendingLink? Read(HttpContext ctx, IPendingLinkService service)
    {
        var cookies = ctx.Request.Cookies;
        if (!ctx.Request.Headers.TryGetValue(AttemptHeader, out var header))
        {
            if (!cookies.TryGetValue(Legacy, out var legacy)) return null;
            return service.TryRead(legacy) is { WorkAppAttempt: null } normal ? normal : null;
        }
        if (header.Count != 1 || !Guid.TryParseExact(header[0], "N", out var attempt)
            || header[0] != attempt.ToString("N") || header[0] != cookies[Latest]
            || !cookies.TryGetValue(Payload(attempt), out var raw)) return null;
        var link = service.TryRead(raw);
        return link?.Provider == LoginProvider.KoratSso && link.WorkAppAttempt == attempt ? link : null;
    }

    internal static bool HasWorkPrompt(HttpContext ctx) =>
        ctx.Request.Headers.ContainsKey(AttemptHeader) || ctx.Request.Cookies.ContainsKey(Latest);

    // Never clear the common pointer from a terminal response. By the time it
    // arrives, the browser may have opened a newer prompt in a different tab.
    // Only the random identifier remains until the next prompt or expiry.
    internal static void Clear(HttpContext ctx, PendingLink? link) =>
        ctx.Response.Cookies.Delete(link?.WorkAppAttempt is Guid id ? Payload(id) : Legacy, Options());
}
