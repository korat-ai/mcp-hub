using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Korat.Auth.Tests;

public sealed class WebLanguageTests
{
    [Theory]
    [InlineData("https", "es", "ru", "es")]
    [InlineData("http", "es", "ru", "ru")]
    [InlineData("https", "ES", "ru", "ru")]
    [InlineData("https", "es-MX", "ru", "ru")]
    [InlineData("https", "", "es-419", "es")]
    [InlineData("https", "unknown", null, "en")]
    [InlineData("https", null, "de-DE, es-419;q=0.9, ru-RU;q=0.5, en;q=0.2", "es")]
    [InlineData("https", null, "es-ES;q=0.4, RU-ru;q=0.8", "ru")]
    [InlineData("https", null, "en;q=0.8, es-MX", "es")]
    [InlineData("https", null, "ru;q=0.8, es;q=0.8", "ru")]
    [InlineData("https", null, "es;q=0, ru;q=0.2", "ru")]
    [InlineData("https", null, "es;q=0, ru;q=0, *;q=1", "en")]
    [InlineData("https", null, "ru;q=invalid, es;q=0.6", "es")]
    [InlineData("https", null, "es;q=1.1, ru;q=0.6", "ru")]
    [InlineData("https", null, "ru--RU, es-419;q=0.6", "es")]
    [InlineData("https", null, "es-Latn-419", "es")]
    [InlineData("https", null, "???", "en")]
    [InlineData("https", null, null, "en")]
    public void ResolvesSupportedLanguage(string scheme, string? preference, string? header, string expected)
    {
        var context = CreateRequest(preference, header);
        context.Request.Scheme = scheme;
        Assert.Equal(expected, WebLanguage.Resolve(context.Request));
    }

    [Fact]
    public void UsesFirstRangeAcrossHeaderLines()
    {
        var context = CreateRequest();
        context.Request.Headers.AcceptLanguage = new(["es-419;q=0.8", "ru-RU;q=0.8"]);
        Assert.Equal("es", WebLanguage.Resolve(context.Request));
    }

    [Theory]
    [InlineData("en", "Authorize access", "Unverified", "Select a Space", "Allow", "Deny")]
    [InlineData("ru", "Разрешение на доступ", "Непроверенное приложение", "Выберите пространство", "Разрешить", "Отклонить")]
    [InlineData("es", "Autorizar acceso", "Aplicación sin verificar", "Selecciona un espacio", "Permitir", "Denegar")]
    public void ConsentPickerLocalizesPresentationAndPreservesForm(
        string language, string heading, string warning, string placeholder, string allow, string deny)
    {
        var context = CreateRequest(language, "de");
        const string injection = "<script>fixture</script>";
        const string resource = "https://app.example.test/mcp?x=%26&y=%3C";
        var originalFields = new Dictionary<string, string>
        {
            ["client_id"] = "synthetic-client",
            ["scope"] = "korat:mcp offline_access",
            ["resource"] = resource,
            ["redirect_uri"] = "https://client.example.test/callback?code=%2B&state=exactly+as%20requested",
            ["response_type"] = "code",
            ["code_challenge"] = "synthetic-pkce-challenge",
            ["code_challenge_method"] = "S256",
            ["state"] = $"""&"{injection}+%3C""",
            ["consent_retry"] = "1",
            ["extra<&\""] = "Fixture",
        };
        context.Request.QueryString = QueryString.Create(originalFields
            .Select(field => new KeyValuePair<string, string?>(field.Key, field.Value))
            .Concat([
                new("korat_space", "forged-space"),
                new("submit", "forged-submit"),
                new("__RequestVerificationToken", "forged-token"),
            ]));
        var choices = new KoratAuthorizeEndpoints.SpaceChoice[]
        {
            new("83aeb986611b4e3ebbf6892e145b9001", new string('a', 256) + injection),
            new("83aeb986611b4e3ebbf6892e145b9002", "Runbooks"),
        };
        var consent = new KoratAuthorizeEndpoints.ConsentRequestContext(
            null, choices, resource, "synthetic-client", new object(), injection, IsDcrClient: true);
        const string token = "synthetic-antiforgery-token";

        var html = KoratAuthorizeEndpoints.RenderConsentPage(context, consent, token);
        Assert.Contains($"<html lang=\"{language}\">", html);
        Assert.Contains($"<h1>{heading}</h1>", html);
        Assert.Contains("<form method=\"post\" action=\"/connect/authorize\">", html);
        Assert.Contains("<span class=\"scope\">korat:mcp</span>", html);
        Assert.Contains(warning, html);
        Assert.Contains($"<legend>{placeholder}</legend>", html);
        Assert.Contains("<bdi>synthetic-client</bdi>", html);
        AssertOwnerChoices(html, choices, singleDefault: false);
        Assert.Contains($"<button type=\"submit\" name=\"submit\" value=\"allow\">{allow}</button>", html);
        Assert.Contains($"<button type=\"submit\" name=\"submit\" value=\"deny\" formnovalidate>{deny}</button>", html);
        Assert.Contains($"<strong><bdi>{WebUtility.HtmlEncode(injection)}</bdi></strong>", html);
        Assert.DoesNotContain(injection, html);

        var hiddenFields = Regex.Matches(html, """<input type="hidden" name="([^"]*)" value="([^"]*)" />""")
            .ToDictionary(match => WebUtility.HtmlDecode(match.Groups[1].Value), match => WebUtility.HtmlDecode(match.Groups[2].Value));
        originalFields["__RequestVerificationToken"] = token;
        Assert.Equal(originalFields.Count, hiddenFields.Count);
        Assert.All(originalFields, field => Assert.Equal(field.Value, hiddenFields[field.Key]));
        Assert.Equal(originalFields.Count + choices.Length, Regex.Matches(html, "<input ").Count);
        Assert.Equal(2, Regex.Matches(html, "<button ").Count);
        Assert.DoesNotContain("<select", html);
        Assert.DoesNotContain("<textarea", html);
    }

    [Fact]
    public void OwnerCanChooseTheLastOfManyMatchingSpacesWithoutLosingEarlierChoices()
    {
        var spaces = Enumerable.Range(1, 41)
            .Select(i => new KoratAuthorizeEndpoints.SpaceChoice($"83aeb986611b4e3ebbf6892e145b90{i:x2}", "Atlas"))
            .ToArray();
        var consent = new KoratAuthorizeEndpoints.ConsentRequestContext(
            null, spaces, "https://app.example.test/mcp", "editor", new object(), "Editor", false);

        var html = KoratAuthorizeEndpoints.RenderConsentPage(CreateRequest("en"), consent, "fixture");

        AssertOwnerChoices(html, spaces, singleDefault: false);
        Assert.DoesNotContain("<script", html);
    }

    [Theory]
    [InlineData("en", "Client ID", "Selected Space ID")]
    [InlineData("ru", "Идентификатор клиента", "ID выбранного пространства")]
    [InlineData("es", "Identificador del cliente", "ID del espacio seleccionado")]
    public void OnlyOrdinarySingleSpaceIsAlreadyChosen(string language, string clientLabel, string selectedSpaceIdLabel)
    {
        var space = new KoratAuthorizeEndpoints.SpaceChoice("83aeb986611b4e3ebbf6892e145b9001", "Atlas");
        var consent = new KoratAuthorizeEndpoints.ConsentRequestContext(
            null, [space], "https://app.example.test/mcp", "editor", new object(), "Editor", false);

        var html = KoratAuthorizeEndpoints.RenderConsentPage(CreateRequest(language), consent, "fixture");

        AssertOwnerChoices(html, [space], singleDefault: true);
        Assert.Contains($">{selectedSpaceIdLabel}<", html);
        AssertOwnerClientConfirmation(html, consent.ClientId, clientLabel);
    }

    [Theory]
    [InlineData("en", "renew access while you’re away", "Selected Space ID", "Client ID")]
    [InlineData("ru", "продлевать доступ без вашего участия", "ID выбранного пространства", "Идентификатор клиента")]
    [InlineData("es", "renovar el acceso sin que estés presente", "ID del espacio seleccionado", "Identificador del cliente")]
    public void OwnerCanMatchNamesakesByTheSamePublicIdsEvenWhenOnlyTheLastCharacterDiffers(
        string language, string renewal, string selectedSpaceIdLabel, string clientLabel)
    {
        const string label = "Operations <West>";
        var spaces = new KoratAuthorizeEndpoints.SpaceChoice[]
        {
            new("83aeb986611b4e3ebbf6892e145b9002", label),
            new("83aeb986611b4e3ebbf6892e145b9001", label),
        };
        var clientPrefix = new string('a', 280) + "editor<&>\"";
        foreach (var id in new[] { clientPrefix + "1", clientPrefix + "2" })
        {
            var consent = new KoratAuthorizeEndpoints.ConsentRequestContext(
                null, spaces, "https://app.example.test/mcp", id, new object(), "Editor", false);
            var html = KoratAuthorizeEndpoints.RenderConsentPage(CreateRequest(language), consent, "fixture");

            Assert.Contains($"<bdi>{WebUtility.HtmlEncode(id)}</bdi>", html);
            Assert.Contains(renewal, html);
            Assert.DoesNotContain(id, html);
            Assert.DoesNotContain(label, html);
            AssertOwnerChoices(html, spaces, singleDefault: false);
            AssertOwnerClientConfirmation(html, id, clientLabel);
            var confirmations = Regex.Matches(html,
                """</label>\s*<div class="consent-space-confirmation">\s*<strong>([^<]+)</strong>\s*<code class="consent-space-id"><bdi>([^<]+)</bdi></code>""");
            Assert.Equal(spaces.Select(space => space.Id), confirmations.Select(match => match.Groups[2].Value));
            Assert.All(confirmations, match => Assert.Equal(selectedSpaceIdLabel, match.Groups[1].Value));
            var empty = KoratAuthorizeEndpoints.RenderOwnerPage(
                CreateRequest(language), consent with { Choices = [] }, "fixture", null);
            Assert.Contains($"<bdi>{WebUtility.HtmlEncode(id)}</bdi>", empty);
            Assert.DoesNotContain("<form", empty);
            Assert.DoesNotContain("name=\"korat_space\"", empty);
            Assert.DoesNotContain("class=\"consent-client-confirmation\"", empty);
            Assert.Single(Regex.Matches(empty, """ id="registration-ref"(?=[ >])"""));
        }
    }

    // Bind the displayed identifiers to their own controls. A match in a hidden
    // field, another row or the resource URL would not help the person choosing.
    internal static void AssertOwnerChoices(
        string html, IReadOnlyList<KoratAuthorizeEndpoints.SpaceChoice> expected, bool singleDefault)
    {
        var group = Assert.Single(Regex.Matches(html, """<fieldset id="korat-space"[^>]*>(.*?)</fieldset>""", RegexOptions.Singleline));
        var labels = Regex.Matches(group.Value, """<label\b[^>]*>(.*?)</label>""", RegexOptions.Singleline);
        var confirmations = Regex.Matches(group.Value,
            """</label>\s*<div class="consent-space-confirmation">\s*<strong>[^<]+</strong>\s*<code\b[^>]*><bdi>([^<]+)</bdi></code>""");
        Assert.Equal(expected.Count, labels.Count);
        Assert.Equal(expected.Count, confirmations.Count);
        Assert.Equal(expected.Count, Regex.Matches(html, "name=\"korat_space\"").Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var row = labels[i].Groups[1].Value;
            var field = Assert.Single(Regex.Matches(row, "<input [^>]*>")).Value;
            var encoded = WebUtility.HtmlEncode(expected[i].Id);
            Assert.Contains("type=\"radio\"", field);
            Assert.Contains("name=\"korat_space\"", field);
            Assert.Contains($"value=\"{encoded}\"", field);
            Assert.Contains(" required", field);
            Assert.Equal(singleDefault && expected.Count == 1, field.Contains(" checked", StringComparison.Ordinal));
            Assert.Contains($">{WebUtility.HtmlEncode(expected[i].DisplayName)}<", row);
            Assert.Contains($">{encoded}<", row);
            Assert.Equal(encoded, confirmations[i].Groups[1].Value);
        }
    }

    internal static void AssertOwnerClientConfirmation(string html, string clientId, string clientLabel)
    {
        var encoded = WebUtility.HtmlEncode(clientId);
        var form = Assert.Single(Regex.Matches(html, """<form\b[^>]*>.*?</form>""", RegexOptions.Singleline)
            .Where(match => match.Value.Contains("name=\"submit\" value=\"allow\"", StringComparison.Ordinal)));
        var confirmation = Assert.Single(Regex.Matches(form.Value,
            """<div class="consent-client-confirmation">(.*?)</div>""", RegexOptions.Singleline));
        Assert.Contains($">{clientLabel}<", confirmation.Value);
        Assert.Contains($"<code><bdi>{encoded}</bdi></code>", confirmation.Value);
        Assert.Single(Regex.Matches(form.Value, $"""<bdi>{Regex.Escape(encoded)}</bdi>"""));
        Assert.Single(Regex.Matches(html, """ id="registration-ref"(?=[ >])"""));
        Assert.Matches(
            $""" id="registration-ref">\s*<dt>{Regex.Escape(clientLabel)}</dt>\s*<dd>(?:<code>)?<bdi>{Regex.Escape(encoded)}</bdi>""",
            html[..form.Index]);
        var allow = form.Value.IndexOf("name=\"submit\" value=\"allow\"", StringComparison.Ordinal);
        var afterConfirmation = confirmation.Index + confirmation.Length;
        Assert.True(afterConfirmation < allow);
        Assert.Matches("""^\s*<div class="actions(?: [^"]+)?">\s*<button type="submit"\s+$""",
            form.Value[afterConfirmation..allow]);
    }

    [Theory]
    [InlineData("en", "Client ID", "Space ID", "in this Space", "Unverified")]
    [InlineData("ru", "Идентификатор клиента", "ID пространства", "этого пространства", "Непроверенное приложение")]
    [InlineData("es", "Identificador del cliente", "ID del espacio", "de este espacio", "Aplicación sin verificar")]
    public void FixedConsentShowsEscapedSpaceInsteadOfPickerOrUnverifiedWarning(
        string language, string clientLabel, string spaceLabel, string fixedRequest, string unverifiedWarning)
    {
        const string resource = "https://app.example.test/mcp/runbooks";
        var fixedSpace = new KoratAuthorizeEndpoints.SpaceChoice("synthetic-space<&\">", "<Runbooks>");
        var consent = new KoratAuthorizeEndpoints.ConsentRequestContext(
            fixedSpace, [], resource, "synthetic-client", new object(), "Fixture", IsDcrClient: false);

        var html = KoratAuthorizeEndpoints.RenderConsentPage(CreateRequest(language), consent, "fixture-token");

        Assert.Contains(fixedRequest, html);
        Assert.Contains(">&lt;Runbooks&gt;<", html);
        Assert.Contains(spaceLabel, html);
        Assert.Contains("<bdi>synthetic-client</bdi>", html);
        var encodedSpace = WebUtility.HtmlEncode(fixedSpace.Id);
        Assert.Contains($">{encodedSpace}<", html);
        Assert.DoesNotContain(fixedSpace.Id, html);
        AssertOwnerClientConfirmation(html, consent.ClientId, clientLabel);
        var form = Assert.Single(Regex.Matches(html, """<form\b[^>]*>.*?</form>""", RegexOptions.Singleline)).Value;
        var confirmation = Assert.Single(Regex.Matches(form,
            """<div class="consent-fixed-confirmation">(.*?)</div>""", RegexOptions.Singleline));
        Assert.Contains($">{spaceLabel}<", confirmation.Value);
        Assert.Matches($"""<code\b[^>]*><bdi>{Regex.Escape(encodedSpace)}</bdi></code>""", confirmation.Value);
        Assert.True(confirmation.Index < form.IndexOf("name=\"submit\" value=\"allow\"", StringComparison.Ordinal));
        Assert.DoesNotContain("name=\"korat_space\"", html);
        Assert.DoesNotContain("<select", html);
        Assert.DoesNotContain("<textarea", html);
        Assert.Single(Regex.Matches(form, "<input "));
        Assert.Equal(2, Regex.Matches(form, "<button ").Count);
        Assert.DoesNotContain(unverifiedWarning, html);
    }

    [Theory]
    [InlineData("en", "Link expired or already used", "Request a new link")]
    [InlineData("ru", "Ссылка устарела или уже использована", "Запросить новую ссылку")]
    [InlineData("es", "El enlace venció o ya se usó", "Solicitar un nuevo enlace")]
    public void ExpiredLinkRendersLocalizedPageWithSameSignInAction(string language, string heading, string action)
    {
        var context = CreateRequest(null, language);
        var result = Assert.IsType<ContentHttpResult>(MagicLinkEndpoints.ExpiredLink(context));
        Assert.Equal("text/html; charset=utf-8", result.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Contains($"<html lang=\"{language}\">", result.ResponseContent);
        Assert.Contains($">{heading}</h1>", result.ResponseContent);
        Assert.Contains("href=\"/app/signin\"", result.ResponseContent);
        Assert.Contains($">{action}</a>", result.ResponseContent);
    }

    [Theory]
    [InlineData(null, null, "en", "Sign in to Korat", "Verify your new Korat email address", "Security alert: your Korat email address was changed", "1 minute.", "contact support immediately")]
    [InlineData(null, "ru-RU", "ru", "Вход в Korat", "Подтвердите новый адрес электронной почты для Korat", "Оповещение безопасности: адрес электронной почты для Korat изменён", "1 минуту.", "обратитесь в службу поддержки")]
    [InlineData("es", "ru-RU", "es", "Inicia sesión en Korat", "Verifica tu nueva dirección de correo de Korat", "Alerta de seguridad: cambió tu dirección de correo de Korat", "1 minuto.", "comunícate de inmediato con el equipo de soporte")]
    public async Task ResendSendersLocalizeThroughRequestContext(
        string? preference, string? header, string language, string signInSubject, string verificationSubject, string alertSubject, string expiry, string contactSupport)
    {
        var captured = new List<JsonElement>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(new ResendOptions { ApiKey = "fixture-key", FromEmail = "sender@example.test", FromName = "Korat" }));
        var request = preference is null && header is null ? null : CreateRequest(preference, header);
        services.AddSingleton<IHttpContextAccessor>(new FixedRequestContext(request));
        services.AddHttpClient<IEmailSender, ResendEmailSender>()
            .ConfigurePrimaryHttpMessageHandler(() => new CapturingMailHandler(captured));
        services.AddHttpClient<IEmailChangeEmailSender, ResendEmailChangeEmailSender>()
            .ConfigurePrimaryHttpMessageHandler(() => new CapturingMailHandler(captured));
        using var provider = services.BuildServiceProvider();
        var signIn = provider.GetRequiredService<IEmailSender>();
        var emailChange = provider.GetRequiredService<IEmailChangeEmailSender>();

        const string oldEmail = "existing@example.test";
        const string newEmail = "\"<changed&tag>\"@example.test";
        var signInUrl = new Uri("https://app.example.test/signin/magic-link/consume?token=fixture%2B%2F%3D&other=1");
        var verifyUrl = new Uri("https://app.example.test/app/account/verify-email?token=fixture%26sign%3D1&other=2");
        await signIn.SendMagicLinkAsync(oldEmail, signInUrl, TimeSpan.FromMinutes(1), default);
        await emailChange.SendVerificationLinkAsync(newEmail, verifyUrl, TimeSpan.FromMinutes(1), default);
        await emailChange.SendSecurityAlertAsync(oldEmail, newEmail, default);

        Assert.Equal(3, captured.Count);
        Assert.All(captured, payload =>
        {
            Assert.Contains($"<html lang=\"{language}\">", Read(payload, "html"));
            Assert.Equal("Korat <sender@example.test>", Read(payload, "from"));
        });
        AssertLinkMessage(captured[0], oldEmail, signInSubject, signInUrl, expiry);
        AssertLinkMessage(captured[1], newEmail, verificationSubject, verifyUrl, expiry);
        var alert = captured[2];
        Assert.Equal(alertSubject, Read(alert, "subject"));
        Assert.Equal(oldEmail, alert.GetProperty("to")[0].GetString());
        Assert.Contains(WebUtility.HtmlEncode(newEmail), Read(alert, "html"));
        Assert.DoesNotContain(newEmail, Read(alert, "html"));
        Assert.Contains(newEmail, Read(alert, "text"));
        Assert.Contains(contactSupport, Read(alert, "html"));
        Assert.Contains(contactSupport, Read(alert, "text"));
    }

    [Theory]
    [InlineData("ru", 0, "0 минут.")]
    [InlineData("ru", 2, "2 минуты.")]
    [InlineData("ru", 5, "5 минут.")]
    [InlineData("ru", 11, "11 минут.")]
    [InlineData("ru", 14, "14 минут.")]
    [InlineData("ru", 21, "21 минуту.")]
    [InlineData("ru", 24, "24 минуты.")]
    [InlineData("ru", 112, "112 минут.")]
    [InlineData("es", 30, "30 minutos.")]
    [InlineData("en", 60, "60 minutes.")]
    public void LinksPluralizeLifetimesInBothRepresentations(string language, int minutes, string wording)
    {
        var url = new Uri("https://app.example.test/link");
        var ttl = TimeSpan.FromMinutes(minutes);
        foreach (var message in new[] { AccountEmailContent.SignIn(language, url, ttl), AccountEmailContent.VerifyEmailChange(language, url, ttl) })
        {
            Assert.Contains(wording, message.Html);
            Assert.Contains(wording, message.Text);
        }
    }

    private static void AssertLinkMessage(JsonElement payload, string recipient, string subject, Uri url, string expiry)
    {
        Assert.Equal(recipient, payload.GetProperty("to")[0].GetString());
        Assert.Equal(subject, Read(payload, "subject"));
        var html = Read(payload, "html");
        var href = Regex.Match(html, "href=\"([^\"]*)\"").Groups[1].Value;
        Assert.Contains("&amp;", href);
        Assert.Equal(url.ToString(), WebUtility.HtmlDecode(href));
        Assert.Contains($"<code>{href}</code>", html);
        Assert.Contains(url.ToString(), Read(payload, "text").Split('\n'));
        Assert.Contains(expiry, html);
        Assert.Contains(expiry, Read(payload, "text"));
    }

    private static string Read(JsonElement payload, string property) => payload.GetProperty(property).GetString()!;

    private static DefaultHttpContext CreateRequest(string? preference = null, string? header = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        if (header is not null)
            context.Request.Headers.AcceptLanguage = header;
        if (preference is not null)
            context.Request.Headers.Cookie = $"__Host-korat-language={preference}";
        return context;
    }

    private sealed class FixedRequestContext(HttpContext? request) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = request;
    }

    private sealed class CapturingMailHandler(List<JsonElement> captured) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            captured.Add(body.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
