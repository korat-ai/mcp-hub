using System.Security.Cryptography;
using System.Text;
using Korat.Domain.Auth;

namespace Korat.Cloud.Web.Auth.Services;

internal static class PendingLinkCookies
{
    private const string Legacy = CanonicalSigninHandler.PendingLinkCookieName;
    // An answer sent before an upgrade can still arrive with a deletion for Legacy.
    private const string Pointer = Legacy + "_current";
    private const string Latest = Legacy + "_work";
    private const string AttemptHeader = "X-Korat-Link-Attempt";
    private static string OrdinaryPayload(Guid id) => $"{Legacy}_{id:N}";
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
        if (Guid.TryParseExact(ctx.Request.Cookies[Pointer] ?? ctx.Request.Cookies[Legacy], "N", out var priorPrompt))
            cookies.Delete(OrdinaryPayload(priorPrompt), Options());
        if (ctx.Request.Cookies.ContainsKey(Legacy)) cookies.Delete(Legacy, Options());
        if (link.WorkAppAttempt is Guid attempt)
        {
            if (ctx.Request.Cookies.ContainsKey(Pointer)) cookies.Delete(Pointer, Options());
            cookies.Append(Latest, attempt.ToString("N"), options);
            cookies.Append(Payload(attempt), value, options);
        }
        else if (link.PromptId is Guid prompt)
        {
            if (prior) cookies.Delete(Latest, Options());
            cookies.Append(Pointer, prompt.ToString("N"), options);
            cookies.Append(OrdinaryPayload(prompt), value, options);
        }
        else throw new InvalidOperationException("A new account linking question requires an identifier.");
    }

    internal static bool HasOrdinaryPrompt(HttpContext ctx) =>
        ctx.Request.Cookies.ContainsKey(Pointer) || ctx.Request.Cookies.ContainsKey(Legacy);

    internal static PendingLink? Read(HttpContext ctx, IPendingLinkService service)
    {
        var cookies = ctx.Request.Cookies;
        if (!ctx.Request.Headers.TryGetValue(AttemptHeader, out var header))
        {
            var pointer = cookies[Pointer] ?? cookies[Legacy];
            if (pointer is null) return null;
            // Also accept a pointer in the original cookie, or an older protected question.
            if (!Guid.TryParseExact(pointer, "N", out var prompt))
                return !cookies.ContainsKey(Pointer)
                    && service.TryRead(pointer) is { WorkAppAttempt: null, PromptId: null } normal ? normal : null;
            if (!cookies.TryGetValue(OrdinaryPayload(prompt), out var value)) return null;
            var shown = service.TryRead(value);
            return shown is { WorkAppAttempt: null } && shown.PromptId == prompt ? shown : null;
        }
        if (header.Count != 1 || !Guid.TryParseExact(header[0], "N", out var attempt)
            || header[0] != attempt.ToString("N") || header[0] != cookies[Latest]
            || !cookies.TryGetValue(Payload(attempt), out var raw)) return null;
        var link = service.TryRead(raw);
        return link?.Provider == LoginProvider.KoratSso && link.WorkAppAttempt == attempt ? link : null;
    }

    // Give a verified pre-upgrade question a stable display ID without rewriting cookies on GET.
    // A new console can then distinguish it from its replacement even across Hub replicas.
    internal static string DisplayId(HttpContext ctx, PendingLink link) =>
        link.PromptId?.ToString("N")
        ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Request.Cookies[Legacy]!)).AsSpan(0, 16));

    // Ordinary sign-in shares one pointer across tabs. A decision belongs to the
    // prompt the person actually saw. Older consoles did not send an identifier.
    internal static bool MatchesDisplayedPrompt(HttpContext ctx, PendingLink? link) =>
        !ctx.Request.Headers.TryGetValue("X-Korat-Link-Prompt", out var header)
        || (link is { WorkAppAttempt: null } && header.Count == 1 && header[0] == DisplayId(ctx, link));

    internal static bool HasWorkPrompt(HttpContext ctx) =>
        ctx.Request.Headers.ContainsKey(AttemptHeader) || ctx.Request.Cookies.ContainsKey(Latest);

    // Never clear the common pointer from a terminal response. By the time it
    // arrives, the browser may have opened a newer prompt in a different tab.
    // Only the random identifier remains until the next prompt or expiry.
    internal static void Clear(HttpContext ctx, PendingLink? link)
    {
        if (link is null) return;
        var name = link.WorkAppAttempt is Guid attempt ? Payload(attempt)
            : link.PromptId is Guid prompt ? OrdinaryPayload(prompt) : Legacy;
        ctx.Response.Cookies.Delete(name, Options());
    }
}
