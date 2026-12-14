using System.Globalization;
using System.Net;
using Korat.Cloud.Web.Auth.Security;

namespace Korat.Cloud.Web.Oauth;

internal sealed record MemberConsentOption(
    string Key, string Name, string OrganizationName, string SpaceName, string Mode,
    DateTimeOffset ApprovedAt, string Reference);

internal sealed record MemberConsentOffer(
    string Attempt, string Account, IReadOnlyList<MemberConsentOption> Options);

internal static class MemberConsentPage
{
    public static string Render(
        HttpContext ctx, KoratAuthorizeEndpoints.ConsentRequestContext consent,
        MemberConsentOffer offer, string hiddenFields, string antiforgeryToken)
    {
        var language = WebLanguage.Resolve(ctx.Request);
        var copy = Copy.For(language);
        var culture = CultureInfo.GetCultureInfo(language);
        var csrfField = Hidden("__RequestVerificationToken", antiforgeryToken);
        var publications = string.Concat(offer.Options.Select((option, index) =>
            Publication(option, index, culture, copy)));
        var unverified = consent.IsDcrClient
            ? $"""<p class="warning">{copy.Unverified}</p>"""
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
              {{unverified}}
              <dl class="identity">
                <div class="application"><dt>{{copy.Application}}</dt><dd><bdi>{{Encode(consent.ClientDisplayName)}}</bdi></dd></div>
                <div><dt>{{copy.Account}}</dt><dd><bdi>{{Encode(offer.Account)}}</bdi></dd></div>
                <div><dt>{{copy.ClientId}}</dt><dd><bdi>{{Encode(consent.ClientId)}}</bdi></dd></div>
                <div class="request-field"><dt>{{copy.RequestedScopes}}</dt><dd>{{requestedScopes}}</dd></div>
                <div class="request-field"><dt>{{copy.Resource}}</dt><dd><code><bdi>{{Encode(consent.Resource)}}</bdi></code></dd></div>
              </dl>
              <p id="request-permissions-note">{{copy.RequestedScopesNote}}</p>
            </section>
            <form id="member-consent" method="post" action="/connect/authorize" autocomplete="off">
              {{hiddenFields}}
              {{csrfField}}
              {{Hidden("korat_member_attempt", offer.Attempt)}}
              <fieldset aria-describedby="publication-hint request-permissions-note">
                <legend>{{copy.ChoosePublication}}</legend>
                <p id="publication-hint" class="hint">{{copy.ChoiceHint}}</p>
                <div class="options">{{publications}}</div>
              </fieldset>
              <div id="member-effect" class="effect">
                <p><strong>{{copy.MemberEffect}}</strong></p>
                <p>{{copy.OwnerApproval}}</p>
              </div>
              <div class="actions">
                <button type="submit" name="submit" value="member_confirm" class="primary" aria-describedby="member-effect">{{copy.Save}}</button>
                <button type="submit" name="submit" value="member_deny" formnovalidate>{{copy.Cancel}}</button>
              </div>
            </form>
            {{owned}}
            """);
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

    private static string Publication(MemberConsentOption option, int index, CultureInfo culture, Copy copy)
    {
        var approvedAt = option.ApprovedAt.UtcDateTime;
        var timestamp = approvedAt.ToString("O", CultureInfo.InvariantCulture);
        var visibleDate = approvedAt.ToString("dd MMM yyyy, HH:mm:ss 'UTC'", culture);
        var mode = option.Mode switch
        {
            "anonymousHttp" => copy.AnonymousHttp,
            "localProfile" => copy.LocalProfile,
            _ => copy.UnknownMode,
        };
        var id = $"publication-{index}";
        return $$"""
            <label class="option">
              <input type="radio" name="korat_publication" value="{{Encode(option.Key)}}" required
                aria-labelledby="{{id}}-name {{id}}-org {{id}}-space {{id}}-ref"
                aria-describedby="{{id}}-time {{id}}-mode">
              <span class="option-details">
                <bdi id="{{id}}-name" class="publication-name">{{Encode(option.Name)}}</bdi>
                <span id="{{id}}-org">{{copy.Organization}} <bdi>{{Encode(option.OrganizationName)}}</bdi></span>
                <span id="{{id}}-space">{{copy.Space}} <bdi>{{Encode(option.SpaceName)}}</bdi></span>
                <span id="{{id}}-time">{{copy.Approved}} <time datetime="{{timestamp}}">{{visibleDate}}</time></span>
                <span id="{{id}}-mode">{{mode}}</span>
                <span id="{{id}}-ref">{{copy.Reference}} <code><bdi>{{Encode(option.Reference)}}</bdi></code></span>
              </span>
            </label>
            """;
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
            body, h1, p, dl, dd { margin: 0; }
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
