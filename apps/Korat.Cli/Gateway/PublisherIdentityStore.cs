using System.Diagnostics;
using System.Security.Cryptography;
using Korat.Cli.Config;
using Korat.Cli.Util;
using Korat.Protocol;

namespace Korat.Cli.Gateway;

/// <summary>
/// The signing key of this computer's publisher runtime, in <c>~/.korat/publisher-key.pem</c>.
/// Connectors remember its fingerprint, so it is created once and never replaced silently: an
/// unreadable key stops the runtime, because a new one would look like an attack to every
/// connector.
/// </summary>
internal static class PublisherIdentityStore
{
    public const string FileName = "publisher-key.pem";

    public static string FilePath(string? dir = null) => Path.Combine(dir ?? KoratConfigPaths.BaseDir, FileName);

    /// <summary>The key, or null when no runtime has published from this computer yet.</summary>
    public static E2ePublisherIdentity? Load(string? dir = null)
    {
        var path = FilePath(dir);
        string pem;
        try { pem = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot read the publisher key {path}: {ex.Message}", ex);
        }

        try { return E2ePublisherIdentity.FromPem(pem); }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                $"The publisher key {path} is damaged. Restore it from a backup, or delete it to create a new one. " +
                "Every connector to this computer then has to accept the new key.", ex);
        }
    }

    public static E2ePublisherIdentity LoadOrCreate(string? dir = null)
    {
        if (Load(dir) is { } existing) return existing;

        var path = FilePath(dir);
        KoratConfigPaths.EnsureDirSecure(Path.GetDirectoryName(path)!);
        // `korat up` and the service can start at the same moment, and both must use one key.
        // File.Move cannot decide it: on Unix it may replace a file even when told not to.
        using var turn = WaitForTurn(path + ".lock");
        if (Load(dir) is { } first) return first;

        var created = E2ePublisherIdentity.Create();
        PrivateFile.Write(path, created.ExportPem());
        return created;
    }

    private static FileStream WaitForTurn(string path)
    {
        for (var waited = Stopwatch.StartNew(); ;)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process needs a moment. A folder that cannot be written stays that way.
                if (waited.Elapsed > TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException($"Cannot create the publisher key: {ex.Message}", ex);
                Thread.Sleep(20);
            }
        }
    }
}
