using System.Globalization;
using System.Net;
using Korat.Cloud.Web.Auth.Security;

namespace Korat.Cloud.Web.Oauth;

internal enum MemberRequestMode { Disabled, ReceiptOnly, Available }

internal sealed record ExistingMemberRequest(
    bool Approved, DateTimeOffset ExpiresAt, string? ActivationKey = null, bool Consumed = false);

internal sealed record MemberConsentOption(
    string? Key, string Name, string OrganizationName, string SpaceName, string Mode,
    DateTimeOffset ApprovedAt, string Reference, string? Owner = null, string? Revision = null,
    ExistingMemberRequest? Existing = null);

internal sealed record MemberConsentOffer(
    string Attempt, string Account, IReadOnlyList<MemberConsentOption> Options,
    MemberRequestMode RequestMode = MemberRequestMode.Disabled, int? CallbackNumber = null,
    string? ActivationAttempt = null, bool CanReturnToConnect = false, bool ScopedPilot = false);

internal static class MemberConsentPage
{
    public static string Render(
        HttpContext ctx, KoratAuthorizeEndpoints.ConsentRequestContext consent,
        MemberConsentOffer offer, string hiddenFields, string antiforgeryToken)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = Copy.For(language);
        var request = RequestCopy.For(language);
        var requestAvailable = offer.RequestMode == MemberRequestMode.Available && !consent.IsDcrClient;
        if ((requestAvailable && offer.Options.Count == 0) || offer.Options.Any(option =>
                !IsValidOption(option, requestAvailable)))
            return Result(ctx, false);

        var culture = CultureInfo.GetCultureInfo(language);
        var csrfField = Hidden("__RequestVerificationToken", antiforgeryToken);
        var publications = new List<string>();
        var existingRequests = new List<string>();
        var returning = ExistingRequestCopy.For(language);
        var activationCopy = ActivationCopy.For(language);
        var activationAttempt = requestAvailable && !string.IsNullOrWhiteSpace(offer.ActivationAttempt) &&
            !string.Equals(offer.ActivationAttempt, offer.Attempt, StringComparison.Ordinal) ? offer.ActivationAttempt : null;
        var uniqueActivationKeys = activationAttempt is null ? null : offer.Options
            .Select(option => option.Existing?.ActivationKey)
            .OfType<string>()
            .GroupBy(key => key, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var hasActivation = false;
        for (var index = 0; index < offer.Options.Count; index++)
        {
            var option = offer.Options[index];
            var activation = "";
            if (activationAttempt is not null &&
                option.Existing is { Approved: true, Consumed: false, ActivationKey: { } key } &&
                !string.IsNullOrWhiteSpace(key) && uniqueActivationKeys!.Contains(key))
            {
                activation = ActivationForm(index, consent, offer.Account, copy, activationCopy, hiddenFields, csrfField,
                    activationAttempt, key);
                hasActivation = true;
            }
            var row = Publication(option, index, culture, copy, requestAvailable ? request : null, returning,
                activationCopy, activation);
            (option.Existing is null ? publications : existingRequests).Add(row);
        }

        var scopeNote = hasActivation || offer.Options.Any(o => o.Existing?.Consumed == true)
            ? activationCopy.SingleService : copy.RequestedScopesNote;
        var hasExisting = existingRequests.Count > 0;
        var showChoices = !hasExisting || publications.Count > 0;
        var existing = hasExisting ? ExistingRequests(existingRequests, returning, request.Catalog) : "";
        // The selection can include services outside a scoped pilot. Only the
        // receipt, after the user has picked a service, can describe the next step.
        var requestChoices = offer.ScopedPilot
            ? request with { Effect = request.CatalogEffect }
            : hasActivation || offer.CanReturnToConnect
                ? request with { Effect = activationCopy.RequestEffect } : request;
        var choices = showChoices
            ? PublicationChoices(publications, hasExisting ? returning.ChooseAnother : copy.ChoosePublication,
                copy, requestAvailable ? requestChoices : null)
            : "";
        var submit = showChoices ? $$"""
            <button type="submit" name="submit" value="{{(requestAvailable ? "member_request" : "member_confirm")}}" class="primary" aria-describedby="member-effect">{{(requestAvailable ? request.Send : copy.Save)}}</button>
            """ : "";
        var cancelLabel = hasExisting ? returning.CancelAttempt : copy.Cancel;
        var cancelDescription = hasExisting ? " aria-describedby=\"request-cancel-note\"" : "";
        var warning = consent.IsDcrClient ? copy.Unverified : "";
        if (!requestAvailable && offer.RequestMode != MemberRequestMode.Disabled)
            warning = $"{warning} {request.RegisteredOnly}".TrimStart();
        var notice = warning.Length == 0 ? "" : $"""<p class="warning">{warning}</p>""";
        var callbackNumber = offer.CallbackNumber ?? (hasActivation ? 1 : (int?)null);
        var callback = requestAvailable && callbackNumber is { } number
            ? $$"""<div id="callback-number"><dt>{{request.CallbackNumber}}</dt><dd>{{number}}</dd></div>"""
            : "";
        var requestedScopes = consent.RequestsOfflineAccess
            ? $"""<code>{KoratOAuthConstants.McpScope}</code>, <code>offline_access</code>"""
            : $"""<code>{KoratOAuthConstants.McpScope}</code>""";
        var owned = consent.Choices.Count > 0
            ? OwnedForm(consent, copy, hiddenFields, csrfField)
            : "";

        return Document(language, copy.Heading, $$"""
            <h1>{{copy.Heading}}</h1>
            <p class="lede">{{copy.Intro}}</p>
            <section class="context" aria-label="{{Encode(copy.RequestDetails)}}">
              {{notice}}
              <dl class="identity">
                <div class="application"><dt>{{copy.Application}}</dt><dd><bdi>{{Encode(consent.ClientDisplayName)}}</bdi></dd></div>
                <div><dt>{{copy.Account}}</dt><dd><bdi>{{Encode(offer.Account)}}</bdi></dd></div>
                <div id="registration-ref"><dt>{{copy.ClientId}}</dt><dd><bdi>{{Encode(consent.ClientId)}}</bdi></dd></div>
                {{callback}}
                <div class="request-field"><dt>{{copy.RequestedScopes}}</dt><dd>{{requestedScopes}}</dd></div>
                <div class="request-field"><dt>{{copy.Resource}}</dt><dd><code><bdi>{{Encode(consent.Resource)}}</bdi></code></dd></div>
              </dl>
              <p id="request-permissions-note">{{scopeNote}}</p>
            </section>
            {{existing}}
            <form id="member-consent" method="post" action="/connect/authorize" autocomplete="off">
              {{hiddenFields}}
              {{csrfField}}
              {{Hidden("korat_member_attempt", offer.Attempt)}}
              {{choices}}
              <div class="actions">
                {{submit}}
                <button type="submit" name="submit" value="member_deny" formnovalidate{{cancelDescription}}>{{cancelLabel}}</button>
              </div>
            </form>
            {{owned}}
            """);
    }

    private static bool IsValidOption(MemberConsentOption option, bool requestAvailable)
    {
        if (requestAvailable && (string.IsNullOrWhiteSpace(option.Owner) || string.IsNullOrWhiteSpace(option.Revision)))
            return false;

        return option.Existing is null
            ? !string.IsNullOrWhiteSpace(option.Key)
            : requestAvailable && option.Key is null && !string.IsNullOrWhiteSpace(option.Reference);
    }

    public static string Result(HttpContext ctx, bool recorded)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = Copy.For(language);
        var (heading, body) = recorded
            ? (copy.SavedHeading, copy.SavedBody)
            : (copy.UnavailableHeading, copy.UnavailableBody);
        return Document(language, heading, $"<h1>{heading}</h1><p class=\"lede\">{body}</p>");
    }

    public static string RequestResult(HttpContext ctx, bool sent, bool canReturnToConnect = false)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = RequestCopy.For(language);
        var heading = sent ? copy.Sent : copy.Conflict;
        var pending = canReturnToConnect ? ActivationCopy.For(language).RequestEffect : copy.Pending;
        return Document(language, heading, $$"""
            <h1>{{heading}}</h1>
            <p class="lede">{{(sent ? pending : copy.CheckBeforeRetry)}}</p>
            <p class="actions"><a href="/app/catalog">{{copy.Catalog}}</a></p>
            """);
    }

    // A lost callback and an uncertain commit look the same to the browser.
    // Never claim success or failure here or invite a blind form resubmission.
    public static string CheckConnection(HttpContext ctx)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = ActivationCopy.For(language);
        return Document(language, copy.CheckHeading, $$"""
            <h1>{{copy.CheckHeading}}</h1>
            <p class="lede">{{copy.CheckBeforeRetry}}</p>
            <p class="actions"><a href="/app/catalog">{{RequestCopy.For(language).Catalog}}</a></p>
            """);
    }

    public static string SignInHint(HttpContext ctx, string href)
    {
        const string prefix = "/signin/korat?returnUrl=";
        if (!href.StartsWith(prefix, StringComparison.Ordinal))
            return "";

        var target = href[prefix.Length..];
        if (target.Contains('&') || target.Contains('#') ||
            !IsSafeReturnUrl.Check(Uri.UnescapeDataString(target)))
            return "";

        var copy = Copy.For(WebLanguage.Resolve(ctx.Request));
        var retryUrl = $"{ctx.Request.Path}{ctx.Request.QueryString}";
        var retry = ctx.Request.Path == "/connect/authorize"
            && !ctx.Request.Query.Keys.Any(MemberConsentWorkflow.IsFormField)
            && IsSafeReturnUrl.Check(retryUrl)
            ? $"""<a href="{Encode(retryUrl)}">{copy.Recheck}</a>. """
            : "";
        return $"""<p>{retry}<a href="{Encode(href)}">{copy.SignIn}</a> {copy.SignInReason}</p>""";
    }

    private static string ExistingRequests(List<string> rows, ExistingRequestCopy copy, string catalog) => $$"""
        <section class="existing-requests" aria-labelledby="existing-requests-heading">
          <h2 id="existing-requests-heading">{{copy.Heading}}</h2>
          <ul class="options" role="list">{{string.Concat(rows)}}</ul>
          <p id="request-cancel-note">{{copy.CancelNote}}</p>
          <p>{{copy.CatalogNote}} <a href="/app/catalog">{{catalog}}</a></p>
        </section>
        """;

    private static string PublicationChoices(List<string> rows, string legend, Copy copy, RequestCopy? request) => $$"""
        <fieldset aria-describedby="publication-hint request-permissions-note">
          <legend>{{legend}}</legend>
          <p id="publication-hint" class="hint">{{request?.ChoiceHint ?? copy.ChoiceHint}}</p>
          <div class="options">{{string.Concat(rows)}}</div>
        </fieldset>
        <div id="member-effect" class="effect">
          <p><strong>{{request?.Summary ?? copy.MemberEffect}}</strong></p>
          <p>{{request?.Effect ?? copy.OwnerApproval}}</p>
        </div>
        """;

    private static string Publication(MemberConsentOption option, int index, CultureInfo culture, Copy copy,
        RequestCopy? request, ExistingRequestCopy returning, ActivationCopy activationCopy, string activation)
    {
        var mode = option.Mode switch
        {
            "anonymousHttp" => copy.AnonymousHttp,
            "localProfile" => copy.LocalProfile,
            _ => copy.UnknownMode,
        };
        var id = $"publication-{index}";
        var publicationApproval = option.Existing is null ? copy.Approved : returning.PublicationApproved;
        var approver = request is null ? "" : $$"""
                <span id="{{id}}-owner">{{request.Owner}} <bdi>{{Encode(option.Owner!)}}</bdi></span>
                <span id="{{id}}-revision">{{request.Revision}} <code><bdi>{{Encode(option.Revision!)}}</bdi></code></span>
            """;
        var details = $$"""
              <span class="option-details">
                <bdi id="{{id}}-name" class="publication-name">{{Encode(option.Name)}}</bdi>
                <span id="{{id}}-org">{{copy.Organization}} <bdi>{{Encode(option.OrganizationName)}}</bdi></span>
                <span id="{{id}}-space">{{copy.Space}} <bdi>{{Encode(option.SpaceName)}}</bdi></span>
                {{approver}}
                <span id="{{id}}-time">{{publicationApproval}} {{UtcTime(option.ApprovedAt, culture)}}</span>
                <span id="{{id}}-mode">{{mode}}</span>
                <span id="{{id}}-ref">{{copy.Reference}} <code><bdi>{{Encode(option.Reference)}}</bdi></code></span>
              </span>
            """;
        if (option.Existing is { } existing)
        {
            var consumed = existing is { Approved: true, Consumed: true };
            var status = consumed ? "consumed" : existing.Approved ? "approved" : "pending";
            var statusText = consumed ? activationCopy.Consumed : activation.Length > 0 ? activationCopy.Ready
                : existing.Approved ? returning.Approved : returning.Pending;
            var expiryId = activation.Length > 0 ? $" id=\"{id}-expiry\"" : "";
            var checkApp = consumed ? $"""<p class="request-expiry">{activationCopy.CheckApp}</p>""" : "";
            return $$"""
                <li class="existing-request" data-request-status="{{status}}">
                  {{details}}
                  <p class="request-status"><strong>{{statusText}}</strong></p>
                  <p class="request-expiry"{{expiryId}}>{{returning.Expires}} {{UtcTime(existing.ExpiresAt, culture, requestExpiry: true)}}</p>
                  {{activation}}
                  {{checkApp}}
                </li>
                """;
        }

        var previewIds = request is null ? "" : $" {id}-owner {id}-revision";
        return $$"""
            <label class="option">
              <input type="radio" name="korat_publication" value="{{Encode(option.Key!)}}" required
                aria-labelledby="{{id}}-name {{id}}-org {{id}}-space {{id}}-ref{{previewIds}}"
                aria-describedby="{{id}}-time {{id}}-mode">
              {{details}}
            </label>
            """;
    }

    private static string ActivationForm(int index, KoratAuthorizeEndpoints.ConsentRequestContext consent, string account,
        Copy copy, ActivationCopy activation, string hiddenFields, string csrfField, string attempt, string key)
    {
        var id = $"publication-{index}";
        var offlineId = consent.RequestsOfflineAccess ? $" {id}-offline" : "";
        var offline = consent.RequestsOfflineAccess
            ? $$"""<p class="activation-offline" id="{{id}}-offline">{{activation.Offline}}</p>"""
            : "";
        return $$"""
            <form id="{{id}}-activation" class="activation" method="post" action="/connect/authorize" autocomplete="off">
              {{hiddenFields}}
              {{csrfField}}
              {{Hidden("korat_member_attempt", attempt)}}
              {{Hidden("korat_activation", key)}}
              <dl class="activation-identity" id="{{id}}-identity">
                <div><dt>{{copy.Application}}</dt><dd><bdi>{{Encode(consent.ClientDisplayName)}}</bdi></dd></div>
                <div><dt>{{copy.Account}}</dt><dd><bdi>{{Encode(account)}}</bdi></dd></div>
              </dl>
              <p id="{{id}}-effect">{{activation.Effect}}</p>
              {{offline}}
              <div class="actions">
                <button type="submit" name="submit" value="member_activate" class="primary"
                  aria-labelledby="{{id}}-connect {{id}}-name {{id}}-org {{id}}-space {{id}}-ref"
                  aria-describedby="{{id}}-identity {{id}}-expiry {{id}}-effect{{offlineId}}"><span id="{{id}}-connect">{{activation.Connect}}</span></button>
              </div>
            </form>
            """;
    }

    private static string UtcTime(DateTimeOffset instant, CultureInfo culture, bool requestExpiry = false)
    {
        var utc = instant.UtcDateTime;
        var timestamp = utc.ToString("O", CultureInfo.InvariantCulture);
        var visibleDate = utc.ToString("dd MMM yyyy, HH:mm:ss 'UTC'", culture);
        var marker = requestExpiry ? " data-request-expiry" : "";
        return $"""<time datetime="{timestamp}"{marker}>{visibleDate}</time>""";
    }

    private static string OwnedForm(
        KoratAuthorizeEndpoints.ConsentRequestContext consent, Copy copy, string hiddenFields, string csrfField)
    {
        var choices = string.Concat(consent.Choices.Select(space =>
            $"<option value=\"{Encode(space.Id)}\">{Encode(space.DisplayName)}</option>"));
        return $$"""
            <details class="owned">
              <summary>{{copy.OwnedSummary}}</summary>
              <form id="owned-consent" method="post" action="/connect/authorize" autocomplete="off">
                {{hiddenFields}}
                {{csrfField}}
                <p id="owned-effect" class="effect">{{copy.OwnedEffect}}</p>
                <dl class="permissions">
                  <div><dt>{{copy.Scope}}</dt><dd><code>{{KoratOAuthConstants.McpScope}}</code>, <code>offline_access</code></dd></div>
                  <div><dt>{{copy.Resource}}</dt><dd><code><bdi>{{Encode(consent.Resource)}}</bdi></code></dd></div>
                </dl>
                <label for="korat-space">{{copy.Space}}</label>
                <select id="korat-space" name="korat_space" required>
                  <option value="" selected disabled>{{copy.ChooseSpace}}</option>
                  {{choices}}
                </select>
                <div class="actions">
                  <button type="submit" name="submit" value="allow" aria-describedby="owned-effect">{{copy.Allow}}</button>
                  <button type="submit" name="submit" value="deny" formnovalidate>{{copy.Deny}}</button>
                </div>
              </form>
            </details>
            """;
    }

    private static string Hidden(string name, string value) =>
        $"""<input type="hidden" name="{name}" value="{Encode(value)}" />""";

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Document(string language, string title, string body) => $$"""
        <!doctype html>
        <html lang="{{language}}">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'">
          <title>{{title}} · Korat Hub</title>
          <style>
            :root {
              color-scheme: light;
              --paper: #fffefa;
              --quiet: #f9f6ef;
              --line: #ddd6c9;
              --ink: #201b15;
              --muted: #61584d;
              --accent: #8e4c12;
              --accent-hover: #753b09;
              color: var(--ink);
              background: #f1ede5;
              font: 1rem/1.45 system-ui, sans-serif;
            }
            *, *::before, *::after { box-sizing: border-box; }
            body, h1, h2, p, dl, dd { margin: 0; }
            :focus-visible { outline: 2px solid var(--accent); outline-offset: 3px; }
            header { background: var(--paper); border-bottom: 1px solid var(--line); }
            .brand { max-width: 70rem; margin-inline: auto; padding: .85rem clamp(1rem, 4vw, 1.5rem); font-weight: 700; }
            .brand::before {
              content: ""; display: inline-block; width: .38rem; height: .38rem; margin-inline-end: .48rem;
              background: var(--accent); border-radius: 50%; vertical-align: .15em;
            }
            main { max-width: 38rem; margin-inline: auto; padding: clamp(1rem, 4.5vw, 2.5rem) clamp(.85rem, 3vw, 1.25rem); }
            .card {
              padding: clamp(1.05rem, 5vw, 2rem); border: 1px solid var(--line); border-radius: 1rem;
              background: var(--paper); box-shadow: 0 1px 2px #201b1512; overflow-wrap: anywhere;
            }
            h1 { font-size: clamp(1.55rem, 5vw, 2rem); line-height: 1.16; letter-spacing: -.02em; }
            .lede { margin-top: .5rem; color: var(--muted); }
            .context { margin-block: 1rem; border: 1px solid var(--line); border-radius: .65rem; background: var(--quiet); }
            .warning { padding: .7rem .8rem; background: #fff0d5; color: #653204; border-radius: .6rem .6rem 0 0; }
            .identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 11rem), 1fr));
              gap: .45rem .9rem; padding: .7rem .8rem;
            }
            .application, .request-field { grid-column: 1 / -1; }
            #request-permissions-note { border-top: 1px solid var(--line); padding: .55rem .8rem; color: var(--muted); font-size: .875rem; }
            dt, .hint { color: var(--muted); font-size: .875rem; }
            dd, legend, summary, .publication-name { font-weight: 650; }
            fieldset { min-inline-size: 0; border: 0; padding: 0; margin: 0; }
            legend { padding: 0; }
            .hint { margin: .2rem 0 .65rem; }
            .options { display: grid; gap: .5rem; }
            .existing-requests { margin-block: 1rem; }
            .existing-requests h2 { font-size: 1rem; font-weight: 650; margin-bottom: .55rem; }
            .existing-requests ul { list-style: none; margin: 0; padding: 0; }
            .existing-request {
              background: var(--quiet); border: 1px solid var(--line); border-radius: .6rem; padding: .65rem .75rem;
            }
            .request-status { border-top: 1px solid var(--line); margin-top: .45rem; padding-top: .45rem; font-size: .9rem; }
            .request-expiry, .existing-requests > p { color: var(--muted); font-size: .875rem; }
            .existing-requests > p { margin-top: .45rem; }
            .existing-requests a, .actions a { color: var(--accent); text-underline-offset: .15em; }
            .existing-request:has(.activation) { border-color: #c9ad89; background: var(--paper); }
            .activation { margin-top: .65rem; font-size: .875rem; }
            .activation-identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 10rem), 1fr));
              gap: .35rem .75rem; padding: .5rem .65rem; background: var(--quiet); border-radius: .4rem;
            }
            .activation p { margin-top: .5rem; }
            .activation-offline { padding-inline-start: .55rem; border-inline-start: 2px solid var(--accent); }
            .activation .actions { margin-top: .65rem; }
            .option {
              display: grid; grid-template-columns: auto minmax(0, 1fr); align-items: start; gap: .65rem;
              border: 1px solid var(--line); border-radius: .6rem; padding: .65rem .75rem; cursor: pointer;
            }
            .option:hover { background: var(--quiet); }
            .option:has(input:checked) { background: #fbf0dc; border-color: var(--accent); }
            .option:focus-within { outline: 2px solid var(--accent); outline-offset: 2px; }
            .option input { margin: .23rem 0 0; accent-color: var(--accent); inline-size: 1rem; block-size: 1rem; cursor: pointer; }
            .option-details { font-size: .875rem; color: var(--muted); }
            .option-details > * { display: block; }
            .publication-name { color: var(--ink); font-size: .95rem; }
            .effect {
              margin-top: 1rem; padding: .62rem .75rem; background: var(--quiet); border-inline-start: 2px solid var(--accent);
              border-radius: 0 .5rem .5rem 0; font-size: .9rem;
            }
            .effect p + p { margin-top: .3rem; }
            .actions { display: flex; flex-wrap: wrap; gap: .55rem; margin-top: .9rem; }
            button, select { font: inherit; color: inherit; min-height: 2.75rem; max-inline-size: 100%; }
            button {
              min-inline-size: 0; padding: .45rem .85rem; border: 1px solid #b5a798; border-radius: .5rem;
              background: var(--quiet); cursor: pointer; font-weight: 650; overflow-wrap: anywhere;
            }
            button:hover { background: #f0e8d9; }
            .primary { background: var(--accent); color: var(--paper); border-color: var(--accent); }
            .primary:hover { background: var(--accent-hover); }
            .owned { border-top: 1px solid var(--line); margin-top: 1rem; }
            summary { cursor: pointer; padding-block: .7rem; }
            .owned .effect { margin-top: 0; }
            .permissions { margin-block: .75rem; }
            .permissions div + div { margin-top: .25rem; }
            select {
              display: block; inline-size: 100%; min-inline-size: 0; margin-top: .25rem; padding: .35rem;
              border: 1px solid #b5a798; border-radius: .5rem; background: var(--paper);
            }
            @media (forced-colors: active) {
              .option:has(input:checked) { border-color: Highlight; }
              :focus-visible, .option:focus-within { outline-color: Highlight; }
            }
          </style>
        </head>
        <body><header><div class="brand">Korat Hub</div></header>
          <main><div class="card">{{body}}</div></main>
        </body>
        </html>
        """;

    private sealed record ExistingRequestCopy(
        string Heading, string Pending, string Approved, string PublicationApproved, string Expires, string ChooseAnother,
        string CancelAttempt, string CancelNote, string CatalogNote)
    {
        public static ExistingRequestCopy For(string language) => language switch
        {
            WebLanguage.Russian => new(
                Heading: "Ваши действующие заявки",
                Pending: "Ожидает решения владельца",
                Approved: "Одобрено. Подключение пока недоступно.",
                PublicationApproved: "Публикация одобрена",
                Expires: "Заявка действует до",
                ChooseAnother: "Выберите другую публикацию",
                CancelAttempt: "Отменить эту попытку",
                CancelNote: "Отмена этой попытки не отзывает отправленные заявки.",
                CatalogNote: "В приложении может истечь время ожидания. В каталоге можно проверить статус или отозвать заявку."),
            WebLanguage.Spanish => new(
                Heading: "Tus solicitudes activas",
                Pending: "Pendiente de la decisión del propietario",
                Approved: "Aprobada. La conexión aún no está disponible.",
                PublicationApproved: "Publicación aprobada el",
                Expires: "La solicitud vence el",
                ChooseAnother: "Elige otra publicación",
                CancelAttempt: "Cancelar este intento",
                CancelNote: "Cancelar este intento no retira las solicitudes ya enviadas.",
                CatalogNote: "La aplicación puede agotar su tiempo de espera. En el catálogo puedes consultar el estado o retirar la solicitud."),
            _ => new(
                Heading: "Your active requests",
                Pending: "Waiting for the owner",
                Approved: "Approved. Connection is still unavailable.",
                PublicationApproved: "Publication approved on",
                Expires: "Request expires on",
                ChooseAnother: "Choose another publication",
                CancelAttempt: "Cancel this attempt",
                CancelNote: "Canceling this attempt leaves your existing requests in place.",
                CatalogNote: "The app may time out. You can check the status or withdraw a request in the catalog."),
        };
    }

    private sealed record ActivationCopy(
        string Ready, string Consumed, string CheckApp, string Effect, string Offline, string Connect, string RequestEffect,
        string SingleService, string CheckHeading, string CheckBeforeRetry)
    {
        public static ActivationCopy For(string language) => language switch
        {
            WebLanguage.Russian => new(
                Ready: "Одобрено. Можно подключить.",
                Consumed: "Это одобрение уже использовано.",
                CheckApp: "Проверьте подключение в приложении.",
                Effect: "Подтвердите доступ приложения к MCP-инструментам этого сервиса до указанного срока. Затем проверьте подключение в приложении.",
                Offline: "Приложение может продлевать доступ без вашего участия до того же срока.",
                Connect: "Подключить",
                SingleService: "Вы даёте приложению доступ только к выбранному сервису. Для каждого сервиса нужно отдельное подтверждение.",
                CheckHeading: "Проверьте подключение",
                CheckBeforeRetry: "Возможно, вы уже подтвердили доступ в другой вкладке. Сначала проверьте подключение в приложении и статус заявки в каталоге. Если одобрение использовано, а подключения нет, отзовите заявку в каталоге и отправьте новую из приложения.",
                RequestEffect: "Заявка действует 24 часа с момента отправки. После одобрения снова начните подключение из того же приложения и подтвердите доступ. Статус можно проверить в каталоге."),
            WebLanguage.Spanish => new(
                Ready: "Aprobada. Ya puedes conectar el servicio.",
                Consumed: "Esta aprobación ya se utilizó.",
                CheckApp: "Comprueba la conexión en la aplicación.",
                Effect: "Confirma el acceso de la aplicación a las herramientas MCP de este servicio hasta la fecha y hora indicadas. Después, comprueba la conexión en la aplicación.",
                Offline: "La aplicación puede renovar el acceso hasta esa fecha y hora sin que tengas que iniciar sesión de nuevo.",
                Connect: "Conectar",
                SingleService: "La aplicación solo podrá acceder al servicio que elijas. Confirma cada servicio por separado.",
                CheckHeading: "Comprueba la conexión",
                CheckBeforeRetry: "Es posible que ya hayas confirmado el acceso en otra pestaña. Comprueba la conexión en la aplicación y el estado de la solicitud en el catálogo. Si ya se usó la aprobación y no hay conexión, retira la solicitud en el catálogo y envía otra desde la aplicación.",
                RequestEffect: "La solicitud vence 24 horas después de enviarla. Cuando el propietario la apruebe, vuelve a iniciar la conexión desde la misma aplicación y confirma el acceso. Consulta el estado en el catálogo."),
            _ => new(
                Ready: "Approved. Ready to connect.",
                Consumed: "This approval has already been used.",
                CheckApp: "Check the connection in your app.",
                Effect: "Confirm access to this service’s MCP tools for this app, up to the deadline shown. Then check the connection in your app.",
                Offline: "The app can renew access without you until the same deadline.",
                Connect: "Connect",
                SingleService: "The app gets access only to the service you choose. Confirm each service separately.",
                CheckHeading: "Check your connection",
                CheckBeforeRetry: "You may have already confirmed access in another tab. Check the connection in the app and the request status in the catalog. If the approval was used but there’s no connection, withdraw the request in the catalog and send a new one from the app.",
                RequestEffect: "The request expires 24 hours after you send it. If the owner approves it, you’ll still need to confirm access. Start the connection again from the same app. Check the status in the catalog."),
        };
    }

    private sealed record RequestCopy(
        string RegisteredOnly, string CallbackNumber, string ChoiceHint, string Owner, string Revision, string Summary, string Effect,
        string CatalogEffect,
        string Send, string Sent, string Pending, string Conflict, string CheckBeforeRetry, string Catalog)
    {
        public static RequestCopy For(string language) => language switch
        {
            WebLanguage.Russian => new(
                RegisteredOnly: "Для запроса владельцу нужно заранее зарегистрированное публичное приложение с точным адресом возврата. Здесь можно только сохранить согласие.",
                CallbackNumber: "Номер адреса возврата",
                ChoiceHint: "Проверьте владельца пространства и версию сервиса. Только этот владелец сможет принять решение.",
                Owner: "Владелец пространства",
                Revision: "Версия сервиса",
                Summary: "Korat сохранит согласие. Владелец увидит указанные выше данные учётной записи и приложения, адрес ресурса, разрешения и сведения о выбранной публикации.",
                CatalogEffect: "Запрос действует 24 часа с момента отправки. Решение владельца и дальнейшие действия появятся в каталоге.",
                Effect: "Запрос действует 24 часа с момента отправки. Даже после одобрения приложение пока не подключится и не получит токены. Если время ожидания в приложении истечёт, проверьте статус в каталоге.",
                Send: "Запросить доступ к сервису",
                Sent: "Запрос отправлен. Вкладку можно закрыть.",
                Pending: "У владельца пространства есть 24 часа с момента отправки. Подключение пока недоступно.",
                Conflict: "Новый запрос не отправлен",
                CheckBeforeRetry: "Сначала проверьте статус в каталоге. Если действующего запроса нет, начните заново из приложения.",
                Catalog: "Проверить статус в каталоге"),
            WebLanguage.Spanish => new(
                RegisteredOnly: "Para consultar al propietario, la aplicación debe ser pública y estar registrada de antemano con esta URL de retorno exacta. Aquí solo puedes guardar tu consentimiento.",
                CallbackNumber: "Número de URL de retorno",
                ChoiceHint: "Comprueba el propietario del espacio y la versión del servicio. Solo ese propietario podrá decidir.",
                Owner: "Propietario del espacio",
                Revision: "Versión del servicio",
                Summary: "Korat guardará tu consentimiento. El propietario verá los datos de cuenta y aplicación que aparecen aquí, la dirección del recurso, los permisos y la publicación elegida.",
                CatalogEffect: "La solicitud caduca 24 horas después del envío. Consulta la decisión del propietario y los pasos siguientes en el catálogo.",
                Effect: "La solicitud caduca 24 horas después del envío. Incluso si se aprueba, la aplicación aún no se conectará ni recibirá tokens. Si se agota el tiempo de espera en la aplicación, consulta el estado en el catálogo.",
                Send: "Solicitar acceso al servicio",
                Sent: "Solicitud enviada. Puedes cerrar esta pestaña.",
                Pending: "El propietario del espacio tiene 24 horas desde el envío. La conexión aún no está disponible.",
                Conflict: "No se envió una nueva solicitud",
                CheckBeforeRetry: "Consulta el estado en el catálogo. Si no hay ninguna solicitud activa, vuelve a empezar en la aplicación.",
                Catalog: "Consultar el estado en el catálogo"),
            _ => new(
                RegisteredOnly: "Owner review requires a pre-registered public app with this exact callback URL. Here you can only save consent.",
                CallbackNumber: "Callback number",
                ChoiceHint: "Check the Space owner and service revision. Only that owner can decide.",
                Owner: "Space owner",
                Revision: "Service revision",
                Summary: "Korat will save your consent. The owner will see the account and app details shown here, the resource URL, requested permissions and the publication you choose.",
                CatalogEffect: "The request expires 24 hours after you send it. Check the catalog for the owner’s decision and next steps.",
                Effect: "The request expires 24 hours after you send it. Even if approved, the app cannot connect or receive tokens yet. If the app times out, check the status in the catalog.",
                Send: "Request access to this service",
                Sent: "Request sent. You can close this tab.",
                Pending: "The Space owner has 24 hours from submission. Connection is not available yet.",
                Conflict: "No new request sent",
                CheckBeforeRetry: "Check the catalog first. If there is no active request, start again in the app.",
                Catalog: "Check status in the catalog"),
        };
    }

    private sealed record Copy(
        string Heading, string Intro, string RequestDetails, string Application, string Account, string ClientId,
        string Unverified, string RequestedScopes, string RequestedScopesNote,
        string ChoosePublication, string ChoiceHint, string Organization, string Space,
        string Approved, string AnonymousHttp, string LocalProfile, string UnknownMode, string Reference,
        string MemberEffect, string OwnerApproval, string Save, string Cancel, string OwnedSummary,
        string OwnedEffect, string Scope, string Resource, string ChooseSpace, string Allow, string Deny,
        string SavedHeading, string SavedBody, string UnavailableHeading, string UnavailableBody,
        string Recheck, string SignIn, string SignInReason)
    {
        public static Copy For(string language) => language switch
        {
            WebLanguage.Russian => new(
                Heading: "Согласие на подключение приложения",
                Intro: "Приложение запрашивает подключение к общей публикации через вашу рабочую учётную запись.",
                RequestDetails: "Сведения о запросе",
                Application: "Приложение",
                Account: "Учётная запись",
                ClientId: "Идентификатор клиента",
                Unverified: "Непроверенное приложение. Оно зарегистрировано автоматически через открытую регистрацию клиентов (DCR) и не проходило ручную проверку Korat.",
                RequestedScopes: "Запрошенные разрешения",
                RequestedScopesNote: "Сохранение согласия не даёт приложению этих разрешений.",
                ChoosePublication: "Выберите публикацию",
                ChoiceHint: "Сверьте организацию, пространство и дату одобрения.",
                Organization: "Организация",
                Space: "Пространство",
                Approved: "Одобрено",
                AnonymousHttp: "Удалённый сервер по HTTPS без учётных данных",
                LocalProfile: "Локальная среда публикатора. Для использования она должна быть в сети.",
                UnknownMode: "Неизвестный режим выполнения",
                Reference: "Код публикации",
                MemberEffect: "Korat сохранит согласие для этого приложения, вашей учётной записи и выбранной публикации.",
                OwnerApproval: "Приложение не будет подключено, токены не будут выданы. Для доступа к инструментам потребуется отдельное разрешение владельца пространства.",
                Save: "Сохранить согласие",
                Cancel: "Отменить",
                OwnedSummary: "Вместо этого подключить своё пространство",
                OwnedEffect: "Приложение получит доступ на уровне всего выбранного пространства, в том числе к каждому MCP-инструменту, который вы уже разрешили или разрешите ему позже. Доступ можно обновлять без вашего присутствия. Приложение не получит доступ к вашей учётной записи Korat или данным о вашей личности.",
                Scope: "Разрешения",
                Resource: "Адрес ресурса",
                ChooseSpace: "Выберите своё пространство",
                Allow: "Разрешить доступ",
                Deny: "Отклонить",
                SavedHeading: "Согласие сохранено",
                SavedBody: "Приложение ещё не подключено, токены не выданы. Для использования инструментов потребуется отдельное разрешение владельца пространства.",
                UnavailableHeading: "Запрос больше недоступен",
                UnavailableBody: "Начните новый запрос из приложения, чтобы снова выбрать доступную публикацию.",
                Recheck: "Проверить общие публикации",
                SignIn: "Подтвердите рабочий вход через SSO",
                SignInReason: "чтобы увидеть доступные вам общие публикации."),
            WebLanguage.Spanish => new(
                Heading: "Consentimiento para conectar una aplicación",
                Intro: "La aplicación solicita conectarse a una publicación compartida a través de tu cuenta de trabajo.",
                RequestDetails: "Detalles de la solicitud",
                Application: "Aplicación",
                Account: "Cuenta",
                ClientId: "Identificador del cliente",
                Unverified: "Aplicación sin verificar. Se registró automáticamente mediante el registro abierto de clientes (DCR). Korat no la revisó manualmente.",
                RequestedScopes: "Permisos solicitados",
                RequestedScopesNote: "Guardar el consentimiento no concede estos permisos a la aplicación.",
                ChoosePublication: "Elige una publicación",
                ChoiceHint: "Revisa la organización, el espacio y la fecha de aprobación.",
                Organization: "Organización",
                Space: "Espacio",
                Approved: "Aprobada",
                AnonymousHttp: "Servidor remoto por HTTPS sin credenciales",
                LocalProfile: "Entorno de ejecución local del publicador. Debe estar en línea para usar el servicio.",
                UnknownMode: "Modo de ejecución desconocido",
                Reference: "Código de publicación",
                MemberEffect: "Korat guardará el consentimiento para esta aplicación, tu cuenta y la publicación seleccionada.",
                OwnerApproval: "La aplicación no se conectará y no recibirá tokens. Para usar las herramientas, hará falta el permiso del propietario del espacio.",
                Save: "Guardar consentimiento",
                Cancel: "Cancelar",
                OwnedSummary: "Conectar un espacio propio",
                OwnedEffect: "La aplicación obtendrá acceso al espacio que elijas, incluidas todas las herramientas MCP que ya le hayas autorizado o le autorices más adelante. La aplicación podrá renovar el acceso sin que estés presente. No tendrá acceso a tu cuenta de Korat ni a tus datos de identidad.",
                Scope: "Permisos",
                Resource: "Dirección del recurso",
                ChooseSpace: "Selecciona un espacio propio",
                Allow: "Permitir el acceso",
                Deny: "Denegar",
                SavedHeading: "Consentimiento guardado",
                SavedBody: "La aplicación aún no se ha conectado ni ha recibido tokens. Para usar las herramientas, hará falta el permiso del propietario del espacio.",
                UnavailableHeading: "La solicitud ya no está disponible",
                UnavailableBody: "Inicia una nueva solicitud en la aplicación para volver a elegir una publicación disponible.",
                Recheck: "Comprobar las publicaciones compartidas",
                SignIn: "Verifica tu inicio de sesión de trabajo mediante SSO",
                SignInReason: "para ver las publicaciones compartidas disponibles para ti."),
            _ => new(
                Heading: "Consent to connect an app",
                Intro: "The app is requesting a connection to a shared publication through your work account.",
                RequestDetails: "Request details",
                Application: "Application",
                Account: "Account",
                ClientId: "Client ID",
                Unverified: "Unverified app. It was auto-registered through open client registration (DCR) and has not been manually reviewed by Korat.",
                RequestedScopes: "Requested permissions",
                RequestedScopesNote: "Saving consent does not grant the app these permissions.",
                ChoosePublication: "Choose a publication",
                ChoiceHint: "Check the organization, Space and approval date.",
                Organization: "Organization",
                Space: "Space",
                Approved: "Approved",
                AnonymousHttp: "Remote HTTPS server without credentials",
                LocalProfile: "Publisher’s local runtime. It must be online to use the service.",
                UnknownMode: "Unknown execution mode",
                Reference: "Publication reference",
                MemberEffect: "Korat will save your consent for this app, your account and the publication you choose.",
                OwnerApproval: "This does not connect the app or issue tokens. The Space owner must grant separate permission to use its tools.",
                Save: "Save consent",
                Cancel: "Cancel",
                OwnedSummary: "Connect a Space you own",
                OwnedEffect: "The app will receive access at the level of the Space you choose, including every MCP tool you have granted or later grant to it. The app can renew access while you’re away. It will not get access to your Korat account or identity.",
                Scope: "Permissions",
                Resource: "Resource URL",
                ChooseSpace: "Select a Space you own",
                Allow: "Allow access",
                Deny: "Deny",
                SavedHeading: "Consent saved",
                SavedBody: "The app has not been connected or issued tokens. The Space owner must grant separate permission to use its tools.",
                UnavailableHeading: "This request is no longer available",
                UnavailableBody: "Start a new request in the app to choose from available publications again.",
                Recheck: "Check for shared publications",
                SignIn: "Verify your work sign-in with SSO",
                SignInReason: "to see shared publications available to you."),
        };
    }
}
