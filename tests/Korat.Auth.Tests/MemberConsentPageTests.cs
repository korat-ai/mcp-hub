using System.Net;
using System.Text.RegularExpressions;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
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
    private static readonly Guid FirstRequestId = Guid.Parse("abcde123-4f56-7890-ab12-cdef34567890");
    private static readonly Guid SecondRequestId = Guid.Parse("bcdef234-5a67-8901-bc23-defa45678901");
    private static readonly Guid ThirdRequestId = Guid.Parse("cdefa345-6b78-9012-cd34-efab56789012");
    private static readonly Guid FourthRequestId = Guid.Parse("defab456-7c89-0123-de45-fabc67890123");
    private static readonly DateTimeOffset RequestDeadline = new DateTimeOffset(2026, 12, 10, 1, 20, 0, TimeSpan.FromHours(4))
        .AddTicks(1234567);
    private static readonly MemberConsentOption ReviewablePublication = Publication with
    {
        Owner = "On-call <fixture>",
        Revision = "01234abc",
    };

    [Fact]
    public void OwnerAndEmployeeCanReviewTheSameAppInBothThemesWithoutLoadingAssets()
    {
        var consent = Consent(owned: [new("mine", "Personal")]);
        var owner = KoratAuthorizeEndpoints.RenderConsentPage(Context("en"), consent, Antiforgery);
        var employee = MemberConsentPage.Render(Context("en"), consent,
            new("attempt", "Employee", [Publication]), OAuthFields, Antiforgery);

        static string InlineStyle(string page)
        {
            Assert.DoesNotMatch(@"(?i)<(?:link|script)\b", page);
            var style = Assert.Single(Regex.Matches(page, @"<style>(.*?)</style>", RegexOptions.Singleline))
                .Groups[1].Value;
            Assert.DoesNotMatch(@"(?i)@import\b|\burl\s*\(", style);
            Assert.Matches(@"prefers-color-scheme\s*:\s*dark", style);
            Assert.Matches(@"forced-colors\s*:\s*active", style);
            return style;
        }

        var noChoice = KoratAuthorizeEndpoints.RenderConsentPage(Context("en"), Consent(dcr: true), Antiforgery);
        Assert.DoesNotContain("<form", noChoice);
        Assert.Contains("class=\"dcr-badge\"", noChoice);
        Assert.Contains("http-equiv=\"Content-Security-Policy\"", employee);
        var shared = InlineStyle(owner);
        Assert.Equal(shared, InlineStyle(employee));
        Assert.Equal(shared, InlineStyle(noChoice));
    }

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
        Assert.DoesNotMatch("publication-[0-9]+-request-ref", html);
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
    [InlineData("en", "Waiting for the owner", "Approved. Connection is still unavailable.", "Dec", "Publication approved on", "Request expires on",
        "Cancel this attempt", "leaves your existing requests in place", "The app may time out", "withdraw a request", "Request reference")]
    [InlineData("ru", "Ожидает решения владельца", "Одобрено. Подключение пока недоступно.", "дек", "Публикация одобрена", "Заявка действует до",
        "Отменить эту попытку", "не отзывает отправленные заявки", "может истечь время ожидания", "отозвать заявку", "Идентификатор запроса")]
    [InlineData("es", "Pendiente de la decisión del propietario", "Aprobada. La conexión aún no está disponible.", "dic", "Publicación aprobada el", "La solicitud vence el",
        "Cancelar este intento", "no retira las solicitudes ya enviadas", "agotar su tiempo de espera", "retirar la solicitud", "Referencia de la solicitud")]
    public void AllExistingRequestsShowOriginalDeadlinesAndOnlyAllowCancelingTheAttempt(
        string language, string pending, string approved, string month, string publicationApprovalLabel, string deadlineLabel,
        string cancel, string cancelNote, string timeout, string withdraw, string requestReference)
    {
        var first = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, false, RequestDeadline) };
        var second = first with
        {
            OrganizationName = "Namesake org",
            SpaceName = "Maintenance",
            Owner = "Other owner",
            Reference = "fe98bc76",
            Revision = "459987bc",
            Mode = "localProfile",
            Existing = new(SecondRequestId, true, RequestDeadline.AddSeconds(1)),
        };
        var offer = new MemberConsentOffer("return-attempt", "Employee", [first, second], MemberRequestMode.Available, 2);
        var consent = Consent() with { RequestsOfflineAccess = true };
        var html = MemberConsentPage.Render(Context(language), consent, offer, OAuthFields, Antiforgery);

        Assert.Contains($"""<html lang="{language}">""", html);
        var rows = Regex.Matches(html, """<li [^>]*data-request-status="([^"]+)">(.*?)</li>""", RegexOptions.Singleline);
        Assert.Collection(rows,
            row => AssertRequestRow(row, first, 0, "pending", pending, "2026-12-09T21:20:00.1234567Z", "21:20:00"),
            row => AssertRequestRow(row, second, 1, "approved", approved, "2026-12-09T21:20:01.1234567Z", "21:20:01"));
        Assert.DoesNotContain(SecondRequestId.ToString("D"), rows[0].Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(FirstRequestId.ToString("D"), rows[1].Value, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Regex.Matches(html, FirstRequestId.ToString("D"), RegexOptions.IgnoreCase));
        Assert.Single(Regex.Matches(html, SecondRequestId.ToString("D"), RegexOptions.IgnoreCase));

        Assert.Contains("""id="callback-number">""", html);
        Assert.Contains($"<code><bdi>{Resource}</bdi></code>", html);
        Assert.Contains("<code>korat:mcp</code>, <code>offline_access</code>", html);
        Assert.Contains(OAuthFields, html);
        Assert.Contains($"""name="__RequestVerificationToken" value="{WebUtility.HtmlEncode(Antiforgery)}" """, html);
        Assert.Contains("""name="korat_member_attempt" value="return-attempt" """, html);
        Assert.DoesNotContain("<fieldset", html);
        Assert.DoesNotContain("publication-hint", html);
        Assert.DoesNotContain("member-effect", html);
        Assert.DoesNotContain("korat_publication", html);
        var button = Assert.Single(Regex.Matches(html, """<button[^>]*>.*?</button>""")).Value;
        Assert.Equal($"""<button type="submit" name="submit" value="member_deny" formnovalidate aria-describedby="request-cancel-note">{cancel}</button>""", button);
        Assert.Contains(timeout, html);
        Assert.Contains(withdraw, html);
        Assert.Contains(cancelNote, html);
        Assert.Equal("""<a href="/app/catalog">""", Assert.Single(Regex.Matches(html, """<a href="[^"]*">""")).Value);
        Assert.DoesNotContain("<script", html);

        void AssertRequestRow(Match row, MemberConsentOption item, int index, string state, string text, string datetime, string time)
        {
            Assert.Equal(state, row.Groups[1].Value);
            var body = row.Groups[2].Value;
            Assert.Contains($"<strong>{text}</strong>", body);
            Assert.Contains(item.Name, body);
            Assert.Contains(item.OrganizationName, body);
            Assert.Contains(item.SpaceName, body);
            Assert.Contains($"<bdi>{WebUtility.HtmlEncode(item.Owner)}</bdi>", body);
            Assert.Contains($"<code><bdi>{item.Revision}</bdi></code>", body);
            Assert.Contains($"<code><bdi>{item.Reference}</bdi></code>", body);
            AssertRequestReference(body, index, item.Existing!.RequestId, requestReference);
            Assert.Contains($"""{publicationApprovalLabel} <time datetime="2026-12-09T11:20:00.0000000Z">""", body);
            Assert.Contains($"""{deadlineLabel} <time datetime="{datetime}" data-request-expiry>""", body);
            Assert.Matches($"""data-request-expiry>09 {month}\.? 2026, {time} UTC</time>""", body);
            Assert.DoesNotContain("<input", body);
            Assert.DoesNotContain("<button", body);
            Assert.DoesNotContain("<label", body);
        }
    }

    [Theory]
    [InlineData("en", "Choose another publication")]
    [InlineData("ru", "Выберите другую публикацию")]
    [InlineData("es", "Elige otra publicación")]
    public void MixedOffersSeparateNamesakesAndRequireAnExplicitNewChoice(string language, string legend)
    {
        var matched = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, false, RequestDeadline) };
        var selectable = ReviewablePublication with { Key = "fresh-key", Reference = "fresh-ref" };
        var consent = Consent(owned: [new("personal-space", "Personal Space")]);
        var offer = new MemberConsentOffer("return-attempt", "Employee", [selectable, matched], MemberRequestMode.Available);
        var html = MemberConsentPage.Render(Context(language), consent, offer, OAuthFields, Antiforgery);

        var existing = Assert.Single(Regex.Matches(html, """<li [^>]*data-request-status="pending">.*?</li>""", RegexOptions.Singleline));
        Assert.Contains(matched.Reference, existing.Value);
        Assert.Contains($"<code><bdi>{FirstRequestId:D}</bdi></code>", existing.Value);
        Assert.Contains("publication-1-request-ref", existing.Value);
        Assert.DoesNotContain("publication-0-request-ref", html);
        Assert.Single(Regex.Matches(html, FirstRequestId.ToString("D"), RegexOptions.IgnoreCase));
        Assert.DoesNotContain(selectable.Reference, existing.Value);
        Assert.DoesNotContain(selectable.Key!, existing.Value);
        Assert.True(existing.Index < html.IndexOf("<form", StringComparison.Ordinal));
        Assert.Contains($"<legend>{legend}</legend>", html);
        var radio = Assert.Single(Regex.Matches(html, """<input type="radio" name="korat_publication"[^>]*>""")).Value;
        Assert.Contains("""name="korat_publication" value="fresh-key" required""", radio);
        Assert.DoesNotContain(" checked", radio);
        Assert.Contains("publication-0-ref", radio);
        Assert.Contains("""id="publication-0-ref">""", html);
        Assert.Contains("""id="publication-1-ref">""", html);
        Assert.Contains("""<code><bdi>fresh-ref</bdi></code>""", html);
        Assert.Contains("""name="submit" value="member_request" """, html);
        Assert.Contains("""name="submit" value="member_deny" formnovalidate""", html);
        Assert.Contains("""id="owned-consent" method="post" """, html);
        WebLanguageTests.AssertOwnerChoices(html, consent.Choices, singleDefault: false);
        Assert.Contains("""name="submit" value="allow" """, html);
        Assert.Single(Regex.Matches(html, """<a href="/app/catalog">"""));
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("tabindex=", html);
    }

    [Theory]
    [InlineData("en", "same app", "Check your connection", "Saving consent does not grant")]
    [InlineData("ru", "того же приложения", "Проверьте подключение", "Сохранение согласия не даёт")]
    [InlineData("es", "misma aplicación", "Comprueba la conexión", "Guardar el consentimiento no concede")]
    public void ConfirmationGuidanceDistinguishesRequestConnectAndUncertainResult(
        string language, string restart, string heading, string receiptOnly)
    {
        var ctx = Context(language);
        var first = new MemberConsentOffer("attempt", "Employee", [ReviewablePublication],
            MemberRequestMode.Available, CanReturnToConnect: true);
        Assert.Contains(restart, MemberConsentPage.Render(ctx, Consent(), first, OAuthFields, Antiforgery));
        Assert.Contains(restart, MemberConsentPage.RequestResult(ctx, true, canReturnToConnect: true));
        Assert.DoesNotContain(restart, MemberConsentPage.RequestResult(ctx, true));
        var ready = first with
        {
            ActivationAttempt = "activate",
            Options = [ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline, "key") }]
        };
        var html = MemberConsentPage.Render(ctx, Consent(), ready, OAuthFields, Antiforgery);
        Assert.Contains("member_activate", html);
        Assert.DoesNotContain(receiptOnly, html);
        var check = MemberConsentPage.CheckConnection(ctx);
        Assert.Contains(heading, check);
        Assert.Contains("href=\"/app/catalog\"", check);
        Assert.DoesNotContain("<form", check);
        Assert.DoesNotContain("https://", check);
    }

    [Theory]
    [InlineData("en", "The app didn’t ask to stay connected. The connection lasts about an hour.",
        "the app can renew its connection without you", "24 hours", "Confirmed access lasts until it is revoked.")]
    [InlineData("ru", "Приложение не запросило продление подключения. Подключение действует около часа",
        "оно продлевает подключение без вашего участия", "24 часа", "Подтверждённый доступ действует до отзыва.")]
    [InlineData("es", "La aplicación no ha pedido mantener la conexión. La conexión dura aproximadamente una hora",
        "la aplicación puede renovar la conexión", "24 horas", "El acceso confirmado dura hasta que se revoque.")]
    public void ConnectionLimitsAreShownBeforeSendingAndWhileWaiting(
        string language, string online, string renewable, string deadline, string access)
    {
        var waiting = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, false, RequestDeadline) };
        var used = waiting with { Existing = new(SecondRequestId, true, MemberActivation.UntilRevoked, Consumed: true) };
        foreach (var offline in new[] { false, true })
        {
            var consent = Consent() with { RequestsOfflineAccess = offline };
            string Page(MemberConsentOffer offer) =>
                MemberConsentPage.Render(Context(language), consent, offer, OAuthFields, Antiforgery);
            void AssertLimit(string part)
            {
                Assert.Contains(offline ? renewable : online, part);
                Assert.DoesNotContain(offline ? online : renewable, part);
            }

            var offer = new MemberConsentOffer("attempt", "Employee", [ReviewablePublication, waiting, used],
                MemberRequestMode.Available, CanReturnToConnect: true);
            var html = Page(offer);
            // The button announces the whole block, including the three different limits.
            Assert.Contains("""value="member_request" class="primary" aria-describedby="member-effect">""", html);
            var effect = Assert.Single(Regex.Matches(html, """<div id="member-effect" class="effect">(.*?)</div>""",
                RegexOptions.Singleline)).Value;
            AssertLimit(effect);
            Assert.Contains(deadline, effect);
            Assert.Contains(access, effect);
            var rows = Regex.Matches(html, """<li [^>]*data-request-status="([^"]+)">.*?</li>""", RegexOptions.Singleline);
            Assert.Equal(["pending", "consumed"], rows.Select(row => row.Groups[1].Value));
            AssertLimit(rows[0].Value);
            Assert.DoesNotContain(online, rows[1].Value);
            Assert.DoesNotContain(renewable, rows[1].Value);

            // No promise where an approval cannot connect the app yet, or only a receipt is saved.
            foreach (var other in new[]
            {
                Page(offer with { CanReturnToConnect = false }),
                Page(offer with { Options = [ReviewablePublication], RequestMode = MemberRequestMode.ReceiptOnly }),
            })
            {
                Assert.DoesNotContain(online, other);
                Assert.DoesNotContain(renewable, other);
            }
        }
    }

    [Theory]
    [InlineData("en", "Could not confirm that the request was sent", "The request may have been saved.",
        "Could not confirm the cancellation", "This attempt won’t connect the app.")]
    [InlineData("ru", "Не удалось подтвердить отправку", "Запрос мог сохраниться.",
        "Не удалось подтвердить отмену", "Эта попытка не подключит приложение.")]
    [InlineData("es", "No se pudo confirmar el envío", "Es posible que la solicitud se haya guardado.",
        "No se pudo confirmar la cancelación", "Este intento no conectará la aplicación.")]
    public void UncertainResultsPointToTheCatalogOnlyForASentRequest(
        string language, string send, string maySave, string cancel, string cancelEffect)
    {
        var sent = MemberConsentPage.UncertainResult(Context(language), send: true);
        Assert.Contains($"<h1>{send}</h1>", sent);
        Assert.Contains(maySave, sent);
        Assert.Single(Regex.Matches(sent, """<a href="/app/catalog">[^<]+</a>"""));
        var cancelled = MemberConsentPage.UncertainResult(Context(language), send: false);
        Assert.Contains($"<h1>{cancel}</h1>", cancelled);
        Assert.Contains(cancelEffect, cancelled);
        Assert.DoesNotContain(send, cancelled);
        Assert.DoesNotContain(maySave, cancelled);
        foreach (var html in new[] { sent, cancelled })
        {
            Assert.Contains($"""<html lang="{language}">""", html);
            Assert.DoesNotContain("<form", html);
            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("http-equiv=\"refresh\"", html);
        }
    }

    [Theory]
    [InlineData("en", "Connect", "Approved. Ready to connect.", "Access lasts until it is revoked.",
        "After about two weeks without use, it needs a new request", "The connection lasts about an hour.", "Callback number", "Request reference")]
    [InlineData("ru", "Подключить", "Одобрено. Можно подключить.", "Доступ действует до отзыва.",
        "Примерно после двух недель без использования понадобятся новая заявка", "Подключение действует около часа", "Номер адреса возврата", "Идентификатор запроса")]
    [InlineData("es", "Conectar", "Aprobada. Ya puedes conectar el servicio.", "El acceso dura hasta que se revoque.",
        "Tras unas dos semanas sin uso, necesitará una nueva solicitud", "La conexión dura aproximadamente una hora", "Número de URL de retorno", "Referencia de la solicitud")]
    public void OneApprovalOffersLocalizedConfirmationWithTheValidatedPermissionsAndDeadline(
        string language, string connect, string ready, string untilRevoked, string renewal, string noRenewal,
        string callback, string requestReference)
    {
        const string account = """Employee <fixture>""";
        var app = new string('A', 290) + " & \"fixture\"";
        const string activationAttempt = "activation & \"attempt\"";
        const string activationKey = """activation <key>""";
        var approved = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline, activationKey) };
        var offer = new MemberConsentOffer("normal-attempt", account, [approved], MemberRequestMode.Available,
            ActivationAttempt: activationAttempt);

        foreach (var requestedOffline in new[] { false, true })
        {
            var html = MemberConsentPage.Render(Context(language), Consent(app: app) with { RequestsOfflineAccess = requestedOffline },
                offer, OAuthFields, Antiforgery);
            var forms = Regex.Matches(html, """<form id="([^"]+)"[^>]*>(.*?)</form>""", RegexOptions.Singleline);
            Assert.Equal(2, forms.Count);
            Assert.Equal(2, Regex.Matches(html, "<form ").Count);
            Assert.Equal("publication-0-activation", forms[0].Groups[1].Value);
            Assert.Equal("member-consent", forms[1].Groups[1].Value);
            var activation = forms[0].Groups[2].Value;
            var cancel = forms[1].Groups[2].Value;
            Assert.Contains("""method="post" action="/connect/authorize" autocomplete="off">""", forms[0].Value);
            Assert.Contains($"<strong>{ready}</strong>", html);
            var row = Assert.Single(Regex.Matches(html, """<li [^>]*data-request-status="approved">.*?</li>""",
                RegexOptions.Singleline));
            AssertRequestReference(row.Value, 0, FirstRequestId, requestReference);
            Assert.Contains($"<dd><bdi>{WebUtility.HtmlEncode(account)}</bdi></dd>", activation);
            Assert.Contains($"<dd><bdi>{WebUtility.HtmlEncode(app)}</bdi></dd>", activation);
            Assert.DoesNotContain(account, html);
            Assert.DoesNotContain(app, html);
            Assert.Contains($"""<div id="callback-number"><dt>{callback}</dt><dd>1</dd></div>""", html);
            Assert.Contains("""<time datetime="2026-12-09T21:20:00.1234567Z" data-request-expiry>""", html);
            Assert.Contains("<code>korat:mcp</code>", html);
            Assert.Equal(requestedOffline, html.Contains("<code>offline_access</code>", StringComparison.Ordinal));
            Assert.Contains(untilRevoked, activation);
            Assert.Equal(requestedOffline, activation.Contains(renewal, StringComparison.Ordinal));
            Assert.Equal(!requestedOffline, activation.Contains(noRenewal, StringComparison.Ordinal));
            Assert.Contains(OAuthFields, activation);
            Assert.Contains($"""name="__RequestVerificationToken" value="{WebUtility.HtmlEncode(Antiforgery)}" """, activation);
            Assert.Contains($"""name="korat_member_attempt" value="{WebUtility.HtmlEncode(activationAttempt)}" """, activation);
            Assert.Contains($"""name="korat_activation" value="{WebUtility.HtmlEncode(activationKey)}" """, activation);
            Assert.DoesNotContain(activationAttempt, html);
            Assert.DoesNotContain(activationKey, html);
            Assert.DoesNotContain("korat_publication", activation);
            Assert.DoesNotContain("korat_space", activation);
            Assert.Contains($"<span id=\"publication-0-connect\">{connect}</span></button>", activation);
            var button = Assert.Single(Regex.Matches(activation, """<button [^>]*value="member_activate"[^>]*>""")).Value;
            var references = Regex.Matches(button, """aria-(?:labelledby|describedby)="([^"]+)"(?=\s|>)""")
                .SelectMany(match => match.Groups[1].Value.Split(' '));
            Assert.Contains("publication-0-expiry", references);
            Assert.Contains("publication-0-renewal", references);
            Assert.Contains("publication-0-request-ref", references);
            Assert.All(references, id => Assert.Single(Regex.Matches(html, $""" id="{Regex.Escape(id)}"(?=[ >])""")));
            Assert.Contains("""name="korat_member_attempt" value="normal-attempt" """, cancel);
            Assert.Contains("""name="submit" value="member_deny" """, cancel);
            Assert.DoesNotContain("member_request", html);
            Assert.DoesNotContain("member_confirm", html);
            Assert.DoesNotContain("type=\"radio\"", html);
            Assert.DoesNotContain("autofocus", html);
            Assert.DoesNotContain("<script", html);
            Assert.Contains("grid-template-columns: repeat(auto-fit, minmax(min(100%, 10rem), 1fr))", html);
            Assert.Contains("overflow-wrap: anywhere", html);
        }
    }

    [Fact]
    public void ActivationsPostOnlyTheirOwnNamesakeAndKeepOtherDecisionsSeparate()
    {
        var first = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline, "activation-a") };
        var second = first with { Reference = "second-ref", Existing = new(SecondRequestId, true, RequestDeadline.AddHours(1), "activation-b") };
        var pending = first with { Reference = "pending-ref", Existing = new(ThirdRequestId, false, RequestDeadline, "pending-key") };
        var consumed = first with { Reference = "consumed-ref", Existing = new(FourthRequestId, true, RequestDeadline, "consumed-key", Consumed: true) };
        var fresh = ReviewablePublication with { Reference = "fresh-ref" };
        var offer = new MemberConsentOffer("normal-attempt", "Employee", [first, second, pending, consumed, fresh],
            MemberRequestMode.Available, CallbackNumber: 3, ActivationAttempt: "activation-attempt");

        var html = MemberConsentPage.Render(Context("en"), Consent(owned: [new("personal-space", "Personal Space")]),
            offer, OAuthFields, Antiforgery);

        var rows = Regex.Matches(html, """<li [^>]*data-request-status="([^"]+)">.*?</li>""", RegexOptions.Singleline);
        Assert.Equal(new[] { "approved", "approved", "pending", "consumed" }, rows.Select(row => row.Groups[1].Value));
        Guid[] expectedIds = [FirstRequestId, SecondRequestId, ThirdRequestId, FourthRequestId];
        for (var index = 0; index < expectedIds.Length; index++)
        {
            var requestId = expectedIds[index];
            AssertRequestReference(rows[index].Value, index, requestId, "Request reference");
            Assert.Single(Regex.Matches(html, requestId.ToString("D"), RegexOptions.IgnoreCase));
        }
        Assert.DoesNotContain("publication-4-request-ref", html);
        Assert.Contains(first.Reference, rows[0].Value);
        Assert.Contains("""name="korat_activation" value="activation-a" />""", rows[0].Value);
        Assert.DoesNotContain("activation-b", rows[0].Value);
        Assert.DoesNotContain(second.Reference, rows[0].Value);
        Assert.Contains(second.Reference, rows[1].Value);
        Assert.Contains("""name="korat_activation" value="activation-b" />""", rows[1].Value);
        Assert.DoesNotContain("""name="korat_activation" value="activation-a" />""", rows[1].Value);
        Assert.DoesNotContain(first.Reference, rows[1].Value);
        Assert.Contains("This approval has already been used.", rows[3].Value);
        Assert.Contains("Check the connection in your app.", rows[3].Value);
        Assert.DoesNotContain("<form", rows[2].Value);
        Assert.DoesNotContain("<form", rows[3].Value);
        Assert.DoesNotContain("pending-key", html);
        Assert.DoesNotContain("consumed-key", html);
        Assert.Contains("""<div id="callback-number"><dt>Callback number</dt><dd>3</dd></div>""", html);
        var forms = Regex.Matches(html, """<form id="([^"]+)"[^>]*>(.*?)</form>""", RegexOptions.Singleline);
        Assert.Equal(new[] { "publication-0-activation", "publication-1-activation", "member-consent", "owned-consent" },
            forms.Select(form => form.Groups[1].Value));
        Assert.Equal(forms.Count, Regex.Matches(html, "<form ").Count);
        Assert.All(forms, form => Assert.DoesNotContain("<form ", form.Groups[2].Value));
        var request = forms[2].Groups[2].Value;
        Assert.Contains("""name="submit" value="member_request" """, request);
        Assert.Contains("""name="submit" value="member_deny" """, request);
        Assert.Contains("""name="korat_publication" value="fixture-key-a" required""", request);
        Assert.Contains("confirm access within that time. Confirmed access lasts until it is revoked.", request);
        Assert.DoesNotContain(" checked", request);
        Assert.DoesNotContain("korat_activation", request);
        Assert.DoesNotContain("activation-attempt", request);
        Assert.DoesNotContain("korat_activation", forms[3].Value);
        Assert.Contains("""name="submit" value="allow" """, forms[3].Value);
        Assert.Single(Regex.Matches(html, """<a href="/app/catalog">"""));
    }

    [Theory]
    [InlineData(null, "approval-key", true, (int)MemberRequestMode.Available, false)]
    [InlineData(" ", "approval-key", true, (int)MemberRequestMode.Available, false)]
    [InlineData("normal-attempt", "approval-key", true, (int)MemberRequestMode.Available, false)]
    [InlineData("activation-attempt", null, true, (int)MemberRequestMode.Available, false)]
    [InlineData("activation-attempt", " ", true, (int)MemberRequestMode.Available, false)]
    [InlineData("activation-attempt", "approval-key", false, (int)MemberRequestMode.Available, false)]
    [InlineData("activation-attempt", "approval-key", true, (int)MemberRequestMode.Disabled, false)]
    [InlineData("activation-attempt", "approval-key", true, (int)MemberRequestMode.ReceiptOnly, false)]
    [InlineData("activation-attempt", "approval-key", true, (int)MemberRequestMode.Available, true)]
    public void IncompleteOrIneligibleActivationLeavesTheExistingFlowIntact(string? attempt, string? key, bool approved,
        int mode, bool dcr)
    {
        var baseline = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, approved, RequestDeadline) };
        var option = baseline with { Existing = baseline.Existing! with { ActivationKey = key } };
        var offer = new MemberConsentOffer("normal-attempt", "Employee", [baseline], (MemberRequestMode)mode);
        var consent = Consent(dcr: dcr);

        Assert.Equal(MemberConsentPage.Render(Context("en"), consent, offer, OAuthFields, Antiforgery),
            MemberConsentPage.Render(Context("en"), consent, offer with { Options = [option], ActivationAttempt = attempt },
                OAuthFields, Antiforgery));
    }

    [Fact]
    public void DuplicateActivationKeysDoNotOfferAnAmbiguousConfirmation()
    {
        var normal = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline) };
        var approved = normal with { Existing = new(FirstRequestId, true, RequestDeadline, "same-key") };
        var normalOther = normal with { Reference = "other-ref", Existing = normal.Existing! with { RequestId = SecondRequestId } };
        var approvedOther = approved with { Reference = "other-ref", Existing = approved.Existing! with { RequestId = SecondRequestId } };
        var offer = new MemberConsentOffer("normal-attempt", "Employee", [normal, normalOther], MemberRequestMode.Available);

        Assert.Equal(MemberConsentPage.Render(Context("en"), Consent(), offer, OAuthFields, Antiforgery),
            MemberConsentPage.Render(Context("en"), Consent(), offer with { Options = [approved, approvedOther], ActivationAttempt = "activation-attempt" },
                OAuthFields, Antiforgery));
    }

    [Theory]
    [InlineData("en", "This approval has already been used.", "Check the connection in your app.", "Request reference")]
    [InlineData("ru", "Это одобрение уже использовано.", "Проверьте подключение в приложении.", "Идентификатор запроса")]
    [InlineData("es", "Esta aprobación ya se utilizó.", "Comprueba la conexión en la aplicación.", "Referencia de la solicitud")]
    public void ConsumedApprovalShowsHowToCheckTheConnectionWithoutReissuing(string language, string used, string check, string requestReference)
    {
        var consumed = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline, Consumed: true) };
        var offer = new MemberConsentOffer("attempt", "Employee", [consumed], MemberRequestMode.Available);

        var html = MemberConsentPage.Render(Context(language), Consent(), offer, OAuthFields, Antiforgery);

        var intro = Assert.Single(Regex.Matches(html,
            $"<h1>{Regex.Escape(used)}</h1>\\s*<p class=\"lede\">{Regex.Escape(check)}</p>"));
        Assert.Single(Regex.Matches(html, "<h1>"));
        var context = html.IndexOf("<section class=\"context\"", StringComparison.Ordinal);
        var row = Assert.Single(Regex.Matches(html, """<li [^>]*data-request-status="consumed">.*?</li>""", RegexOptions.Singleline));
        Assert.True(intro.Index + intro.Length <= context && context < row.Index);
        Assert.Contains("<dd><bdi>Fixture app</bdi></dd>", html);
        Assert.Contains($"<strong>{used}</strong>", row.Value);
        Assert.Contains(consumed.Name, row.Value);
        AssertRequestReference(row.Value, 0, FirstRequestId, requestReference);
        Assert.Contains("""<a href="/app/catalog">""", html);
        Assert.DoesNotContain("korat_activation", html);
        Assert.DoesNotContain("member_activate", html);
        Assert.DoesNotContain("member_request", html);
    }

    [Theory]
    [InlineData("en", "Consent to connect an app", "This approval has already been used.")]
    [InlineData("ru", "Согласие на подключение приложения", "Это одобрение уже использовано.")]
    [InlineData("es", "Consentimiento para conectar una aplicación", "Esta aprobación ya se utilizó.")]
    public void OtherApprovalStatesKeepTheConsentHeading(string language, string heading, string used)
    {
        var consumed = ReviewablePublication with { Key = null, Existing = new(FirstRequestId, true, RequestDeadline, Consumed: true) };
        var pending = consumed with { Reference = "pending-ref", Existing = new(SecondRequestId, false, RequestDeadline) };
        var ready = consumed with { Reference = "ready-ref", Existing = new(ThirdRequestId, true, RequestDeadline, "ready-key") };
        var fresh = ReviewablePublication with { Reference = "fresh-ref" };
        var offer = new MemberConsentOffer("attempt", "Employee", [], MemberRequestMode.Available,
            ActivationAttempt: "activation-attempt");

        var consumedOther = consumed with { Reference = "other-consumed-ref", Existing = consumed.Existing! with { RequestId = FourthRequestId } };
        var pendingConsumed = pending with { Existing = pending.Existing! with { Consumed = true } };
        MemberConsentOption[][] options =
        [
            [pending], [pendingConsumed], [ready],
            [consumed, fresh], [fresh, consumed], [consumed, ready], [ready, consumed],
            [consumed, pending], [pending, consumed], [consumed, consumedOther],
        ];
        foreach (var items in options)
        {
            var html = MemberConsentPage.Render(Context(language), Consent(), offer with { Options = items }, OAuthFields, Antiforgery);

            Assert.Equal($"<h1>{heading}</h1>", Assert.Single(Regex.Matches(html, "<h1>.*?</h1>")).Value);
            Assert.DoesNotContain($"<h1>{used}</h1>", html);
            Assert.Equal(items.Contains(consumed), html.Contains($"<strong>{used}</strong>", StringComparison.Ordinal));
            Assert.Equal(items.Contains(ready), html.Contains("value=\"member_activate\"", StringComparison.Ordinal));
            Assert.Equal(items.Contains(fresh), html.Contains("value=\"member_request\"", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("ambiguous-key", true, (int)MemberRequestMode.Available, false)]
    [InlineData("", true, (int)MemberRequestMode.Available, false)]
    [InlineData(null, false, (int)MemberRequestMode.Available, false)]
    [InlineData(" ", false, (int)MemberRequestMode.ReceiptOnly, false)]
    [InlineData(null, true, (int)MemberRequestMode.ReceiptOnly, false)]
    [InlineData(null, true, (int)MemberRequestMode.Disabled, false)]
    [InlineData(null, true, (int)MemberRequestMode.Available, true)]
    public void InvalidKeyAndExistingRequestCombinationsRenderTheUnavailableResult(
        string? key, bool existing, int mode, bool dcr)
    {
        var option = ReviewablePublication with { Key = key, Existing = existing ? new(FirstRequestId, true, RequestDeadline) : null };
        var offer = new MemberConsentOffer("attempt", "Employee", [option], (MemberRequestMode)mode);
        var html = MemberConsentPage.Render(Context("en"), Consent(dcr: dcr), offer, OAuthFields, Antiforgery);

        Assert.Contains("This request is no longer available", html);
        Assert.DoesNotContain("<form ", html);
        Assert.DoesNotContain("<li class=\"existing-request\"", html);
        Assert.DoesNotContain("<a href=", html);
        Assert.DoesNotContain(option.Name, html);
        Assert.DoesNotMatch("publication-[0-9]+-request-ref", html);
        Assert.DoesNotContain(FirstRequestId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExistingRequestWithAnEmptyRequestIdCannotRenderAReferenceOrOfferAnAction()
    {
        var existing = ReviewablePublication with { Key = null, Existing = new(Guid.Empty, true, RequestDeadline, "key") };
        var html = MemberConsentPage.Render(Context("en"), Consent(), new("attempt", "Employee", [existing],
            MemberRequestMode.Available, ActivationAttempt: "activation-attempt"), OAuthFields, Antiforgery);

        Assert.Contains("This request is no longer available", html);
        Assert.DoesNotContain("<form ", html);
        Assert.DoesNotMatch("publication-[0-9]+-request-ref", html);
        Assert.DoesNotContain(Guid.Empty.ToString("D"), html);
    }

    private static void AssertRequestReference(string row, int index, Guid requestId, string label)
    {
        var reference = Assert.Single(Regex.Matches(row, """<span id="publication-[0-9]+-request-ref">.*?</span>"""));
        Assert.Equal($"""<span id="publication-{index}-request-ref">{label} <code><bdi>{requestId:D}</bdi></code></span>""",
            reference.Value);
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

    [Theory]
    [InlineData("en", "Access → Connected apps", "Client ID")]
    [InlineData("ru", "Доступы → Приложения", "Идентификатор клиента")]
    [InlineData("es", "Acceso → Aplicaciones conectadas", "Identificador del cliente")]
    public void OwnedNamesakesShowTheirOwnIdsOnlyInTheOwnerForm(string language, string appList, string clientLabel)
    {
        var consent = Consent(owned:
        [
            new("83aeb986611b4e3ebbf6892e145b9001", "Atlas"),
            new("83aeb986611b4e3ebbf6892e145b9002", "Atlas"),
        ]);
        var prefix = new string('i', 280) + "<&>\"";
        foreach (var clientId in new[] { prefix + "1", prefix + "2" })
        {
            var encodedId = WebUtility.HtmlEncode(clientId);
            var fields = OAuthFields.Replace("synthetic-client", encodedId, StringComparison.Ordinal);
            var html = MemberConsentPage.Render(Context(language), consent with { ClientId = clientId },
                new("attempt", "Employee", [Publication]), fields, Antiforgery);

            var owner = Assert.Single(Regex.Matches(html, """<form id="owned-consent"[^>]*>.*?</form>""", RegexOptions.Singleline));
            WebLanguageTests.AssertOwnerChoices(owner.Value, consent.Choices, singleDefault: false);
            WebLanguageTests.AssertOwnerClientConfirmation(html, clientId, clientLabel);
            Assert.Contains(appList, owner.Value);
            Assert.Contains(fields, owner.Value);
            Assert.DoesNotContain("korat_publication", owner.Value);
            var outside = html.Remove(owner.Index, owner.Length);
            Assert.Contains($"<bdi>{encodedId}</bdi>", outside);
            Assert.DoesNotContain(clientId, html);
            Assert.DoesNotContain("class=\"consent-client-confirmation\"", outside);
            Assert.All(consent.Choices, space => Assert.DoesNotContain(space.Id, outside));
            Assert.DoesNotContain("name=\"korat_space\"", outside);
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
        Assert.Contains("<legend>Select a Space you own</legend>", owned);
        WebLanguageTests.AssertOwnerChoices(owned, [new("mine", "Personal")], singleDefault: false);
        WebLanguageTests.AssertOwnerClientConfirmation(html, "synthetic-client", "Client ID");
        Assert.Equal(Regex.Matches(OAuthFields, "<input ").Count + 2, Regex.Matches(owned, "<input ").Count);
        Assert.Equal(2, Regex.Matches(owned, "<button ").Count);
        Assert.DoesNotContain("<select", owned);
        Assert.DoesNotContain("<textarea", owned);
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
            Assert.DoesNotContain("class=\"consent-client-confirmation\"", html);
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
    [InlineData("KORAT_ACTIVATION")]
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
