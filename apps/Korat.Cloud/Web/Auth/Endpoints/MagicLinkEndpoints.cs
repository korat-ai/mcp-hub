using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Korat.Cloud.Web.Auth.Endpoints;

public static class MagicLinkEndpoints
{
    public static IEndpointRouteBuilder MapMagicLinkEndpoints(this IEndpointRouteBuilder app)
    {
        // POST /signin/magic-link  — request a magic-link email.
        // Antiforgery is validated via RequireAntiforgeryValidation() filter (single source of truth
        // shared with all other auth JSON POSTs — see RequireAntiforgeryExtensions.cs).
        app.MapPost("/signin/magic-link", async (
            HttpContext ctx,
            IMagicLinkService magicLink,
            IOptions<CliOptions> cliOpts,
            IWebHostEnvironment env,
            [FromBody] MagicLinkRequest body,
            CancellationToken ct) =>
        {
            // Validate Origin header against the canonical app host.
            //
            // Derive the canonical host from a trusted configured origin when available
            // (host-header injection defence: AllowedHosts="*" means the Host header is not
            // validated, so deriving the canonical host from req.Host would let an attacker
            // who can spoof the Host neutralise the Origin equality check — and poison the
            // appBase used in the verification email). In Development/Testing only, fall back
            // to req.Scheme://req.Host which is acceptable for local use. Mirrors the
            // CliOptions.PublicOrigin pattern in CliDeviceEndpoints.cs / AuthApiEndpoints.cs.
            var publicOrigin = cliOpts.Value.PublicOrigin;
            string canonicalHost;
            if (!string.IsNullOrEmpty(publicOrigin))
            {
                canonicalHost = publicOrigin.TrimEnd('/');
            }
            else if (env.IsDevelopment() || env.IsEnvironment("Testing"))
            {
                canonicalHost = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            }
            else
            {
                // Non-Development without PublicOrigin: fall back but warn.
                canonicalHost = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
                ctx.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("MagicLink")
                    .LogWarning(
                        "Magic-link Origin check and verification link built from request Host " +
                        "header because Korat:Cli:PublicOrigin is not configured. Set PublicOrigin " +
                        "to prevent host-header injection.");
            }

            var origin = ctx.Request.Headers.Origin.ToString();
            if (!string.IsNullOrEmpty(origin) && origin != canonicalHost)
                return Results.BadRequest(new { error = "bad-origin" });

            if (string.IsNullOrWhiteSpace(body.Email))
                return Results.NoContent();  // anti-enumeration: same 204 regardless

            var appBase = new Uri(canonicalHost);
            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            var ua = ctx.Request.Headers.UserAgent.ToString();
            var uaHash = string.IsNullOrEmpty(ua) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ua)).AsSpan(0, 16));

            await magicLink.IssueAsync(body.Email, ip, uaHash, appBase, ct);
            return Results.NoContent();
        }).WithName("RequestMagicLink")
          .RequireRateLimiting(RateLimiterRegistration.MagicLinkRequestPolicy)
          .RequireAntiforgeryValidation();

        // GET /signin/magic-link/consume?token=...
        app.MapGet("/signin/magic-link/consume", async (
            HttpContext ctx,
            IMagicLinkService magicLink,
            CanonicalSigninHandler canonical,
            CancellationToken ct) =>
        {
            // F5: token is now an opaque string (not a Guid). The service hashes it
            // internally and never stores the raw value — only the SHA-256 hash at rest.
            var rawToken = ctx.Request.Query["token"].ToString();
            if (string.IsNullOrWhiteSpace(rawToken))
                return ExpiredLink(ctx);

            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            var ua = ctx.Request.Headers.UserAgent.ToString();
            var uaHash = string.IsNullOrEmpty(ua) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ua)).AsSpan(0, 16));

            var consumed = await magicLink.TryConsumeAsync(rawToken, ip, uaHash, ct);
            if (consumed is null) return ExpiredLink(ctx);

            // ProviderUserId for magic-link is the SHA256 hash of the consumed email (hex).
            // Simplified from plan's tautological ternary (SHA256 always produces 32 bytes).
            var providerUserId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(consumed.Email)));

            return await canonical.CompleteAsync(ctx, new CanonicalSigninRequest(
                Provider: Korat.Domain.Auth.LoginProvider.MagicLink,
                ProviderUserId: providerUserId,
                Email: consumed.Email,
                EmailVerified: true,
                DisplayName: null,
                ReturnUrl: "/app/"), ct);
        }).WithName("ConsumeMagicLink").RequireRateLimiting(RateLimiterRegistration.MagicLinkConsumePolicy);

        return app;
    }

    internal static IResult ExpiredLink(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Content(BuildExpiredHtml(ctx.Request), "text/html; charset=utf-8");
    }

    private static string BuildExpiredHtml(HttpRequest request)
    {
        var language = WebLanguage.Resolve(request);
        var (title, heading, description, action) = language switch
        {
            WebLanguage.Russian => (
                "Ссылка устарела",
                "Ссылка устарела или уже использована",
                "Ссылка для входа действует один час с момента отправки. Ею можно воспользоваться только один раз.",
                "Запросить новую ссылку"),
            WebLanguage.Spanish => (
                "El enlace venció",
                "El enlace venció o ya se usó",
                "Los enlaces de acceso vencen una hora después de su envío y solo se pueden usar una vez.",
                "Solicitar un nuevo enlace"),
            _ => (
                "Link expired",
                "Link expired or already used",
                "Magic links expire 1 hour after they're sent and can only be used once.",
                "Request a new link"),
        };

        return $$"""
            <!doctype html>
            <html lang="{{language}}">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{title}}</title>
              <style>
                :root {
                  color-scheme: light;
                  --takt-base: #F4F6F2;
                  --paper: #FFFFFF;
                  --ink: #1A231E;
                  --muted: #4F5F55;
                  --line: #BFCBC2;
                  --primary: #CCF170;
                  --on-primary: #233311;
                  --focus: #36743F;
                  --hub-mark: #243A2C;
                  --hub-bars: var(--primary);
                  color: var(--ink);
                  background: var(--takt-base);
                  font: 1rem/1.5 system-ui, -apple-system, "Segoe UI", sans-serif;
                  letter-spacing: -.005em;
                }
                @media (prefers-color-scheme: dark) {
                  :root {
                    color-scheme: dark;
                    --takt-base: #161D19;
                    --paper: #1E2822;
                    --ink: #EDF2E9;
                    --muted: #AEBFB1;
                    --line: #405046;
                    --primary: #C2E96D;
                    --on-primary: #1D2A10;
                    --focus: #BEE681;
                    --hub-mark: var(--primary);
                    --hub-bars: var(--on-primary);
                  }
                }
                *, *::before, *::after { box-sizing: border-box; }
                body, h1, p { margin: 0; }
                body { min-height: 100vh; display: flex; flex-direction: column; }
                :focus-visible { outline: 3px solid var(--focus); outline-offset: 2px; }
                header { background: var(--paper); border-bottom: 1px solid var(--line); }
                .brand {
                  width: min(1250px, 100% - 64px); min-height: 64px; margin-inline: auto;
                  display: flex; align-items: center; gap: 8px;
                  font-size: 1.16rem; font-weight: 720; line-height: 1; letter-spacing: -.05em;
                }
                .brand::before {
                  content: ""; flex: 0 0 27px; height: 27px; border-radius: 2px;
                  background:
                    linear-gradient(var(--hub-bars), var(--hub-bars)) 5px 14px / 3px 8px,
                    linear-gradient(var(--hub-bars), var(--hub-bars)) 10px 9px / 3px 13px,
                    linear-gradient(var(--hub-bars), var(--hub-bars)) 15px 5px / 3px 17px,
                    linear-gradient(var(--hub-bars), var(--hub-bars)) 20px 12px / 3px 10px,
                    var(--hub-mark);
                  background-repeat: no-repeat;
                }
                main {
                  flex: 1; display: grid; grid-template-columns: minmax(0, 1fr);
                  justify-items: center; align-content: center;
                  padding: clamp(28px, 6vh, 80px) 32px;
                }
                .card {
                  width: min(100%, 510px); min-width: 0; padding: 32px;
                  border: 1px solid var(--line); border-top: 4px solid var(--ink);
                  border-radius: 2px; background: var(--paper); overflow-wrap: anywhere;
                }
                h1 { font-size: 1.875rem; font-weight: 650; line-height: 1.15; letter-spacing: -.04em; }
                p { margin-top: 12px; color: var(--muted); }
                .action {
                  display: block; min-height: 46px; margin-top: 24px; padding: 12px;
                  border: 1px solid var(--primary); border-radius: 4px;
                  background: var(--primary); color: var(--on-primary); text-align: center;
                  text-decoration: none; font-size: .9375rem; font-weight: 600; line-height: 1.35;
                }
                .action:hover { background: color-mix(in srgb, var(--primary) 85%, white); }
                @media (max-width: 759px) {
                  .brand { min-height: 56px; width: calc(100% - 32px); }
                  main { align-content: start; padding: 20px 16px 28px; }
                  .card { padding: 24px 20px; }
                  h1 { font-size: 1.625rem; }
                }
                @media (max-width: 359px) {
                  main { padding: 16px 12px; }
                  .card { padding: 16px; }
                  h1 { font-size: 1.5rem; }
                }
                @media (forced-colors: active) {
                  .brand::before { forced-color-adjust: none; --hub-mark: CanvasText; --hub-bars: Canvas; }
                  :focus-visible { outline-color: Highlight; }
                }
              </style>
            </head>
            <body>
              <header><div class="brand">Korat Hub</div></header>
              <main>
                <div class="card">
                  <h1>{{heading}}</h1>
                  <p>{{description}}</p>
                  <a class="action" href="/app/signin">{{action}}</a>
                </div>
              </main>
            </body>
            </html>
            """;
    }

    public sealed record MagicLinkRequest(string Email);
}
