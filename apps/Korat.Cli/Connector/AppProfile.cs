using System.Text.Json;
using Korat.Cli.Config;
using Korat.Cli.Util;

namespace Korat.Cli.Connector;

/// <summary>
/// What one app on this computer needs for encrypted sessions: its own sign-in at the hub, and the
/// keys of the publishers it talks to. Every app has its own, so the owner of a Space can allow
/// and revoke each of them separately.
/// </summary>
internal sealed record AppProfile
{
    public required string HubUrl { get; init; }
    public required string GatewayUrl { get; init; }
    public required string TokenEndpoint { get; init; }
    public required string ClientId { get; init; }
    public required string RedirectUri { get; init; }
    public required string AccessToken { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Server name to the fingerprint of the key that must sign its sessions.</summary>
    public Dictionary<string, string> PublisherKeys { get; init; } = [];
}

/// <summary>Keeps one <see cref="AppProfile"/> per app in <c>~/.korat/apps</c>, readable only by its owner.</summary>
internal sealed class AppProfileStore(string? directory = null)
{
    private readonly string _directory = directory ?? Path.Combine(KoratConfigPaths.BaseDir, "apps");

    /// <summary>The name becomes a file name, and must mean the same file on every system.</summary>
    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    public string FilePath(string app) => Path.Combine(_directory, app + ".json");

    public AppProfile? Load(string app)
    {
        var path = FilePath(app);
        try
        {
            return JsonSerializer.Deserialize(PrivateFile.ReadAllText(path), KoratCliJsonContext.Default.AppProfile);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Not replaced silently: it also holds the keys that this app trusts.
            throw new ConnectorException($"Cannot read {path}: {ex.Message}", final: true);
        }
    }

    public void Save(string app, AppProfile profile)
    {
        KoratConfigPaths.EnsureDirSecure(_directory);
        PrivateFile.Write(FilePath(app), JsonSerializer.Serialize(profile, KoratCliJsonContext.Default.AppProfile),
            retryReplacement: true);
    }

    /// <summary>
    /// Holds the app's profile for one process. An MCP client starts a connector for each server
    /// at the same moment. A refresh token works once, and the hub ends the whole sign-in when it
    /// sees one twice, so only one of them may renew it.
    /// </summary>
    public async Task<IDisposable> LockAsync(string app, CancellationToken ct)
    {
        KoratConfigPaths.EnsureDirSecure(_directory);
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(_directory, app + ".lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }
    }
}
