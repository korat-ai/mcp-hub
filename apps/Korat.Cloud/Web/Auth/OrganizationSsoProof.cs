using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Auth;

/// <summary>
/// Additional browser credential for organization operations. The regular session can
/// outlive this proof and may originate from a different sign-in method.
/// </summary>
internal sealed class OrganizationSsoProof(
    IConfiguration configuration,
    IDataProtectionProvider protection,
    IAuthenticationSchemeProvider schemes,
    ISessionService sessions,
    KoratDbContext db,
    TimeProvider time)
{
    internal const string CookieName = "__Host-korat_org_sso";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const string TicketKey = ".korat.org-sso.v1";
    private readonly IDataProtector _protector = protection.CreateProtector("Korat.Auth.OrganizationSso.v1");

    private sealed record Validation(string Issuer, string Subject, DateTimeOffset At, string FinishHash);
    private sealed record Proof(Guid UserId, Guid LoginId, Validation Validation);

    // Existing ExternalLogin rows have one site-wide provider key, not an issuer
    // column. The deployment must explicitly attest which issuer owns those links.
    internal static bool Configured(IConfiguration settings) =>
        settings.GetValue<bool>("Organizations:Enabled")
        && settings["Organizations:LinkedAccountsIssuer"] is { Length: > 0 and <= 256 } pinned
        && pinned == settings["Sso:Issuer"] && !pinned.Any(char.IsWhiteSpace)
        && Uri.TryCreate(pinned, UriKind.Absolute, out var authority)
        && authority.Scheme == Uri.UriSchemeHttps && authority.Host.Length > 0
        && authority.UserInfo == "" && authority.Query == "" && authority.Fragment == "";

    private bool Trusted(string issuer) => Configured(configuration) && issuer == configuration["Sso:Issuer"];

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // The OIDC handler still has to complete its nonce/protocol checks. Write only to the
    // properties of its eventual protected intermediate ticket, never to the response here.
    internal static Task OnTokenValidatedAsync(TokenValidatedContext context)
    {
        var proof = context.HttpContext.RequestServices.GetService<OrganizationSsoProof>();
        if (proof is null) return Task.CompletedTask;
        var token = context.SecurityToken;
        if (context.Scheme.Name == KoratSsoDefaults.Scheme && token.Issuer == context.Options.Authority &&
            proof.Trusted(token.Issuer) &&
            !string.IsNullOrWhiteSpace(token.Subject) && context.Properties?.RedirectUri is { } finish)
        {
            var validation = new Validation(token.Issuer, token.Subject, proof.Now, Hash(finish));
            context.Properties.Items[TicketKey] = JsonSerializer.Serialize(validation);
        }
        return Task.CompletedTask;
    }

    private DateTimeOffset Now => time.GetUtcNow();

    private bool Fresh(Validation validation)
    {
        var now = Now;
        return Trusted(validation.Issuer) && validation.At <= now && now - validation.At < Lifetime;
    }

    // Data Protection can log purposes at debug level. Never use the session credential itself.
    private IDataProtector ForSession(Guid sessionId) => _protector.CreateProtector(Hash(sessionId.ToString("N")));

    internal async Task IssueAsync(HttpContext ctx, LoginSession session, Guid loginId, string subject)
    {
        if (!configuration.GetValue<bool>("Organizations:Enabled") ||
            await schemes.GetSchemeAsync(KoratSsoDefaults.Scheme) is null) return;

        // The remote handler checks which provider issued the shared intermediate cookie.
        // The URL, ctx.User, and a pre-existing SSO link alone cannot establish that.
        var remote = await ctx.AuthenticateAsync(KoratSsoDefaults.Scheme);
        if (!remote.Succeeded || remote.Ticket.AuthenticationScheme != KoratSsoDefaults.Scheme ||
            remote.Principal.FindFirstValue(ClaimTypes.NameIdentifier) != subject ||
            !remote.Properties.Items.TryGetValue(TicketKey, out var item) || item is null ||
            JsonSerializer.Deserialize<Validation>(item) is not { } validation ||
            validation.Subject != subject || !Fresh(validation) ||
            validation.FinishHash != Hash(ctx.Request.Path + ctx.Request.QueryString)) return;

        var payload = new Proof(session.UserId.Value, loginId, validation);
        var value = ForSession(session.Id).Protect(JsonSerializer.Serialize(payload));
        ctx.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/",
            Expires = validation.At + Lifetime,
        });
    }

    public async Task<SharingActor?> ResolveAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!configuration.GetValue<bool>("Organizations:Enabled") ||
            !Guid.TryParseExact(ctx.Request.Cookies[CanonicalSigninHandler.SessionCookieName], "N", out var sessionId) ||
            ctx.Request.Cookies[CookieName] is not { Length: > 0 and <= 4096 } value) return null;

        Proof? proof;
        try
        {
            var json = ForSession(sessionId).Unprotect(value);
            proof = JsonSerializer.Deserialize<Proof>(json);
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }

        if (proof?.Validation is not { } validation || !Fresh(validation) ||
            await schemes.GetSchemeAsync(KoratSsoDefaults.Scheme) is null) return null;
        var session = await sessions.ValidateAndBumpAsync(sessionId, ct);
        if (session is null || session.UserId.Value != proof.UserId) return null;
        var linked = await db.ExternalLogins.AsNoTracking().AnyAsync(l =>
            l.Id == proof.LoginId && l.UserId == session.UserId &&
            l.Provider == LoginProvider.KoratSso && l.ProviderUserId == validation.Subject &&
            db.Users.Any(u => u.Id == l.UserId && u.Status == UserStatus.Active), ct);

        return linked
            ? new(new LinkedIdentity(session.UserId, validation.Issuer, validation.Subject), proof.LoginId,
                sessionId, validation.At + Lifetime)
            : null;
    }
}
