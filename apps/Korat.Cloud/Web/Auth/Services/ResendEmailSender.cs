using System.Net.Http.Headers;
using Korat.Cloud.Web.Auth.Options;
using Microsoft.Extensions.Options;

namespace Korat.Cloud.Web.Auth.Services;

public sealed class ResendEmailSender(
    HttpClient http,
    IOptions<ResendOptions> options,
    ILogger<ResendEmailSender> logger,
    IHttpContextAccessor? context = null) : IEmailSender
{
    private static readonly Uri ResendEndpoint = new("https://api.resend.com/emails");

    public async Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
    {
        var opts = options.Value;
        if (string.IsNullOrEmpty(opts.ApiKey))
        {
            // Propagate the failed delivery to MagicLinkService so it can remove the token row.
            // Never include consumeUrl: it contains the raw sign-in token.
            logger.LogError("Resend API key missing — magic-link not sent");
            throw new InvalidOperationException("Resend API key is not configured.");
        }

        var content = AccountEmailContent.SignIn(WebLanguage.Resolve(context?.HttpContext?.Request), consumeUrl, ttl);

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
            // A provider error body is untrusted and may echo the request, including the raw
            // consume URL. Status is sufficient for diagnostics and safe to log.
            logger.LogError("Resend send failed with HTTP status {Status}", (int)response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
    }
}
