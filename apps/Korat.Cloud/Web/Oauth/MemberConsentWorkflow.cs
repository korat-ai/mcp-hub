using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Cloud.Web.Oauth.KoratAuthorizeEndpoints;

namespace Korat.Cloud.Web.Oauth;

/// <summary>
/// A short-lived employee decision, never a source of OAuth credentials. OpenIddict
/// validates both requests before entry. Only the owner path may call SignIn.
/// </summary>
internal sealed class MemberConsentWorkflow(
    OrganizationSsoProof proof, OrganizationPublications publications,
    IDbContextFactory<KoratDbContext> factory, IDataProtectionProvider protection, TimeProvider time)
{
    internal sealed record Gate(bool SharingEnabled);
    internal const string EnabledKey = "Organizations:MemberConsentEnabled";
    private const string AttemptKey = "korat_member_attempt";
    private const string ChoiceKey = "korat_publication";
    private const string Confirm = "member_confirm";
    private const string Deny = "member_deny";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> FormOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "korat_space", "submit", "__RequestVerificationToken", AttemptKey, ChoiceKey
    };

    private sealed record Attempt(Guid Id, DateTimeOffset ExpiresAt, string Binding);
    private sealed record Option(Guid AttemptId, Guid PublicationId, string Fingerprint);
    private sealed record Registration(string Id, string Version);
    private readonly IDataProtector attempts = protection.CreateProtector("Korat.MemberConsent.Attempt.v1");
    private readonly IDataProtector options = protection.CreateProtector("Korat.MemberConsent.Option.v1");

    internal static bool Enabled(HttpContext ctx)
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<Gate>()?.SharingEnabled != true) return false;
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        return config.GetValue<bool>(EnabledKey) && OrganizationSsoProof.Configured(config);
    }

    internal static bool IsFormField(string key) => FormOnly.Contains(key);

    internal static bool IsMemberForm(IFormCollection form) =>
        form.ContainsKey(AttemptKey) || form.ContainsKey(ChoiceKey) ||
        form["submit"].Any(s => s is Confirm or Deny);

    internal static IResult Unavailable(HttpContext ctx, int status = StatusCodes.Status400BadRequest)
    {
        PrivateResponse(ctx);
        return Results.Content(MemberConsentPage.Result(ctx, false), "text/html; charset=utf-8", statusCode: status);
    }

    private static void PrivateResponse(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "private, no-store";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
    }

    internal async Task<IResult> ShowAsync(HttpContext ctx, UserId user, ConsentRequestContext consent,
        string antiforgeryToken, CancellationToken ct)
    {
        PrivateResponse(ctx);
        if (ctx.Request.Query.Keys.Any(IsFormField)) return Unavailable(ctx);
        var caller = await proof.ResolveAsync(ctx, ct);
        if (caller == null)
        {
            // A browser navigation from an external client may omit the Strict
            // organization cookie. Let the person retry from this origin or sign in.
            var target = ctx.Request.Path + ctx.Request.QueryString;
            var href = "/signin/korat?returnUrl=" +
                Uri.EscapeDataString(IsSafeReturnUrl.Check(target) ? target : "/app/catalog");
            var hint = MemberConsentPage.SignInHint(ctx, href);
            return Results.Content(RenderOwnerPage(ctx, consent, antiforgeryToken, hint), "text/html; charset=utf-8");
        }
        if (caller.Identity.User != user) return Unavailable(ctx, StatusCodes.Status403Forbidden);

        MemberConsentOptions available;
        try
        {
            available = await publications.ConsentOptionsAsync(caller, ct);
        }
        catch (SharingRejected)
        {
            return Unavailable(ctx, StatusCodes.Status403Forbidden);
        }

        if (available.Publications.Count == 0)
            return consent.Choices.Count == 0
                ? OpenIddictError(OpenIddict.Abstractions.OpenIddictConstants.Errors.AccessDenied, "No Space is available to authorize.")
                : Results.Content(RenderConsentPage(ctx, consent, antiforgeryToken), "text/html; charset=utf-8");

        var registration = await CurrentRegistrationAsync(consent, ct);
        var digest = RequestDigest(ctx.Request.Query);
        if (registration == null || digest == null) return Unavailable(ctx);
        var now = time.GetUtcNow();
        if (caller.ProofExpiresAt <= now) return Unavailable(ctx, StatusCodes.Status403Forbidden);
        var deadline = caller.ProofExpiresAt < now + Lifetime ? caller.ProofExpiresAt : now + Lifetime;
        var attempt = new Attempt(Guid.NewGuid(), deadline, Bind(caller, consent, registration, digest));
        var references = PublicationReferences(available.Publications.Select(p => p.Listing.Id));
        var rows = available.Publications
            .OrderBy(p => p.Listing.OrganizationName, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.SpaceName, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.Id)
            .Select(resource =>
            {
                var item = resource.Listing;
                var option = new Option(attempt.Id, item.Id, OrganizationPublications.ConsentFingerprint(resource));
                return new MemberConsentOption(options.Protect(JsonSerializer.Serialize(option)),
                    item.Name, item.OrganizationName, item.SpaceName, item.Mode, item.ApprovedAt, references[item.Id]);
            }).ToArray();
        var account = string.IsNullOrWhiteSpace(available.AccountName)
            ? user.Value.ToString("N") : $"{available.AccountName} · {user.Value.ToString("N")[..8]}";
        var offer = new MemberConsentOffer(attempts.Protect(JsonSerializer.Serialize(attempt)), account, rows);
        return Results.Content(MemberConsentPage.Render(ctx, consent, offer, HiddenFields(ctx), antiforgeryToken),
            "text/html; charset=utf-8");
    }

    // Keep the usual short reference readable on narrow screens. When two
    // listings share a prefix, show both complete references for comparison.
    internal static Dictionary<Guid, string> PublicationReferences(IEnumerable<Guid> ids)
    {
        var references = new Dictionary<Guid, string>();
        foreach (var group in ids.GroupBy(id => id.ToString("N")[..8]))
        {
            var unique = group.Count() == 1;
            foreach (var id in group) references.Add(id, unique ? group.Key : id.ToString("N"));
        }
        return references;
    }

    internal async Task<IResult> DecideAsync(HttpContext ctx, UserId user, ConsentRequestContext consent,
        IFormCollection form, CancellationToken ct)
    {
        PrivateResponse(ctx);
        if (ctx.Request.QueryString.HasValue || consent.FixedSpace != null || form.ContainsKey("korat_space") ||
            form["submit"].Count != 1 || form["submit"][0] is not (Confirm or Deny) ||
            form[AttemptKey].Count != 1 || form[ChoiceKey].Count > 1 ||
            Read<Attempt>(attempts, form[AttemptKey][0]) is not { } attempt ||
            attempt.ExpiresAt <= time.GetUtcNow())
            return Unavailable(ctx);

        var confirm = form["submit"][0] == Confirm;
        Option? selected = null;
        if (form.ContainsKey(ChoiceKey))
        {
            selected = Read<Option>(options, form[ChoiceKey][0]);
            if (selected == null || selected.AttemptId != attempt.Id) return Unavailable(ctx);
        }
        if (confirm && selected == null) return Unavailable(ctx);

        var caller = await proof.ResolveAsync(ctx, ct);
        if (caller == null || caller.Identity.User != user) return Unavailable(ctx, StatusCodes.Status403Forbidden);
        var registration = await CurrentRegistrationAsync(consent, ct);
        var digest = RequestDigest(form);
        if (registration == null || digest == null || attempt.Binding != Bind(caller, consent, registration, digest))
            return Unavailable(ctx, StatusCodes.Status403Forbidden);

        try
        {
            var command = new MemberConsentCommand(attempt.Id, attempt.ExpiresAt, registration.Id, consent.ClientId,
                digest, registration.Version, confirm ? selected!.PublicationId : null, confirm ? selected!.Fingerprint : null);
            await publications.DecideConsentAsync(caller, command, ct);
        }
        catch (SharingRejected rejection)
        {
            return Unavailable(ctx, rejection.Reason == SharingFailure.Unauthenticated
                ? StatusCodes.Status403Forbidden : StatusCodes.Status409Conflict);
        }

        if (!confirm)
            return OpenIddictError(OpenIddict.Abstractions.OpenIddictConstants.Errors.AccessDenied, "The user denied the authorization request.");

        // The owner has granted nothing. Never send a successful OAuth redirect
        // until exchange, admission and delivery support member authorization.
        return Results.Content(MemberConsentPage.Result(ctx, true), "text/html; charset=utf-8");
    }

    private async Task<Registration?> CurrentRegistrationAsync(ConsentRequestContext consent, CancellationToken ct)
    {
        // Cross-check OpenIddict's potentially cached object with the live
        // registration. The write transaction pins this same version.
        if (consent.Application is not OpenIddictEntityFrameworkCoreApplication application ||
            string.IsNullOrEmpty(application.Id) || string.IsNullOrEmpty(application.ConcurrencyToken)) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        var current = await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking()
            .AnyAsync(a => a.Id == application.Id && a.ClientId == consent.ClientId &&
                           a.ConcurrencyToken == application.ConcurrencyToken, ct);
        return current ? new(application.Id, application.ConcurrencyToken) : null;
    }

    private static T? Read<T>(IDataProtector protector, string? value) where T : class
    {
        if (value is not { Length: > 0 and <= 4096 }) return null;
        try { return JsonSerializer.Deserialize<T>(protector.Unprotect(value)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    // Match the entire OAuth request, including state, redirect, scope,
    // resource and PKCE. Form order and presentation language are immaterial.
    private static string? RequestDigest(IEnumerable<KeyValuePair<string, StringValues>> fields)
    {
        var parameters = fields.Where(p => !IsFormField(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
        return parameters.Any(p => p.Value.Count != 1)
            ? null : Digest(parameters.Select(p => new[] { p.Key, p.Value[0] }));
    }

    private static string Bind(SharingActor caller, ConsentRequestContext consent, Registration registration, string requestDigest) =>
        Digest(new
        {
            caller.Identity.User.Value, caller.LoginId, caller.SessionId, caller.ProofExpiresAt,
            caller.Identity.Issuer, caller.Identity.Subject, registration, consent.ClientId,
            consent.ClientDisplayName, consent.IsDcrClient, consent.Resource, requestDigest
        });

    private static string Digest<T>(T data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
}
