using System.Security.Cryptography;
using System.Text;

namespace Korat.Cloud.Web.Auth.Services;

internal static class PendingLinkCookies
{
    private const string Legacy = CanonicalSigninHandler.PendingLinkCookieName;
    // An answer sent before an upgrade can still arrive with a deletion for Legacy.
    private const string Pointer = Legacy + "_current";
    private static string Payload(Guid id) => $"{Legacy}_{id:N}";

    private static CookieOptions Options() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax
    };

    internal static void Issue(HttpContext ctx, Guid prompt, string value)
    {
        var options = Options();
        options.MaxAge = TimeSpan.FromMinutes(10);
        var cookies = ctx.Response.Cookies;
        var previous = ctx.Request.Cookies;
        if (Guid.TryParseExact(previous[Pointer] ?? previous[Legacy], "N", out var prior))
            cookies.Delete(Payload(prior), Options());
        if (previous.ContainsKey(Legacy))
            cookies.Delete(Legacy, Options());
        cookies.Append(Pointer, prompt.ToString("N"), options);
        cookies.Append(Payload(prompt), value, options);
    }

    internal static bool HasPrompt(HttpContext ctx) =>
        ctx.Request.Cookies.ContainsKey(Pointer) || ctx.Request.Cookies.ContainsKey(Legacy);

    internal static PendingLink? Read(HttpContext ctx, IPendingLinkService service)
    {
        var cookies = ctx.Request.Cookies;
        var pointer = cookies[Pointer] ?? cookies[Legacy];
        if (pointer is null) return null;
        // Also accept a pointer in the original cookie, or an older protected question.
        if (!Guid.TryParseExact(pointer, "N", out var prompt))
            return !cookies.ContainsKey(Pointer) && service.TryRead(pointer) is { PromptId: null } legacy
                ? legacy : null;
        if (!cookies.TryGetValue(Payload(prompt), out var value)) return null;
        var shown = service.TryRead(value);
        return shown?.PromptId == prompt ? shown : null;
    }

    // Give a verified pre-upgrade question a stable display ID without rewriting cookies on GET.
    // A new console can then distinguish it from its replacement even across Hub replicas.
    internal static string DisplayId(HttpContext ctx, PendingLink link) =>
        link.PromptId?.ToString("N")
        ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Request.Cookies[Legacy]!)).AsSpan(0, 16));

    // Older consoles do not send a header. If one is present it must identify this exact question.
    internal static bool MatchesDisplayedPrompt(HttpContext ctx, PendingLink? link) =>
        !ctx.Request.Headers.TryGetValue("X-Korat-Link-Prompt", out var header)
        || (link is not null && header.Count == 1 && header[0] == DisplayId(ctx, link));

    // A late response to the previous question must leave a newer question intact.
    // Delete just the protected payload. The pointer expires or gets replaced on the next sign-in.
    internal static void Clear(HttpContext ctx, PendingLink? link)
    {
        if (link is null) return;
        ctx.Response.Cookies.Delete(link.PromptId is Guid prompt ? Payload(prompt) : Legacy, Options());
    }
}
