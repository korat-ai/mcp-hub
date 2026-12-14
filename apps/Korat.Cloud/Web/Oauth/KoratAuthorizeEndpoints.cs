using System.Globalization;
using System.Net;
using System.Security.Claims;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Spaces;
using Korat.Cloud.Web.Mcp;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Oauth;

/// <summary>
/// Space-MCP inc-2a, Tasks 3+4 (spec §Pillar C "Consent"): the /connect/authorize passthrough
/// handler. OpenIddict has ALREADY validated client_id / redirect_uri / response_type / PKCE
/// presence (per-client ft:pkce requirement + global RequireProofKeyForCodeExchange) before
/// this endpoint runs — an unknown client or wrong redirect_uri never reaches this code.
/// The browser account may authorize a single Space it owns. With organization
/// sharing and member consent enabled, the shared address can also record an
/// employee decision for one reviewed publication. Only the owner path signs in.
/// </summary>
public static class KoratAuthorizeEndpoints
{
    internal sealed record SpaceChoice(string Id, string DisplayName);

    internal sealed record ConsentRequestContext(
        SpaceChoice? FixedSpace,
        IReadOnlyList<SpaceChoice> Choices,
        string Resource,
        string ClientId,
        object Application,
        string ClientDisplayName,
        bool IsDcrClient,
        bool RequestsOfflineAccess = false);

    public static void MapKoratAuthorizeEndpoints(this WebApplication app, bool sharingEnabled = false)
    {
        var gate = new MemberConsentWorkflow.Gate(sharingEnabled);
        app.MapGet("/connect/authorize", HandleGetAsync).WithMetadata(gate)
            .RequireRateLimiting(RateLimiterRegistration.InferencePreAuthPolicy);
        app.MapPost("/connect/authorize", HandlePostAsync).WithMetadata(gate)
            .RequireRateLimiting(RateLimiterRegistration.InferencePreAuthPolicy);
    }

    private static async Task<IResult> HandleGetAsync(
        HttpContext ctx,
        ISessionService sessions,
        SpaceSlugService slugService,
        IMetadataRepository repository,
        IDbContextFactory<KoratDbContext> dbFactory,
        IOpenIddictApplicationManager applications,
        IOptions<CliOptions> cliOptions,
        IAntiforgery antiforgery,
        CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict server request cannot be retrieved.");

        var owner = await ResolveCookieOwnerAsync(ctx, sessions, ct);
        if (owner is null)
            return RedirectToSignin(ctx);

        var memberConsent = MemberConsentWorkflow.Enabled(ctx);
        var (error, consent) = await ValidateAsync(ctx, request, owner.Value, slugService, repository, dbFactory, applications,
            cliOptions.Value, ct, allowMemberChoice: memberConsent);
        if (error is not null)
            return error;

        ctx.Response.Headers.CacheControl = "no-store";
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        if (memberConsent && consent!.FixedSpace is null)
            return await ctx.RequestServices.GetRequiredService<MemberConsentWorkflow>()
                .ShowAsync(ctx, owner.Value, consent, tokens.RequestToken!, ct);
        return Results.Content(RenderConsentPage(ctx, consent!, tokens.RequestToken!), "text/html; charset=utf-8");
    }

    /// <summary>
    /// Validate the request and browser again on POST. A protected employee
    /// choice terminates in <see cref="MemberConsentWorkflow.DecideAsync"/>.
    /// Owner authorization requires a fresh ownership check and an explicit
    /// "allow". It builds the sign-in <see cref="ClaimsIdentity"/> (subject =
    /// owner UserId "N", korat:space/korat:client claims, korat:mcp + offline_access scopes —
    /// MF-2, the requested URL as the SOLE resource/audience — BLOCKER-1), finds-or-creates the
    /// permanent authorization keyed by (subject, client, Space) so re-consent reuses the same
    /// row (Task 8's revocation anchor), and hands the identity to OpenIddict's
    /// Results.SignIn — the built-in Exchange.AttachPrincipal completes the code/refresh
    /// exchange from there (verified grounding #3 — no token-endpoint passthrough).
    /// </summary>
    private static async Task<IResult> HandlePostAsync(
        HttpContext ctx,
        ISessionService sessions,
        SpaceSlugService slugService,
        IMetadataRepository repository,
        IDbContextFactory<KoratDbContext> dbFactory,
        IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations,
        IOptions<CliOptions> cliOptions,
        IAntiforgery antiforgery,
        IAuditLog auditLog,
        CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict server request cannot be retrieved.");

        var owner = await ResolveCookieOwnerAsync(ctx, sessions, ct);
        if (owner is null)
        {
            // An employee POST carries a protected choice. Its body cannot be
            // replayed after sign-in or moved into a return URL.
            if (ctx.Request.HasFormContentType && MemberConsentWorkflow.IsMemberForm(await ctx.Request.ReadFormAsync(ct)))
                return MemberConsentWorkflow.Unavailable(ctx, StatusCodes.Status403Forbidden);
            return RedirectToSignin(ctx);
        }

        // CSRF: the consent POST is a cookie-authenticated state change — validate the
        // antiforgery pair issued by the GET page (house pattern: RequireAntiforgeryExtensions'
        // explicit ValidateRequestAsync, done inline here because the form also carries the
        // OAuth parameters OpenIddict must read).
        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
        }
        catch (AntiforgeryValidationException)
        {
            // Observability: this was the ONLY unlogged failure path in the whole consent flow —
            // a stale-tab antiforgery mismatch produced a silent dead-end JSON with no server
            // trace (invisible in error tracking). Log it, then SELF-HEAL: redirect back to a
            // fresh GET /connect/authorize (rebuilt from the re-emitted form params) instead of
            // dead-ending, so the owner gets a new, valid consent page rather than a broken one.
            // The SameSite=Lax antiforgery cookie (see AddAntiforgery) already stops the
            // per-attempt token rotation that made this common; this is the graceful fallback for
            // a genuinely stale token (e.g. the tab sat open past the token's lifetime).
            var retryForm = await ctx.Request.ReadFormAsync(ct);
            // Protected employee choices must never enter the URL or the owner retry path.
            if (MemberConsentWorkflow.IsMemberForm(retryForm)) return MemberConsentWorkflow.Unavailable(ctx);
            var alreadyRetried = retryForm.ContainsKey("consent_retry");
            ctx.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Korat.Cloud.Web.Oauth.KoratAuthorizeEndpoints")
                .LogWarning("Consent POST antiforgery validation failed for client {ClientId}; {Action}.",
                    request.ClientId, alreadyRetried ? "already retried — returning 400" : "redirecting to a fresh consent page");
            // One-shot: if we ALREADY self-healed once (marker PRESENT — key existence, not value,
            // so a caller-seeded consent_retry can't defeat the guard by never string-equalling "1")
            // and antiforgery STILL fails, dead-end rather than loop (e.g. cookies fully disabled —
            // no cookie can ever round-trip). OpenIddict ignores the unknown param on the authorize
            // GET. consent_retry is also excluded from the rebuild below so a seeded value can't
            // comma-accumulate across heals.
            if (alreadyRetried)
                return Results.BadRequest(new { error = "antiforgery-failure" });
            var qs = QueryString.Create(retryForm
                .Where(f => !MemberConsentWorkflow.IsFormField(f.Key) &&
                    !string.Equals(f.Key, "consent_retry", StringComparison.OrdinalIgnoreCase))
                .SelectMany(f => f.Value.Select(v => new KeyValuePair<string, string?>(f.Key, v)))
                .Append(new KeyValuePair<string, string?>("consent_retry", "1")));
            return Results.Redirect("/connect/authorize" + qs.ToUriComponent());
        }

        var form = await ctx.Request.ReadFormAsync(ct);
        var (error, consent) = await ValidateAsync(ctx, request, owner.Value, slugService, repository, dbFactory, applications, cliOptions.Value, ct, forPost: true);
        if (error is not null)
            return error;
        if (MemberConsentWorkflow.IsMemberForm(form))
        {
            if (!MemberConsentWorkflow.Enabled(ctx)) return MemberConsentWorkflow.Unavailable(ctx, StatusCodes.Status403Forbidden);
            return await ctx.RequestServices.GetRequiredService<MemberConsentWorkflow>()
                .DecideAsync(ctx, owner.Value, consent!, form, ct);
        }
        if (form["submit"] != "allow")
            return OpenIddictError(Errors.AccessDenied, "The owner denied the authorization request.");

        // The hub-wide URL is an audience, not a grant to every Space. Resolve the
        // selected id against current ownership, never against a browser-supplied name.
        var space = consent!.FixedSpace;
        if (space is null)
        {
            var choice = form["korat_space"];
            if (choice.Count != 1 || !Guid.TryParseExact(choice[0], "N", out var selectedId))
                return OpenIddictError(Errors.InvalidRequest, "Choose exactly one Space.");
            space = await GetOwnedSpaceAsync(repository, new SpaceId(selectedId.ToString("N")), owner.Value, ct);
            if (space is null)
                return OpenIddictError(Errors.AccessDenied, "You do not have access to this resource.");
        }

        // OpenIddict allows omission only for a single registered callback.
        // Pin it privately in the isolated issuer without making the client
        // repeat a parameter it did not send at authorization.
        string? implicitCallback = null;
        if (request.RedirectUri is null && ctx.RequestServices.GetService<MemberAuthorizationIssuer>() != null)
        {
            if (await applications.GetRedirectUrisAsync(consent.Application, ct) is not [var sole] ||
                string.IsNullOrWhiteSpace(sole))
                return OpenIddictError(Errors.InvalidRequest, "A single registered return address is required.");
            implicitCallback = MemberRequestCallback.Digest(sole);
        }

        // Subject format pinned to Guid "N" — same string in FindBySubjectAsync (Task 8's
        // revocation list) and the resource server's Guid.Parse (Task 6).
        var subject = owner.Value.Value.ToString("N");
        var identity = new ClaimsIdentity(
            authenticationType: Microsoft.IdentityModel.Tokens.TokenValidationParameters.DefaultAuthenticationType,
            nameType: Claims.Name,
            roleType: Claims.Role);
        identity.SetClaim(Claims.Subject, subject);
        identity.SetClaim(KoratOAuthConstants.SpaceClaim, space.Id);
        identity.SetClaim(KoratOAuthConstants.ClientClaim, consent.ClientId);
        // MF-2: offline_access is granted SERVER-SIDE (never requested by the client — the
        // korat:mcp-only request-scope policy above is unaffected) so OpenIddict's
        // EvaluateGeneratedTokens actually mints a refresh token (AllowRefreshTokenFlow alone
        // only enables the grant TYPE; no offline_access scope on the sign-in principal ==
        // no refresh token, ever). Without this, SF-7's "no refresh = hourly re-consent" bites.
        identity.SetScopes(KoratOAuthConstants.McpScope, Scopes.OfflineAccess);
        // RFC 8707: the exact requested MCP URL is the only token audience, even for
        // the shared URL. The distinct Space claim constrains the grant to one Space.
        identity.SetResources(consent.Resource);

        // Find-or-create the PERMANENT authorization for (subject, client, Space) — the
        // durable consent object Task 8 lists/revokes, and what makes refresh survive.
        var applicationId = (await applications.GetIdAsync(consent.Application, ct))!;
        object? authorization = null;
        await foreach (var candidate in authorizations.FindAsync(
            subject, applicationId, Statuses.Valid, AuthorizationTypes.Permanent, scopes: null, ct))
        {
            var properties = await authorizations.GetPropertiesAsync(candidate, ct);
            if (properties.TryGetValue(KoratOAuthConstants.AuthorizationSpaceProperty, out var element)
                && element.ValueKind == System.Text.Json.JsonValueKind.String
                && element.GetString() == space.Id)
            {
                authorization = candidate;
                break;
            }
        }
        if (authorization is null)
        {
            var descriptor = new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = applicationId,
                Principal = new ClaimsPrincipal(identity),
                Status = Statuses.Valid,
                Subject = subject,
                Type = AuthorizationTypes.Permanent,
            };
            // MF-2: the permanent authorization's Scopes must ALSO include offline_access —
            // FindAsync's optional `scopes` filter (unused above — we pass null and match on
            // the Space property instead) and any future scope-based lookup must see the same
            // grant the sign-in identity carries.
            descriptor.Scopes.Add(KoratOAuthConstants.McpScope);
            descriptor.Scopes.Add(Scopes.OfflineAccess);
            descriptor.Properties[KoratOAuthConstants.AuthorizationSpaceProperty] =
                System.Text.Json.JsonSerializer.SerializeToElement(space.Id);
            authorization = await authorizations.CreateAsync(descriptor, ct);
        }
        identity.SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct));

        // All claims set so far are for the resource server. No identity token.
        identity.SetDestinations(static _ => [Destinations.AccessToken]);
        // No access-token destination for callback history.
        if (implicitCallback != null) identity.SetClaim(ExchangeInput.OwnerCallbackClaim, implicitCallback);

        await auditLog.RecordAsync(new AuditEvent(
            Action: AuditActions.OAuthConsentGranted,
            TargetType: "oauth_client",
            TargetId: consent.ClientId,
            SpaceId: space.Id,
            ActorType: AuditActorTypes.User,
            ActorId: owner.Value.Value.ToString()),
            required: true, ct);

        return Results.SignIn(
            new ClaimsPrincipal(identity),
            properties: null,
            authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Consent identity comes from the browser session cookie ONLY — mirrors
    /// PolymorphicAuthResolver's cookie branch (PolymorphicAuthResolver.cs:27-46) but
    /// deliberately WITHOUT its bearer fallback: a CLI token must never mint OAuth consent.
    /// </summary>
    internal static async Task<UserId?> ResolveCookieOwnerAsync(
        HttpContext ctx, ISessionService sessions, CancellationToken ct)
    {
        if (!ctx.Request.Cookies.TryGetValue(CanonicalSigninHandler.SessionCookieName, out var raw)
            || !Guid.TryParse(raw, out var sessionId))
            return null;
        var bumped = await sessions.ValidateAndBumpAsync(sessionId, ct);
        return bumped?.UserId;
    }

    internal static IResult RedirectToSignin(HttpContext ctx) =>
        Results.Redirect("/app/signin?returnUrl=" +
            Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString));

    /// <summary>OpenIddict-shaped error: a Forbid against the OpenIddict scheme becomes a
    /// standards-compliant error redirect to the (already-validated) redirect_uri.</summary>
    internal static IResult OpenIddictError(string error, string description) =>
        Results.Forbid(
            properties: new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    /// <summary>
    /// The full consent-request validation chain — run by GET (to render) AND re-run by POST
    /// (never trusting anything the page displayed). Order: scope policy (cheap, no I/O) →
    /// resource shape → Space resolution → ownership.
    /// </summary>
    internal static async Task<(IResult? Error, ConsentRequestContext? Context)> ValidateAsync(
        HttpContext ctx,
        OpenIddictRequest request,
        UserId owner,
        SpaceSlugService slugService,
        IMetadataRepository repository,
        IDbContextFactory<KoratDbContext> dbFactory,
        IOpenIddictApplicationManager applications,
        CliOptions cliOptions,
        CancellationToken ct,
        bool forPost = false, bool allowMemberChoice = false)
    {
        // SF-7: an MCP client MUST request korat:mcp, and MAY additionally request offline_access
        // — the standard refresh-token scope the real MCP SDKs (Claude Code, Cursor) auto-append
        // to the authorize request. We already grant offline_access SERVER-SIDE at sign-in (see
        // below), so honoring it in the request is consistent and issues nothing extra. Any OTHER
        // scope (openid/profile/email/…) is still rejected here. The client's scp: permissions
        // exclude identity scopes at the OpenIddict layer, but OpenIddict EXEMPTS openid AND
        // offline_access from that per-client check, so this semantic check is the real,
        // independent stop against identity-scope escalation (defense in depth — a future
        // misconfigured client must still be stopped). Regardless of the request, we only ever
        // ISSUE {korat:mcp, offline_access} with AccessToken-only destinations (below), so no
        // id_token / identity data is ever exposed.
        var scopes = request.GetScopes();
        if (scopes.IsDefaultOrEmpty
            || !scopes.Contains(KoratOAuthConstants.McpScope, StringComparer.Ordinal)
            || scopes.Any(s => !string.Equals(s, KoratOAuthConstants.McpScope, StringComparison.Ordinal)
                               && !string.Equals(s, Scopes.OfflineAccess, StringComparison.Ordinal)))
            return (OpenIddictError(Errors.InvalidScope,
                "Only the korat:mcp and offline_access scopes may be requested for the Korat MCP surface."), null);

        // RFC 8707: exactly one canonical resource; the shared address only changes
        // how the Space is chosen, never which resources the resulting token accepts.
        var resources = request.GetResources();
        if (resources.Length != 1)
            return (OpenIddictError(Errors.InvalidTarget, "Exactly one MCP resource must be requested."), null);

        var resource = resources[0];
        var origin = McpOAuthConnectActionBuilder.ResolveOrigin(cliOptions, ctx.Request);
        SpaceChoice? fixedSpace = null;
        IReadOnlyList<SpaceChoice> choices = [];
        if (string.Equals(resource, $"{origin}/mcp", StringComparison.Ordinal))
        {
            if (!forPost)
            {
                var userId = owner.Value.ToString("N");
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                choices = await db.Spaces.AsNoTracking()
                    .Where(s => s.OwnerUserId == userId)
                    .OrderBy(s => s.DisplayName).ThenBy(s => s.Id)
                    .Select(s => new SpaceChoice(s.Id, s.DisplayName))
                    .ToListAsync(ct);
                if (choices.Count == 0 && !allowMemberChoice)
                    return (OpenIddictError(Errors.AccessDenied, "No Space is available to authorize."), null);
            }
        }
        else
        {
            var prefix = $"{origin}/mcp/";
            if (!resource.StartsWith(prefix, StringComparison.Ordinal))
                return (OpenIddictError(Errors.InvalidTarget, "The resource must be this server's MCP URL."), null);
            var spaceSeg = resource[prefix.Length..];
            if (spaceSeg.Length == 0 || spaceSeg.Contains('/') || spaceSeg.Contains('?') || spaceSeg.Contains('#'))
                return (OpenIddictError(Errors.InvalidTarget, "The resource must be this server's MCP URL."), null);

            var spaceId = await slugService.ResolveSpaceSegmentAsync(spaceSeg, ct);
            if (spaceId is null)
                return (OpenIddictError(Errors.InvalidTarget, "Unknown resource."), null);
            fixedSpace = await GetOwnedSpaceAsync(repository, spaceId.Value, owner, ct);
            if (fixedSpace is null)
                return (OpenIddictError(Errors.AccessDenied, "You do not have access to this resource."), null);
        }

        var application = await applications.FindByClientIdAsync(request.ClientId!, ct)
            ?? throw new InvalidOperationException("The application details cannot be found."); // OpenIddict pre-validated client_id
        var clientDisplayName = await applications.GetDisplayNameAsync(application, ct) ?? request.ClientId!;

        // Plan-review SF-3: client_name (⇒ DisplayName above) is attacker-controlled for a
        // DCR-registered client (e.g. it can claim to be "Korat Official") — HTML-encoded at
        // render time so this is never XSS, but it IS full visual impersonation at the human
        // consent gate, the ONLY defense DCR has. The korat:dcr marker Properties stamped by
        // DcrEndpoints (Task 4) is the sole signal available: its PRESENCE means this client
        // walked in through open, unauthenticated registration rather than being pre-registered
        // by the operator, so the consent page renders an "unverified / auto-registered" badge.
        var properties = await applications.GetPropertiesAsync(application, ct);
        var isDcrClient = properties.ContainsKey(KoratOAuthConstants.DcrMarkerProperty);

        return (null, new ConsentRequestContext(
            fixedSpace, choices, resource, request.ClientId!,
            application, clientDisplayName, isDcrClient, scopes.Contains(Scopes.OfflineAccess, StringComparer.Ordinal)));
    }

    private static async Task<SpaceChoice?> GetOwnedSpaceAsync(
        IMetadataRepository repository, SpaceId spaceId, UserId owner, CancellationToken ct)
    {
        var space = await repository.GetSpaceAsync(spaceId, ct);
        return space is not null && space.OwnerUserId == owner
            ? new SpaceChoice(space.Id.Value, space.DisplayName)
            : null;
    }

    /// <summary>
    /// Minimal self-contained consent page. The form POSTs back to /connect/authorize with
    /// the original OAuth fields re-emitted as hidden inputs — OpenIddict reads a POST
    /// authorize request's parameters from the FORM body (verified grounding #11), so
    /// omitting them would make the POST an invalid_request. All interpolated values are
    /// HTML-encoded (client/space names are owner-controlled strings).
    /// </summary>
    internal static string RenderConsentPage(HttpContext ctx, ConsentRequestContext consent, string antiforgeryToken) =>
        RenderOwnerPage(ctx, consent, antiforgeryToken, null);

    internal static string HiddenFields(HttpContext ctx) =>
        string.Join("\n", ctx.Request.Query.Where(p => !MemberConsentWorkflow.IsFormField(p.Key)).Select(p =>
            $"<input type=\"hidden\" name=\"{WebUtility.HtmlEncode(p.Key)}\" value=\"{WebUtility.HtmlEncode(p.Value.ToString())}\" />"));

    internal static string RenderOwnerPage(HttpContext ctx, ConsentRequestContext consent, string antiforgeryToken, string? hint)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = ConsentPageCopy.For(language);
        var hiddenFields = HiddenFields(ctx);
        var token = WebUtility.HtmlEncode(antiforgeryToken);
        var client = WebUtility.HtmlEncode(consent.ClientDisplayName);
        var clientDisplay = $"<strong><bdi>{client}</bdi></strong>";
        var resource = $"<code>{WebUtility.HtmlEncode(consent.Resource)}</code>";
        const string scope = $"""<span class="scope">{KoratOAuthConstants.McpScope}</span>""";
        var accessRequest = consent.FixedSpace is { } fixedSpace
            ? string.Format(CultureInfo.InvariantCulture, copy.FixedRequest, clientDisplay,
                $"<strong><bdi>{WebUtility.HtmlEncode(fixedSpace.DisplayName)}</bdi></strong>", resource, scope)
            : string.Format(CultureInfo.InvariantCulture, copy.PickerRequest, clientDisplay, resource, scope);
        var picker = consent.FixedSpace is not null ? "" :
            $"<label for=\"korat-space\">{copy.SpaceLabel}</label><select id=\"korat-space\" name=\"korat_space\" required>"
            + (consent.Choices.Count > 1 ? $"<option value=\"\" selected disabled>{copy.SpacePlaceholder}</option>" : "")
            + string.Concat(consent.Choices.Select(s =>
                $"<option value=\"{WebUtility.HtmlEncode(s.Id)}\">{WebUtility.HtmlEncode(s.DisplayName)}</option>"))
            + "</select>";
        // SF-3: an "unverified / auto-registered" badge for DCR clients — the client_name above
        // is attacker-controlled, so this is the one signal the page can show that is NOT
        // spoofable by the client itself (it is derived from the korat:dcr marker property, set
        // server-side by DcrEndpoints at registration, never from request data).
        var dcrBadge = consent.IsDcrClient
            ? $"""<p class="dcr-badge"><span aria-hidden="true">⚠</span> {copy.UnverifiedWarning}</p>"""
            : "";
        var title = string.Format(CultureInfo.InvariantCulture, copy.Title, client);
        if (consent.FixedSpace is null && consent.Choices.Count == 0)
            return $$"""
                <!DOCTYPE html><html lang="{{language}}"><head><meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1"><title>{{title}}</title>
                <style>body { font: 1rem/1.6 system-ui; max-width: 32rem; margin: 3rem auto; padding: 0 1rem; overflow-wrap: anywhere; }</style>
                </head><body><main><h1>{{copy.Heading}}</h1>{{dcrBadge}}<p>{{clientDisplay}}</p>{{hint}}</main></body></html>
                """;
        return $$"""
            <!DOCTYPE html>
            <html lang="{{language}}">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}}</title>
            <style>
              body { font-family: system-ui, sans-serif; max-width: 32rem; margin: clamp(1rem, 8vw, 4rem) auto; padding: 0 1rem; }
              .card { border: 1px solid #ddd; border-radius: 8px; padding: clamp(1rem, 5vw, 1.5rem); overflow-wrap: anywhere; }
              .scope { font-family: monospace; background: #f4f4f4; padding: 0 .3rem; border-radius: 4px; }
              .dcr-badge { background: #fff4e5; border: 1px solid #e8a33d; border-radius: 6px; padding: .6rem .8rem; font-size: .9rem; }
              select { display: block; max-width: 100%; min-height: 2.75rem; margin-top: .4rem; padding: .4rem; font: inherit; }
              .actions { display: flex; flex-wrap: wrap; gap: .75rem; margin-top: 1.5rem; }
              button { min-height: 2.75rem; padding: .6rem 1.4rem; border-radius: 6px; border: 1px solid #888; cursor: pointer; font: inherit; }
              button[value="allow"] { background: #1a7f37; color: #fff; border-color: #1a7f37; }
              :focus-visible { outline: 2px solid #2559bd; outline-offset: 2px; }
            </style></head>
            <body><main class="card">
            <h1>{{copy.Heading}}</h1>
            {{dcrBadge}}
            {{hint}}
            <p>{{accessRequest}}</p>
            <p>{{copy.PermissionDetails}}</p>
            <form method="post" action="/connect/authorize">
            {{picker}}
            {{hiddenFields}}
            <input type="hidden" name="__RequestVerificationToken" value="{{token}}" />
            <div class="actions">
              <button type="submit" name="submit" value="allow">{{copy.Allow}}</button>
              <button type="submit" name="submit" value="deny" formnovalidate>{{copy.Deny}}</button>
            </div>
            </form>
            </main></body></html>
            """;
    }

    private sealed record ConsentPageCopy(
        string Title,
        string Heading,
        string FixedRequest,
        string PickerRequest,
        string PermissionDetails,
        string UnverifiedWarning,
        string SpaceLabel,
        string SpacePlaceholder,
        string Allow,
        string Deny)
    {
        public static ConsentPageCopy For(string language) => language switch
        {
            WebLanguage.Russian => new(
                Title: "Разрешить доступ для {0} — Korat",
                Heading: "Разрешение на доступ",
                FixedRequest: "{0} запрашивает доступ к MCP-инструментам пространства {1} ({2}) с разрешением {3}.",
                PickerRequest: "{0} запрашивает разрешение {2} на доступ к MCP-инструментам пространства, которое вы выберете ниже ({1}).",
                PermissionDetails: "Приложение сможет вызывать все MCP-инструменты в этом пространстве, к которым вы уже дали или дадите ему доступ. Приложение не получит доступ к вашей учётной записи Korat или данным о вашей личности.",
                UnverifiedWarning: "Непроверенное приложение. Оно зарегистрировано автоматически через открытую регистрацию клиентов (DCR) и не проходило ручную проверку Korat.",
                SpaceLabel: "Пространство",
                SpacePlaceholder: "Выберите пространство",
                Allow: "Разрешить",
                Deny: "Отклонить"),
            WebLanguage.Spanish => new(
                Title: "Autorizar a {0} — Korat",
                Heading: "Autorizar acceso",
                FixedRequest: "{0} solicita acceso a las herramientas MCP de tu espacio {1} ({2}) con el permiso {3}.",
                PickerRequest: "{0} solicita permiso {2} para acceder a las herramientas MCP del espacio que selecciones abajo ({1}).",
                PermissionDetails: "La aplicación podrá usar todas las herramientas MCP de este espacio a las que le hayas dado o le des acceso. No tendrá acceso a tu cuenta de Korat ni a tus datos de identidad.",
                UnverifiedWarning: "Aplicación sin verificar. Se registró automáticamente mediante el registro abierto de clientes (DCR). Korat no la revisó manualmente.",
                SpaceLabel: "Espacio",
                SpacePlaceholder: "Selecciona un espacio",
                Allow: "Permitir",
                Deny: "Denegar"),
            _ => new(
                Title: "Authorize {0} — Korat",
                Heading: "Authorize access",
                FixedRequest: "{0} is requesting access to the MCP tools of your Space {1} ({2}) with scope {3}.",
                PickerRequest: "{0} is requesting access to the MCP tools of the Space you select below ({1}) with scope {2}.",
                PermissionDetails: "It will be able to call every MCP tool you have granted (or later grant) to it in this Space. It will NOT get access to your Korat account or identity.",
                UnverifiedWarning: "Unverified · auto-registered via open client registration (DCR). This app was not manually reviewed by Korat.",
                SpaceLabel: "Space",
                SpacePlaceholder: "Select a Space",
                Allow: "Allow",
                Deny: "Deny"),
        };
    }
}
