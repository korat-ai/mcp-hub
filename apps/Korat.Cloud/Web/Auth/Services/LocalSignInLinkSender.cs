namespace Korat.Cloud.Web.Auth.Services;

/// <summary>
/// Local sign-in without a mail provider: prints the link on the server's own terminal. Program.cs
/// uses it only in Development and only when no Resend API key is configured.
///
/// The link signs in whoever has it. So it goes to standard output and not to the logger, which may
/// forward its entries, and only for a server that is reached on this machine.
/// </summary>
internal sealed class LocalSignInLinkSender(TextWriter? output = null) : IEmailSender
{
    public Task SendMagicLinkAsync(string toEmail, Uri consumeUrl, TimeSpan ttl, CancellationToken ct)
    {
        if (!consumeUrl.IsLoopback)
            throw new InvalidOperationException("Resend API key is not configured.");
        return (output ?? Console.Out).WriteLineAsync(
            $"Sign-in link for {toEmail}, valid for {ttl.TotalMinutes:F0} minutes: {consumeUrl}");
    }
}
