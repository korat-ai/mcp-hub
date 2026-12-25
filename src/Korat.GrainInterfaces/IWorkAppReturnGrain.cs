namespace Korat.GrainInterfaces;

/// <summary>
/// Ephemeral, single-use storage for one protected work-app return destination.
/// Each sign-in attempt must use a fresh key and its original absolute expiry.
/// </summary>
public interface IWorkAppReturnGrain : IGrainWithGuidKey
{
    Task<bool> RememberAsync(string protectedDestination, DateTimeOffset expiresAt);

    Task<string?> TakeAsync();

    Task ForgetAsync();
}
