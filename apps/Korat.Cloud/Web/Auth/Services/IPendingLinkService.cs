using Korat.Domain.Auth;

namespace Korat.Cloud.Web.Auth.Services;

public sealed record PendingLink(UserId ExistingUserId, LoginProvider Provider, string ProviderUserId,
                                  string Email, string? DisplayName, DateTimeOffset ExpiresAt,
                                  string? ReturnUrl = null)
{
    // Cookies issued before the console could identify its question have no prompt ID.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PromptId { get; init; }
}

public interface IPendingLinkService
{
    string Issue(PendingLink link);
    PendingLink? TryRead(string protectedValue);
}
