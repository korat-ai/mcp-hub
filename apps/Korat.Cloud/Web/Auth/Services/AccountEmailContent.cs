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
            $"<strong><bdi>{WebUtility.HtmlEncode(newEmail)}</bdi></strong>");
        var textChanged = string.Format(CultureInfo.InvariantCulture, changed, newEmail);
        var html = $$"""
            <html lang="{{language}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="font-family:system-ui,sans-serif;color:#1c1917;overflow-wrap:anywhere;word-wrap:break-word">
              <p>{{htmlChanged}}</p>
              <p>{{noAction}}</p>
              <p>{{contact}}</p>
            </body></html>
            """;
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
        var html = $$"""
            <html lang="{{language}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="font-family:system-ui,sans-serif;color:#1c1917;overflow-wrap:anywhere;word-wrap:break-word">
              <p>{{intro}}</p>
              <p><a href="{{encodedUrl}}" style="display:inline-block;padding:10px 20px;background:#92400e;color:#fff;text-decoration:none;border-radius:6px">{{action}}</a></p>
              <p style="overflow-wrap:anywhere;word-break:break-all">{{pasteLink}}<br><code>{{encodedUrl}}</code></p>
              <p style="color:#57534e">{{expires}} {{ifUnrequested}}</p>
            </body></html>
            """;
        var text = $"{intro}\n\n{action}\n{rawUrl}\n\n{expires}\n{ifUnrequested}";
        return new AccountEmailContent(subject, html, text);
    }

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
