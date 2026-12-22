using System.Globalization;
using System.Net;

namespace Korat.Cloud.Web.Auth.Services;

internal sealed record AccountEmailContent(string Subject, string Html, string Text)
{
    public static AccountEmailContent SignIn(string language, Uri url, TimeSpan ttl)
    {
        var (subject, intro, ifUnrequested) = language switch
        {
            WebLanguage.Russian => (
                "Вход в Korat",
                "Чтобы войти в Korat, нажмите кнопку ниже.",
                "Если вы не запрашивали ссылку, проигнорируйте это письмо."),
            WebLanguage.Spanish => (
                "Inicia sesión en Korat",
                "Selecciona el botón para iniciar sesión en Korat.",
                "Si no solicitaste este enlace, ignora este correo."),
            _ => (
                "Sign in to Korat",
                "Click the button below to sign in to Korat.",
                "If you didn't request it, ignore this email."),
        };
        return LinkMessage(language, subject, intro, subject, url, ttl, ifUnrequested);
    }

    public static AccountEmailContent VerifyEmailChange(string language, Uri url, TimeSpan ttl)
    {
        var (subject, intro, action, ifUnrequested) = language switch
        {
            WebLanguage.Russian => (
                "Подтвердите новый адрес электронной почты для Korat",
                "Этот адрес указали как новый для вашей учётной записи Korat. Подтвердите его, чтобы завершить замену.",
                "Подтвердить новый адрес",
                "Если вы не запрашивали замену, проигнорируйте это письмо. Адрес в вашей учётной записи не изменится."),
            WebLanguage.Spanish => (
                "Verifica tu nueva dirección de correo de Korat",
                "Alguien solicitó cambiar el correo de tu cuenta de Korat a esta dirección. Verifícala para completar el cambio.",
                "Verificar el cambio de correo",
                "Si no solicitaste el cambio, ignora este correo. Tu cuenta seguirá igual."),
            _ => (
                "Verify your new Korat email address",
                "Someone requested to change the email address on your Korat account to this address. Verify this address to complete the change.",
                "Verify email change",
                "If you did not request this, ignore this email. Your account will remain unchanged."),
        };
        return LinkMessage(language, subject, intro, action, url, ttl, ifUnrequested);
    }

    public static AccountEmailContent EmailChanged(string language, string newEmail)
    {
        var (subject, changed, noAction, contact) = language switch
        {
            WebLanguage.Russian => (
                "Оповещение безопасности: адрес электронной почты для Korat изменён",
                "Основной адрес электронной почты для вашей учётной записи Korat изменён на {0}.",
                "Если вы изменили адрес, ничего делать не нужно.",
                "Если вы не меняли адрес, немедленно обратитесь в службу поддержки."),
            WebLanguage.Spanish => (
                "Alerta de seguridad: cambió tu dirección de correo de Korat",
                "El correo principal de tu cuenta de Korat cambió a {0}.",
                "Si hiciste este cambio, no necesitas hacer nada.",
                "Si no hiciste este cambio, comunícate de inmediato con el equipo de soporte."),
            _ => (
                "Security alert: your Korat email address was changed",
                "The primary email address on your Korat account was changed to {0}.",
                "If you made this change, no action is needed.",
                "If you did not make this change, contact support immediately."),
        };

        var htmlChanged = string.Format(CultureInfo.InvariantCulture, changed,
            $"<strong><bdi>{WrapForDisplay(newEmail)}</bdi></strong>");
        var textChanged = string.Format(CultureInfo.InvariantCulture, changed, newEmail);
        var html = RenderHtml(language, $$"""
            <p style="margin:0 0 16px;overflow-wrap:anywhere;word-wrap:break-word">{{htmlChanged}}</p>
            <p style="margin:0 0 16px;color:#4F5F55">{{noAction}}</p>
            <p style="margin:0;padding:12px;background-color:#EEF2E7;border-left:3px solid #704C00;color:#704C00"><strong>{{contact}}</strong></p>
            """);
        return new AccountEmailContent(subject, html, $"{textChanged}\n\n{noAction}\n{contact}");
    }

    private static AccountEmailContent LinkMessage(
        string language, string subject, string intro, string action, Uri url, TimeSpan ttl, string ifUnrequested)
    {
        var pasteLink = language switch
        {
            WebLanguage.Russian => "Или вставьте ссылку в браузер:",
            WebLanguage.Spanish => "También puedes pegar este enlace en tu navegador:",
            _ => "Or paste this link into your browser:",
        };
        var expires = FormatExpiration(language, (int)ttl.TotalMinutes);
        var rawUrl = url.ToString();
        var encodedUrl = WebUtility.HtmlEncode(rawUrl);
        var html = RenderHtml(language, $$"""
            <p style="margin:0 0 20px">{{intro}}</p>
            <table role="presentation" cellspacing="0" cellpadding="0" border="0">
              <tr>
                <td bgcolor="#CCF170" style="background-color:#CCF170;border-radius:4px">
                  <a href="{{encodedUrl}}" style="display:inline-block;padding:12px 20px;border:1px solid #CCF170;border-radius:4px;background-color:#CCF170;color:#233311;text-decoration:none;font-weight:bold;text-align:center;line-height:1.4;overflow-wrap:anywhere">{{action}}</a>
                </td>
              </tr>
            </table>
            <p style="margin:24px 0 8px;color:#4F5F55">{{pasteLink}}</p>
            <p style="margin:0 0 20px;padding:12px;border:1px solid #BFCBC2;background-color:#EBF0EB;color:#1A231E;font-size:13px;overflow-wrap:anywhere;word-wrap:break-word;word-break:break-all"><code>{{WrapForDisplay(rawUrl)}}</code></p>
            <p style="margin:0;padding-top:16px;border-top:1px solid #BFCBC2;color:#4F5F55;font-size:14px">{{expires}} {{ifUnrequested}}</p>
            """);
        var text = $"{intro}\n\n{action}\n{rawUrl}\n\n{expires}\n{ifUnrequested}";
        return new AccountEmailContent(subject, html, text);
    }

    // Some mail readers strip CSS. Offer line breaks only in visible text,
    // keeping the actual href and plain-text copy intact.
    private static string WrapForDisplay(string text)
    {
        const int chunkSize = 16;
        var starts = StringInfo.ParseCombiningCharacters(text);
        if (starts.Length <= chunkSize) return WebUtility.HtmlEncode(text);

        var html = new System.Text.StringBuilder();
        for (var i = 0; i < starts.Length; i += chunkSize)
        {
            if (i > 0) html.Append("<wbr>");
            var end = i + chunkSize < starts.Length ? starts[i + chunkSize] : text.Length;
            html.Append(WebUtility.HtmlEncode(text[starts[i]..end]));
        }
        return html.ToString();
    }

    // Share the Takt masthead and card across account emails. Inline styles and
    // small presentation tables keep the four bars independent of remote assets.
    private static string RenderHtml(string language, string body) => $$"""
        <!doctype html>
        <html lang="{{language}}">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
        <body style="margin:0;background-color:#F4F6F2;color:#1A231E;font-family:Arial,system-ui,sans-serif;line-height:1.5;overflow-wrap:anywhere;word-wrap:break-word">
          <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" bgcolor="#F4F6F2" style="background-color:#F4F6F2;table-layout:fixed">
            <tr>
              <td align="center" style="padding:24px 12px">
                <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" bgcolor="#FFFFFF" style="width:100%;max-width:560px;table-layout:fixed;background-color:#FFFFFF;border:1px solid #BFCBC2;border-top:4px solid #1A231E;border-radius:2px">
                  <tr>
                    <td style="padding:16px 24px;border-bottom:1px solid #BFCBC2">
                      <table role="presentation" cellspacing="0" cellpadding="0" border="0">
                        <tr>
                          <td aria-hidden="true" width="27" height="27" align="center" valign="middle" bgcolor="#243A2C" style="background-color:#243A2C;border-radius:2px">
                            <table role="presentation" width="18" height="17" cellspacing="0" cellpadding="0" border="0" style="width:18px;height:17px;font-size:0;line-height:0">
                              <tr>
                                <td width="3" valign="bottom"><table role="presentation" cellspacing="0" cellpadding="0" border="0"><tr><td width="3" height="8" bgcolor="#CCF170" style="background-color:#CCF170;font-size:0;line-height:0"></td></tr></table></td>
                                <td width="2"></td>
                                <td width="3" valign="bottom"><table role="presentation" cellspacing="0" cellpadding="0" border="0"><tr><td width="3" height="13" bgcolor="#CCF170" style="background-color:#CCF170;font-size:0;line-height:0"></td></tr></table></td>
                                <td width="2"></td>
                                <td width="3" valign="bottom"><table role="presentation" cellspacing="0" cellpadding="0" border="0"><tr><td width="3" height="17" bgcolor="#CCF170" style="background-color:#CCF170;font-size:0;line-height:0"></td></tr></table></td>
                                <td width="2"></td>
                                <td width="3" valign="bottom"><table role="presentation" cellspacing="0" cellpadding="0" border="0"><tr><td width="3" height="10" bgcolor="#CCF170" style="background-color:#CCF170;font-size:0;line-height:0"></td></tr></table></td>
                              </tr>
                            </table>
                          </td>
                          <td style="padding-left:8px;color:#1A231E;font-size:20px;font-weight:bold;letter-spacing:-.6px">Korat Hub</td>
                        </tr>
                      </table>
                    </td>
                  </tr>
                  <tr>
                    <td style="padding:24px;font-size:16px;line-height:1.5;color:#1A231E;overflow-wrap:anywhere;word-wrap:break-word">
                      {{body}}
                    </td>
                  </tr>
                </table>
              </td>
            </tr>
          </table>
        </body>
        </html>
        """;

    private static string FormatExpiration(string language, int minutes)
    {
        var count = minutes.ToString(CultureInfo.InvariantCulture);
        return language switch
        {
            WebLanguage.Russian => $"Срок действия ссылки истекает через {count} {RussianMinute(minutes)}.",
            WebLanguage.Spanish => $"El enlace vence en {count} {(minutes == 1 ? "minuto" : "minutos")}.",
            _ => $"This link expires in {count} {(minutes == 1 ? "minute" : "minutes")}.",
        };
    }

    private static string RussianMinute(int minutes)
    {
        var count = Math.Abs((long)minutes);
        if (count % 100 is >= 11 and <= 14)
            return "минут";

        return (count % 10) switch
        {
            1 => "минуту",
            2 or 3 or 4 => "минуты",
            _ => "минут",
        };
    }
}
