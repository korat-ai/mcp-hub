using System.Net;
using System.Text.RegularExpressions;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Oauth;
using Microsoft.AspNetCore.Http;
using OpenIddict.EntityFrameworkCore.Models;

namespace Korat.Auth.Tests;

public sealed class MemberConsentPageTests
{
    private const string Antiforgery = """csrf&"fixture""";
    private const string OAuthFields = """
        <input type="hidden" name="client_id" value="synthetic-client" />
        <input type="hidden" name="state" value="request&amp;&quot;fixture" />
        <input type="hidden" name="scope" value="korat:mcp" />
        """;
    private const string Resource = "https://example.test/mcp";
    private static readonly MemberConsentOption Publication = new(
        "fixture-key-a", "Release rollback runbooks", "Payments org", "Operations",
        "anonymousHttp", new(2026, 12, 9, 15, 20, 0, TimeSpan.FromHours(4)), "ab12cd34");

    [Theory]
    [InlineData("public", false, "http://127.0.0.1:12001/callback", true)]
    [InlineData("public", true, "http://127.0.0.1:12001/callback", false)]
    [InlineData("confidential", false, "http://127.0.0.1:12001/callback", false)]
    [InlineData("public", false, "http://127.0.0.1:12002/callback", false)]
    [InlineData("public", false, "http://127.0.0.1:12001/Callback", false)]
    [InlineData("public", false, null, false)]
    public void OnlyPublicPreRegisteredAppsWithAnExactRedirectCanRequestReview(
        string type, bool dynamicClient, string? redirect, bool canSend)
    {
        var app = new OpenIddictEntityFrameworkCoreApplication
        {
            ClientType = type,
            RedirectUris = """["https://example.test/oauth","http://127.0.0.1:12001/callback"]"""
        };
        var consent = Consent(dcr: dynamicClient) with { Application = app };
        Assert.Equal(MemberRequestMode.Disabled, MemberConsentWorkflow.RequestMode(false, consent, redirect));
        var mode = MemberConsentWorkflow.RequestMode(true, consent, redirect);
        Assert.Equal(canSend ? MemberRequestMode.Available : MemberRequestMode.ReceiptOnly, mode);
        if (!canSend)
        {
            var html = MemberConsentPage.Render(Context("en"), consent, new("attempt", "Employee", [Publication], mode),
                OAuthFields, Antiforgery);
            Assert.Contains("exact callback URL", html);
            Assert.Contains("member_confirm", html);
            Assert.DoesNotContain("member_request", html);
        }
        app.RedirectUris = "invalid";
        Assert.Equal(MemberRequestMode.ReceiptOnly, MemberConsentWorkflow.RequestMode(true, consent, redirect));
    }

    [Theory]
    [InlineData("en", "Request access to this service", "Space owner", "Service revision", "24 hours", "catalog")]
    [InlineData("ru", "Запросить доступ к сервису", "Владелец пространства", "Версия сервиса", "24 часа", "каталоге")]
    [InlineData("es", "Solicitar acceso al servicio", "Propietario del espacio", "Versión del servicio", "24 horas", "catálogo")]
    public void RequestPreviewRequiresOneExplicitChoiceAndDescribesTheOwnerAndRevision(
        string language, string send, string ownerLabel, string revisionLabel, string lifetime, string catalog)
    {
        var owner = new string('A', 280) + "<owner & fixture> · 139b6e89";
        var item = Publication with { Owner = owner, Revision = "10203040", Mode = "localProfile" };
        var offer = new MemberConsentOffer("protected-attempt", "Employee · fcacc231", [item], MemberRequestMode.Available);
        var html = MemberConsentPage.Render(Context(language), Consent() with { RequestsOfflineAccess = true },
            offer, OAuthFields, Antiforgery);

        Assert.Contains($"<bdi>{WebUtility.HtmlEncode(offer.Account)}</bdi>", html);
        Assert.Contains($"<bdi>{WebUtility.HtmlEncode(owner)}</bdi>", html);
        Assert.DoesNotContain(owner, html);
        Assert.Contains(ownerLabel, html);
        Assert.Contains(revisionLabel, html);
        Assert.Contains(lifetime, html);
        Assert.Contains(catalog, html);
        Assert.Contains("<bdi>synthetic-client</bdi>", html);
        Assert.Contains("<code>korat:mcp</code>, <code>offline_access</code>", html);
        Assert.Contains($"<code><bdi>{item.Reference}</bdi></code>", html);
        Assert.Contains($"<code><bdi>{item.Revision}</bdi></code>", html);
        var radio = Assert.Single(Regex.Matches(html, """<input type="radio"[^>]+>""")).Value;
        Assert.Contains(" required", radio);
        Assert.DoesNotContain(" checked", radio);
        Assert.Contains("publication-0-owner", radio);
        Assert.Contains("publication-0-revision", radio);
        foreach (var id in Regex.Matches(radio, "publication-0-[a-z]+").Select(m => m.Value))
            Assert.Single(Regex.Matches(html, $""" id="{id}"(?=[ >])"""));
        Assert.Contains(OAuthFields, html);
        Assert.Contains($"""name="__RequestVerificationToken" value="{WebUtility.HtmlEncode(Antiforgery)}" """, html);
        Assert.Single(Regex.Matches(html, """<button type="submit" name="submit" value="member_request" """));
        Assert.Contains($"""aria-describedby="member-effect">{send}</button>""", html);
        Assert.Contains("""name="submit" value="member_deny" formnovalidate""", html);
        Assert.DoesNotContain("member_confirm", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("tabindex=", html);
        Assert.Contains(".option:focus-within", html);
        Assert.Contains("max-inline-size: 100%", html);
        Assert.Contains("overflow-wrap: anywhere", html);
        Assert.Contains("grid-template-columns: auto minmax(0, 1fr)", html);
    }

    [Theory]
    [InlineData(null, "12345678")]
    [InlineData("Owner · 01234567", " ")]
    public void IncompletePreviewCannotOfferToSend(string? owner, string? revision)
    {
        var publication = Publication with { Owner = owner, Revision = revision };
        var html = MemberConsentPage.Render(Context("en"), Consent(),
            new("attempt", "Employee", [publication], MemberRequestMode.Available), OAuthFields, Antiforgery);

        Assert.Contains("This request is no longer available", html);
        Assert.DoesNotContain("<form ", html);
        Assert.DoesNotContain("member_request", html);
        Assert.DoesNotContain(Publication.Name, html);
    }

    [Theory]
    [InlineData("en", "Unverified app.", "pre-registered", "Request sent. You can close this tab.")]
    [InlineData("ru", "Непроверенное приложение.", "заранее зарегистрированное", "Запрос отправлен. Вкладку можно закрыть.")]
    [InlineData("es", "Aplicación sin verificar.", "registrada de antemano", "Solicitud enviada. Puedes cerrar esta pestaña.")]
    public void DynamicClientsCanOnlySaveConsentAndRequestReceiptsDoNotReflectOAuthData(
        string language, string warning, string reason, string sent)
    {
        var ctx = Context(language);
        ctx.Request.QueryString = new("?state=private-fixture");
        var html = MemberConsentPage.Render(ctx, Consent(dcr: true),
            new("attempt", "Employee", [Publication], MemberRequestMode.ReceiptOnly), OAuthFields, Antiforgery);
        Assert.Contains(warning, html);
        Assert.Contains(reason, html);
        Assert.Contains("""name="submit" value="member_confirm" """, html);
        Assert.DoesNotContain("member_request", html);
        Assert.DoesNotContain("publication-0-owner", html);
        foreach (var submitted in new[] { false, true })
        {
            var result = MemberConsentPage.RequestResult(ctx, submitted);
            Assert.Equal(submitted, result.Contains($"<h1>{sent}</h1>", StringComparison.Ordinal));
            Assert.Contains("""<a href="/app/catalog">""", result);
            Assert.DoesNotContain("private-fixture", result);
            Assert.DoesNotContain("<form ", result);
            Assert.DoesNotContain("<script", result);
        }
    }

    [Fact]
    public void MemberAndOwnerFormsPostSeparateChoicesWithOriginalFieldsAndAntiforgery()
    {
        var namesake = Publication with
        {
            Key = "fixture-key-b",
            OrganizationName = "Support org",
            SpaceName = "Runbooks",
            ApprovedAt = Publication.ApprovedAt.AddDays(1),
            Mode = "localProfile",
            Reference = "ef56gh78",
        };
        var html = MemberConsentPage.Render(Context("en"), Consent(dcr: true, owned: [new("mine", "Personal")]),
            new("attempt&fixture", "employee@example.test", [Publication, namesake]), OAuthFields, Antiforgery);

        var forms = Regex.Matches(html, """<form id="([^"]+)" method="post" action="/connect/authorize" autocomplete="off">(.*?)</form>""",
            RegexOptions.Singleline);
        Assert.Equal(2, forms.Count);
        Assert.Equal(2, Regex.Matches(html, "<form ").Count);
        Assert.Equal("member-consent", forms[0].Groups[1].Value);
        Assert.Equal("owned-consent", forms[1].Groups[1].Value);
        var member = forms[0].Groups[2].Value;
        var owned = forms[1].Groups[2].Value;
        Assert.DoesNotContain("<form ", member);
        Assert.DoesNotContain("<form ", owned);
        Assert.True(html.IndexOf("</form>", StringComparison.Ordinal) < html.IndexOf("<details", StringComparison.Ordinal));
        Assert.Contains("""<details class="owned">""", html);

        foreach (var form in new[] { member, owned })
        {
            Assert.Contains(OAuthFields, form);
            Assert.Contains($"""name="__RequestVerificationToken" value="{WebUtility.HtmlEncode(Antiforgery)}" """, form);
        }

        Assert.Contains("""name="korat_member_attempt" value="attempt&amp;fixture" """, member);
        Assert.DoesNotContain("""name="korat_space" """, member);
        Assert.Contains("""name="submit" value="member_confirm" """, member);
        Assert.Contains("""name="submit" value="member_deny" formnovalidate>""", member);

        Assert.DoesNotContain("korat_member_attempt", owned);
        Assert.DoesNotContain("korat_publication", owned);
        Assert.Contains("""<select id="korat-space" name="korat_space" required>""", owned);
        Assert.Contains("""<option value="" selected disabled>Select a Space you own</option>""", owned);
        Assert.Contains("""<option value="mine">Personal</option>""", owned);
        Assert.Contains("""name="submit" value="allow" """, owned);
        Assert.Contains("""name="submit" value="deny" formnovalidate>""", owned);
        Assert.Contains("every MCP tool", owned);
        Assert.Contains("renew access while you’re away", owned);
        Assert.Contains("<code>korat:mcp</code>, <code>offline_access</code>", owned);
        Assert.Contains(Resource, owned);

        var radios = Regex.Matches(member, """<input type="radio" name="korat_publication" value="([^"]*)"([^>]*)>""");
        Assert.Equal(new[] { Publication.Key, namesake.Key }, radios.Select(radio => radio.Groups[1].Value));
        foreach (Match radio in radios)
        {
            var attributes = radio.Groups[2].Value;
            Assert.Contains(" required", attributes);
            Assert.DoesNotContain("checked", attributes);
            var accessibleIds = Regex.Matches(attributes, "aria-(?:labelledby|describedby)=\"([^\"]+)\"")
                .SelectMany(match => match.Groups[1].Value.Split(' '));
            Assert.Equal(6, accessibleIds.Count());
            Assert.All(accessibleIds, id => Assert.Single(Regex.Matches(html, $""" id="{Regex.Escape(id)}"(?=[ >])""")));
        }

        Assert.Equal(2, Regex.Matches(member, Publication.Name).Count);
        Assert.Contains(Publication.OrganizationName, member);
        Assert.Contains(namesake.OrganizationName, member);
        Assert.Contains(Publication.SpaceName, member);
        Assert.Contains(namesake.SpaceName, member);
        Assert.Contains($"<code><bdi>{Publication.Reference}</bdi></code>", member);
        Assert.Contains($"<code><bdi>{namesake.Reference}</bdi></code>", member);
        Assert.Contains("""<time datetime="2026-12-09T11:20:00.0000000Z">09 Dec 2026, 11:20:00 UTC</time>""", member);
        Assert.Contains("""<time datetime="2026-12-10T11:20:00.0000000Z">10 Dec 2026, 11:20:00 UTC</time>""", member);
        Assert.Contains("Remote HTTPS server without credentials", member);
        Assert.Contains("Publisher’s local runtime", member);
        Assert.Contains("This does not connect the app or issue tokens", member);
        Assert.Contains("Space owner must grant separate permission", member);
        Assert.Contains("employee@example.test", html);
        Assert.Contains("Fixture app", html);
        Assert.Contains("<bdi>synthetic-client</bdi>", html);
        Assert.Contains("Unverified app.", html);
    }

    [Theory]
    [InlineData("en", "Choose a publication", "Save consent")]
    [InlineData("ru", "Выберите публикацию", "Сохранить согласие")]
    [InlineData("es", "Elige una publicación", "Guardar consentimiento")]
    public void SinglePublicationStillNeedsExplicitChoiceAndKeepsLongLocalizedLabels(string language, string legend, string action)
    {
        var longValue = new string('L', 290) + """<&" fixture>""";
        var encoded = WebUtility.HtmlEncode(longValue);
        var publication = Publication with
        {
            Key = longValue,
            Name = longValue,
            OrganizationName = longValue,
            SpaceName = longValue,
            Reference = longValue,
        };
        var html = MemberConsentPage.Render(Context(language), Consent(app: longValue),
            new(longValue, longValue, [publication]), OAuthFields, Antiforgery);

        Assert.Contains($"""<html lang="{language}">""", html);
        Assert.Contains($"<legend>{legend}</legend>", html);
        Assert.Contains($">{action}</button>", html);
        Assert.Contains("""<meta name="viewport" content="width=device-width, initial-scale=1">""", html);
        Assert.Contains("grid-template-columns: auto minmax(0, 1fr)", html);
        Assert.Contains("overflow-wrap: anywhere", html);
        Assert.Contains("flex-wrap: wrap", html);
        Assert.Contains($"""value="{encoded}" required""", html);
        Assert.DoesNotContain(" checked", html);
        Assert.DoesNotContain("owned-consent", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain(longValue, html);
        Assert.Equal(8, Regex.Matches(html, Regex.Escape(encoded)).Count);
    }

    [Theory]
    [InlineData("en", "Requested permissions", "Resource URL", "Saving consent does not grant the app these permissions.")]
    [InlineData("ru", "Запрошенные разрешения", "Адрес ресурса", "Сохранение согласия не даёт приложению этих разрешений.")]
    [InlineData("es", "Permisos solicitados", "Dirección del recurso", "Guardar el consentimiento no concede estos permisos a la aplicación.")]
    public void MemberOnlyPageShowsValidatedRequestBeforeChoiceInEachLanguage(
        string language, string permissions, string resourceLabel, string note)
    {
        var context = Context(language);
        var resource = $"https://{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.test/mcp";
        var offer = new MemberConsentOffer("attempt", "employee@example.test", [Publication]);

        foreach (var requestedOffline in new[] { false, true })
        {
            // The renderer must use the validated consent contract, even if the query differs.
            context.Request.QueryString = new(requestedOffline ? "?scope=korat%3Amcp" : "?scope=korat%3Amcp+offline_access");
            var consent = Consent() with { Resource = resource, RequestsOfflineAccess = requestedOffline };
            var html = MemberConsentPage.Render(context, consent, offer, OAuthFields, Antiforgery);
            var scope = $"<dt>{permissions}</dt><dd><code>korat:mcp</code>";

            Assert.DoesNotContain("owned-consent", html);
            Assert.Contains(requestedOffline ? $"{scope}, <code>offline_access</code></dd>" : $"{scope}</dd>", html);
            Assert.Equal(requestedOffline, html.Contains("offline_access", StringComparison.Ordinal));
            Assert.Contains($"<dt>{resourceLabel}</dt><dd><code><bdi>{resource}</bdi></code></dd>", html);
            Assert.Contains($"""<p id="request-permissions-note">{note}</p>""", html);
            Assert.Contains("""<fieldset aria-describedby="publication-hint request-permissions-note">""", html);
            Assert.True(html.IndexOf(note, StringComparison.Ordinal) < html.IndexOf("<legend>", StringComparison.Ordinal));
            Assert.Contains(".application, .request-field { grid-column: 1 / -1; }", html);
        }
    }

    [Theory]
    [InlineData("en", "Consent saved", "This request is no longer available")]
    [InlineData("ru", "Согласие сохранено", "Запрос больше недоступен")]
    [InlineData("es", "Consentimiento guardado", "La solicitud ya no está disponible")]
    public void ResultPagesShowOnlyLocalizedOutcomeWithoutReflectingRequest(string language, string saved, string unavailable)
    {
        var context = Context(language);
        context.Request.QueryString = new("?state=private-fixture");
        foreach (var (recorded, heading) in new[] { (true, saved), (false, unavailable) })
        {
            var html = MemberConsentPage.Result(context, recorded);
            Assert.Contains($"""<html lang="{language}">""", html);
            Assert.Contains($"<h1>{heading}</h1>", html);
            Assert.DoesNotContain("private-fixture", html);
            Assert.DoesNotContain("<form ", html);
            Assert.DoesNotContain("href=", html);
        }
    }

    [Fact]
    public void SignInHintKeepsCleanOAuthQueryForSameOriginRetryAndOffersSso()
    {
        var context = Context("ru");
        context.Request.Path = "/connect/authorize";
        context.Request.QueryString = new("?state=fixture%2Bvalue&client_id=example");
        const string sso = "/signin/korat?returnUrl=%2Fapp%2Fcatalog";
        var result = MemberConsentPage.SignInHint(context, sso);

        Assert.Contains("""href="/connect/authorize?state=fixture%2Bvalue&amp;client_id=example">Проверить общие публикации</a>""", result);
        Assert.Contains($"""href="{sso}">Подтвердите рабочий вход через SSO</a>""", result);
    }

    [Theory]
    [InlineData("SUBMIT")]
    [InlineData("korat_space")]
    [InlineData("korat_publication")]
    [InlineData("korat_member_attempt")]
    [InlineData("%5F%5FRequestVerificationToken")]
    public void SignInHintDoesNotEchoDecisionFields(string field)
    {
        var context = Context("en");
        context.Request.Path = "/connect/authorize";
        context.Request.QueryString = new($"?state=fixture&{field}=decision-fixture");
        var result = MemberConsentPage.SignInHint(context, "/signin/korat?returnUrl=%2Fapp%2Fcatalog");

        Assert.DoesNotContain("decision-fixture", result);
        Assert.DoesNotContain("Check for shared publications", result);
        Assert.Contains("Verify your work sign-in with SSO", result);
    }

    [Theory]
    [InlineData("https://example.test/signin/korat?returnUrl=%2Fapp%2F")]
    [InlineData("/signin/korat?returnUrl=%2F%2Fexample.test")]
    [InlineData("/signin/korat?returnUrl=%2Fapp%2F&extra=fixture")]
    public void SignInHintSuppressesInvalidTargets(string href) =>
        Assert.Empty(MemberConsentPage.SignInHint(Context("es"), href));

    private static DefaultHttpContext Context(string language)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Headers.Cookie = $"{WebLanguage.PreferenceCookie}={language}";
        return context;
    }

    private static KoratAuthorizeEndpoints.ConsentRequestContext Consent(
        bool dcr = false, IReadOnlyList<KoratAuthorizeEndpoints.SpaceChoice>? owned = null, string app = "Fixture app") =>
        new(null, owned ?? [], Resource, "synthetic-client", new object(), app, dcr);

    [Fact]
    public void NamesakesWithMatchingShortCodesHaveDistinctStableReferences()
    {
        var first = Guid.Parse("1234abcd-1111-2222-3333-444444444444");
        var second = Guid.Parse("1234abcd-1111-2222-3333-444444444445");
        var other = Guid.Parse("76543210-1111-2222-3333-444444444445");

        var labels = MemberConsentWorkflow.PublicationReferences([first, other, second, other]);
        Assert.Equal(first.ToString("N"), labels[first]);
        Assert.Equal(second.ToString("N"), labels[second]);
        Assert.Equal("76543210", labels[other]);
        var reversed = MemberConsentWorkflow.PublicationReferences([second, other, first]);
        foreach (var (id, label) in labels) Assert.Equal(label, reversed[id]);
    }
}
