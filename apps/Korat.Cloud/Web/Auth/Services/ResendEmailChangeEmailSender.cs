using System.Net.Http.Headers;
using Korat.Cloud.Web.Auth.Options;
using Microsoft.Extensions.Options;

namespace Korat.Cloud.Web.Auth.Services;

/// <summary>
/// Production email-change email sender backed by the Resend API.
///
/// SEC-HIGH startup guard: in non-Development environments the Resend API key MUST be
/// configured. The check is enforced in Program.cs (see "SEC-HIGH email-change" comment).
/// If the key is missing in Development or Testing, the link is logged instead of sent —
/// the same dev-convenience pattern as <see cref="ResendEmailSender"/>.
/// </summary>
public sealed class ResendEmailChangeEmailSender(
    HttpClient http,
    IOptions<ResendOptions> options,
    ILogger<ResendEmailChangeEmailSender> logger,
    IHttpContextAccessor? context = null) : IEmailChangeEmailSender
{
    private static readonly Uri ResendEndpoint = new("https://api.resend.com/emails");

    public async Task SendVerificationLinkAsync(string toEmail, Uri verifyUrl, TimeSpan ttl, CancellationToken ct)
    {
        var opts = options.Value;
        if (string.IsNullOrEmpty(opts.ApiKey))
        {
            // Sec M3: redact the raw token from the dev-fallback log so it never appears
            // in plaintext log output (e.g. stdout, log aggregators, crash reporters).
            // The token value is in the `token` query parameter; replace it with "***".
            var redactedUrl = RedactTokenParam(verifyUrl);
            logger.LogWarning(
                "Resend API key missing — email-change verification link not sent to {To} (token redacted)",
                toEmail);
            logger.LogDebug(
                "Redacted verification URL: {RedactedUrl}", redactedUrl);
            return;
        }

        var content = AccountEmailContent.VerifyEmailChange(WebLanguage.Resolve(context?.HttpContext?.Request), verifyUrl, ttl);
        await SendAsync(toEmail, content, opts, ct);
    }

    public async Task SendSecurityAlertAsync(string toEmail, string newEmail, CancellationToken ct)
    {
        var opts = options.Value;
        if (string.IsNullOrEmpty(opts.ApiKey))
        {
            logger.LogWarning(
                "Resend API key missing — email-change security alert not sent to {To}", toEmail);
            return;
        }

        var content = AccountEmailContent.EmailChanged(WebLanguage.Resolve(context?.HttpContext?.Request), newEmail);
        await SendAsync(toEmail, content, opts, ct);
    }

    /// <summary>
    /// Replaces the value of the <c>token</c> query parameter with <c>***</c> so that
    /// the raw secret is never emitted to log output. The rest of the URL is preserved
    /// to aid debugging (path, host, other params are not sensitive).
    /// </summary>
    private static Uri RedactTokenParam(Uri url)
    {
        var builder = new UriBuilder(url);
        var query = System.Web.HttpUtility.ParseQueryString(builder.Query);
        if (query["token"] is not null)
        {
            query["token"] = "***";
            builder.Query = query.ToString();
        }
        return builder.Uri;
    }

    private async Task SendAsync(
        string toEmail, AccountEmailContent content,
        ResendOptions opts, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, ResendEndpoint)
        {
            Content = JsonContent.Create(new
            {
                from = $"{opts.FromName} <{opts.FromEmail}>",
                to = new[] { toEmail },
                subject = content.Subject,
                html = content.Html,
                text = content.Text,
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // The provider body is untrusted and may echo the request, including a raw
            // verification URL. Status is sufficient for safe diagnostics.
            logger.LogError("Resend send failed for email-change with HTTP status {Status}", (int)response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
    }
}
