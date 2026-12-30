namespace Korat.Cloud.Web.Auth.Services;

public record MagicLinkConsumeResult(string Email, bool ForensicsDivergence, string? ReturnPath = null);

public interface IMagicLinkService
{
    /// <param name="returnUrl">
    /// The page the person had opened. Only the path of a console page is kept, and only on the
    /// server: the letter does not name it. See <see cref="Security.IsSafeReturnUrl.ConsolePath"/>.
    /// </param>
    Task IssueAsync(string email, string? ip, string? uaHash, Uri appBaseUri, CancellationToken ct, string? returnUrl = null);
    /// <param name="rawToken">
    /// The opaque token from the email URL query string.
    /// The service hashes it internally and looks up by hash — the raw value is never stored.
    /// </param>
    Task<MagicLinkConsumeResult?> TryConsumeAsync(string rawToken, string? ip, string? uaHash, CancellationToken ct);
}
