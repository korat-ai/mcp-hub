using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Cloud.Web.Oauth.KoratAuthorizeEndpoints;

namespace Korat.Cloud.Web.Oauth;

// A callback number is local to a specific registration version. It lets
// two people compare otherwise identical requests without publishing URLs.
internal static class MemberRequestCallback
{
    public static string Digest(string uri) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri)));

    public static bool TryMatch(string registered, string digest, out int? number)
    {
        number = null;
        try
        {
            var redirects = JsonSerializer.Deserialize<string[]>(registered);
            if (redirects is null || redirects.Any(string.IsNullOrWhiteSpace)) return false;
            var index = Array.FindIndex(redirects, uri => Digest(uri) == digest);
            if (index < 0) return false;
            if (redirects.Length > 1) number = index + 1;
            return true;
        }
        catch (JsonException) { return false; }
    }
}

/// <summary>
/// OpenIddict validates both requests before entry. Confirmation is offered
/// only when a separate issuer is registered and the request is eligible.
/// </summary>
internal sealed partial class MemberConsentWorkflow(
    OrganizationSsoProof proof, OrganizationPublications publications, MemberConsentCommands saveConsent,
    IDbContextFactory<KoratDbContext> factory, IDataProtectionProvider protection, TimeProvider time)
{
    internal sealed record Gate(bool SharingEnabled);
    internal const string EnabledKey = "Organizations:MemberConsentEnabled";
    internal const string RequestsEnabledKey = "Organizations:MemberRequestsEnabled";
    private const string AttemptKey = "korat_member_attempt";
    private const string ChoiceKey = "korat_publication";
    private const string Confirm = "member_confirm";
    private const string Request = "member_request";
    private const string Deny = "member_deny";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> FormOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "korat_space", "submit", "__RequestVerificationToken", AttemptKey, ChoiceKey, ActivationKey
    };

    private sealed record Attempt(Guid Id, DateTimeOffset ExpiresAt, string Binding);
    private sealed record Option(Guid AttemptId, Guid PublicationId, string Fingerprint);
    private sealed record Registration(string Id, string Version);
    private readonly IDataProtector attempts = protection.CreateProtector("Korat.MemberConsent.Attempt.v1");
    private readonly IDataProtector requests = protection.CreateProtector("Korat.MemberConsent.ServiceRequest.v1");
    private readonly IDataProtector options = protection.CreateProtector("Korat.MemberConsent.Option.v1");

    internal static bool Enabled(HttpContext ctx)
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<Gate>()?.SharingEnabled != true) return false;
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        return config.GetValue<bool>(EnabledKey) && OrganizationSsoProof.Configured(config);
    }

    internal static bool IsFormField(string key) => FormOnly.Contains(key);

    internal static bool IsMemberForm(IFormCollection form) =>
        form.ContainsKey(AttemptKey) || form.ContainsKey(ChoiceKey) || form.ContainsKey(ActivationKey) ||
        form["submit"].Any(s => s is Confirm or Request or Deny or Activate);

    // The trial pins one literal callback. A valid OAuth request can still
    // have a temporary loopback port or an inferred redirect URI. Preserve
    // the receipt-only path in those cases, including for a Space owner.
    internal static MemberRequestMode RequestMode(bool enabled, ConsentRequestContext consent, string? redirect) =>
        RequestMode(enabled, consent, redirect, out _);

    private static MemberRequestMode RequestMode(bool enabled, ConsentRequestContext consent, string? redirect,
        out int? callbackNumber)
    {
        callbackNumber = null;
        if (!enabled) return MemberRequestMode.Disabled;
        if (consent.IsDcrClient || string.IsNullOrWhiteSpace(redirect) ||
            consent.Application is not OpenIddictEntityFrameworkCoreApplication
            { ClientType: OpenIddictConstants.ClientTypes.Public, RedirectUris: { } registered })
            return MemberRequestMode.ReceiptOnly;
        return MemberRequestCallback.TryMatch(registered, MemberRequestCallback.Digest(redirect), out callbackNumber)
            ? MemberRequestMode.Available : MemberRequestMode.ReceiptOnly;
    }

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
            ctx.RequestServices.GetService<WorkAppReturn>()?.RecordStart(ctx);
            var target = ctx.Request.Path + ctx.Request.QueryString;
            var href = "/signin/korat?returnUrl=" +
                Uri.EscapeDataString(IsSafeReturnUrl.Check(target) ? target : "/app/catalog");
            var hint = MemberConsentPage.SignInHint(ctx, href);
            return Results.Content(RenderOwnerPage(ctx, consent, antiforgeryToken, hint), "text/html; charset=utf-8");
        }
        if (caller.Identity.User != user) return Unavailable(ctx, StatusCodes.Status403Forbidden);

        // A restart carries fresh OAuth state and PKCE. Only the durable
        // service intent and the exact registration identify a prior request.
        var redirect = ctx.Request.Query["redirect_uri"];
        var mode = RequestMode(ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(RequestsEnabledKey),
            consent, redirect, out var callbackNumber);
        var preview = mode == MemberRequestMode.Available;
        MemberRequestLookup? lookup = null;
        if (preview)
        {
            if (consent.Application is not OpenIddictEntityFrameworkCoreApplication
                { Id: { Length: > 0 } id, ConcurrencyToken: { Length: > 0 } version } ||
                ServiceIntent(consent, redirect) is not { } intent)
                return Unavailable(ctx);
            lookup = new(id, consent.ClientId, version, intent);
        }

        MemberConsentOptions available;
        try
        {
            available = await publications.ConsentOptionsAsync(caller, ct, lookup);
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
        if (preview && available.Publications.Any(p => p.OwnerId == Guid.Empty || p.Listing.Revision == Guid.Empty))
            return Unavailable(ctx);

        var activation = preview
            ? await ActivationOptionsAsync(ctx, available, user, registration, digest, ct)
            : null;
        var references = PublicationReferences(available.Publications.Select(p => p.Listing.Id));
        var revisions = preview ? PublicationReferences(available.Publications.Select(p => p.Listing.Revision)) : null;
        var people = preview ? PublicationReferences(available.Publications.Select(p => p.OwnerId).Append(user.Value)) : null;
        var rows = available.Publications
            .OrderBy(p => p.Listing.OrganizationName, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.SpaceName, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Listing.Id)
            .Select(resource =>
            {
                var item = resource.Listing;
                // An existing request can never be resubmitted as a new request.
                // The optional confirmation has its own purpose and approved version.
                var match = available.Matches.GetValueOrDefault(item.Id);
                var key = match == null ? options.Protect(JsonSerializer.Serialize(
                    new Option(attempt.Id, item.Id, OrganizationPublications.ConsentFingerprint(resource)))) : null;
                return new MemberConsentOption(key,
                    item.Name, item.OrganizationName, item.SpaceName, item.Mode, item.ApprovedAt, references[item.Id],
                    people == null ? null : Person(resource.OwnerName, people[resource.OwnerId]), revisions?[item.Revision],
                    match == null ? null : ExistingRequest(activation, match, resource, attempt));
            }).ToArray();
        var account = Person(available.AccountName, people?[user.Value] ??
            (string.IsNullOrWhiteSpace(available.AccountName) ? user.Value.ToString("N") : user.Value.ToString("N")[..8]));
        var protector = preview ? requests : attempts;
        var payload = JsonSerializer.Serialize(attempt);
        // Only the shared entry connects its app to every service in the list.
        var entry = ctx.RequestServices.GetService<MemberEntryPilot>();
        var connects = activation != null && lookup != null &&
            (entry == null || entry.Accepts(consent.ClientId, lookup.Intent.RedirectDigest));
        var offer = new MemberConsentOffer(protector.Protect(payload), account, rows, mode, callbackNumber,
            rows.Any(row => row.Existing?.ActivationKey != null) ? activationAttempts.Protect(payload) : null,
            CanReturnToConnect: connects, ScopedPilot: entry != null && (!connects || entry.FixedPublication != null));
        var page = MemberConsentPage.Render(ctx, consent, offer, HiddenFields(ctx), antiforgeryToken);
        // Registration I/O and rendering may cross a deadline. Never turn
        // a timed-out read into an implicit invitation to submit again.
        var renderedAt = time.GetUtcNow();
        if (caller.ProofExpiresAt <= renderedAt) return Unavailable(ctx, StatusCodes.Status403Forbidden);
        if (deadline <= renderedAt || renderedAt < now || !available.IsCurrent(renderedAt))
            return Unavailable(ctx);
        return Results.Content(page, "text/html; charset=utf-8");
    }

    private static MemberRequestIntent? ServiceIntent(ConsentRequestContext consent, StringValues redirect) =>
        redirect.Count == 1 && !string.IsNullOrWhiteSpace(redirect[0])
            ? new(consent.Resource, MemberRequestCallback.Digest(redirect[0]!), consent.RequestsOfflineAccess)
            : null;

    private static string Person(string? name, string reference) =>
        string.IsNullOrWhiteSpace(name) ? reference : $"{name} · {reference}";

    // Keep the usual short reference readable on narrow screens. When two
    // listings share a prefix, show both complete references for comparison.
    internal static Dictionary<Guid, string> PublicationReferences(IEnumerable<Guid> ids)
    {
        var references = new Dictionary<Guid, string>();
        foreach (var group in ids.Distinct().GroupBy(id => id.ToString("N")[..8]))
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
        // Choose a purpose from server policy on both legs. Changing the submit
        // button or enabling the trial cannot upgrade a receipt into a request.
        var mode = RequestMode(ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(RequestsEnabledKey),
            consent, form["redirect_uri"]);
        var preview = mode == MemberRequestMode.Available;
        if (ctx.Request.QueryString.HasValue || consent.FixedSpace != null || form.ContainsKey("korat_space") ||
            form["submit"].Count != 1 || form[AttemptKey].Count != 1 || form[ChoiceKey].Count > 1)
            return Unavailable(ctx);

        var action = form["submit"][0];
        var activate = action == Activate;
        if (activate != form.ContainsKey(ActivationKey) ||
            activate && (!preview || form.ContainsKey(ChoiceKey) || form[ActivationKey].Count != 1) ||
            !activate && action != Deny && action != (preview ? Request : Confirm))
            return Unavailable(ctx);
        var protector = activate ? activationAttempts : preview ? requests : attempts;
        if (Read<Attempt>(protector, form[AttemptKey][0]) is not { } attempt ||
            attempt.ExpiresAt <= time.GetUtcNow())
            return Unavailable(ctx);

        var confirm = action != Deny;
        var send = action == Request;
        Option? selected = null;
        if (form.ContainsKey(ChoiceKey))
        {
            selected = Read<Option>(options, form[ChoiceKey][0]);
            if (selected == null || selected.AttemptId != attempt.Id) return Unavailable(ctx);
        }
        if (confirm && !activate && selected == null) return Unavailable(ctx);

        var caller = await proof.ResolveAsync(ctx, ct);
        if (caller == null || caller.Identity.User != user) return Unavailable(ctx, StatusCodes.Status403Forbidden);
        var registration = await CurrentRegistrationAsync(consent, ct);
        var digest = RequestDigest(form);
        if (registration == null || digest == null || attempt.Binding != Bind(caller, consent, registration, digest))
            return Unavailable(ctx, StatusCodes.Status403Forbidden);

        if (activate)
            return ConfirmActivation(ctx, form, caller, consent, registration, digest, attempt);

        MemberRequestIntent? intent = null;
        if (send)
        {
            // OpenIddict validated the original URI. The digest above requires
            // exactly the same parameter on POST. Never persist the URI itself.
            intent = ServiceIntent(consent, form["redirect_uri"]);
            if (intent == null) return Unavailable(ctx);
        }

        bool eligible;
        try
        {
            var command = new MemberConsentCommand(attempt.Id, attempt.ExpiresAt, registration.Id, consent.ClientId,
                digest, registration.Version, confirm ? selected!.PublicationId : null, confirm ? selected!.Fingerprint : null,
                intent, ProofFor(ctx.GetOpenIddictServerRequest(), caller.Identity.User.Value, registration.Id));
            eligible = await saveConsent(caller, command, ctx, ct);
        }
        catch (SharingRejected rejection)
        {
            if (rejection.Reason == SharingFailure.Busy)
                return send || !confirm
                    ? Results.Content(MemberConsentPage.UncertainResult(ctx, send), "text/html; charset=utf-8",
                        statusCode: StatusCodes.Status503ServiceUnavailable)
                    : Unavailable(ctx, StatusCodes.Status503ServiceUnavailable);
            if (send && rejection.Reason == SharingFailure.Conflict)
                return Results.Content(MemberConsentPage.RequestResult(ctx, false), "text/html; charset=utf-8",
                    statusCode: StatusCodes.Status409Conflict);
            return Unavailable(ctx, rejection.Reason == SharingFailure.Unauthenticated
                ? StatusCodes.Status403Forbidden : StatusCodes.Status409Conflict);
        }

        if (!confirm)
            return OpenIddictError(OpenIddict.Abstractions.OpenIddictConstants.Errors.AccessDenied, "The user denied the authorization request.");

        // The owner has granted nothing. Never send a successful OAuth redirect
        // until exchange, admission and delivery support member authorization.
        var canReturn = send && eligible && ctx.RequestServices.GetService<MemberAuthorizationIssuer>() != null &&
            CanActivate(ctx.GetOpenIddictServerRequest());
        return Results.Content(send ? MemberConsentPage.RequestResult(ctx, true, canReturn) : MemberConsentPage.Result(ctx, true),
            "text/html; charset=utf-8");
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
    internal static string? RequestDigest(IEnumerable<KeyValuePair<string, StringValues>> fields)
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
