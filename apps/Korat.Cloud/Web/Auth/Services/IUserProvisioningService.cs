using Korat.Domain.Auth;
using Korat.Persistence;

namespace Korat.Cloud.Web.Auth.Services;

/// <summary>
/// Creates an ordinary account, its default Space and the owner's membership together.
/// </summary>
public interface IUserProvisioningService
{
    /// <summary>
    /// Atomically inserts a User + default Space + owner SpaceMember in a single
    /// SaveChangesAsync call. Returns the created entities.
    /// A null display name leaves the profile unnamed and gives the Space a neutral title.
    /// </summary>
    Task<(User User, SpaceRecord Space)> CreateUserWithDefaultSpaceAsync(
        string email, string? displayName, CancellationToken ct, UserId? userId = null);
}
