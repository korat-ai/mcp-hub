using Korat.Cli.Config;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

/// <summary>
/// What korat has written for the user who runs the service tests, and what has to be the same after a change
/// of its version: the configuration with its servers, the sign-in and the key of the publisher.
/// </summary>
internal static class OwnFiles
{
    /// <summary>Lets the installed korat write them itself, in the form that its version has.</summary>
    /// <param name="korat">Runs it. It has to succeed and to say the first text.</param>
    public static async Task WriteAsync(FakeHub hub, Func<string, string[], Task> korat, string server)
    {
        hub.Rest = hub.SignInHereAsync;
        await korat("Logged in as: me@example.test", ["login", "--cloud", hub.CloudUrl, "--grpc", hub.GrpcUrl, "--no-browser"]);
        await korat("Registered MCP server 'practice'", ["mcp", "add", "practice", "--command", server]);
        await korat("Registered MCP server 'second one'", ["mcp", "add", "second one", "--command", server + " unused", "--encrypted-only"]);
    }

    /// <summary>Without what belongs to a process that runs: its record, its log and the files that only lock.</summary>
    public static async Task<SortedDictionary<string, string>> ReadAsync()
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(KoratConfigPaths.BaseDir).Append(KoratConfigPaths.GetWritePath()))
            if (Path.GetFileName(file) is var name && name != "service.pid" && !name.EndsWith(".lock", StringComparison.Ordinal))
                files.Add(file, await File.ReadAllTextAsync(file));
        Assert.Equal(["config.json", "credentials", "publisher-key.pem"], files.Keys.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        return files;
    }

    /// <summary>The runtime of this version has the sign-in and the servers, and its server gives an app an answer.</summary>
    public static async Task AssertServesAsync(HubConnection connection, FakeHub hub, string version)
    {
        Assert.Equal((version, $"Bearer {hub.Token}"), (connection.Hello.CliVersion, connection.Authorization));
        Assert.Equal([("practice", false), ("second one", true)],
            connection.Servers.Select(server => (server.DisplayName, server.EncryptedOnly)));
        await connection.SendFrameAsync("a", "practice", $"hello {version}\n");
        await connection.ReadUntilAsync("a", $"heard hello {version}");
    }

    /// <summary>Comes before a test, which removes them at its end. Without it they could be those of a person.</summary>
    /// <param name="directory">Has all of them. Without it, they are where korat keeps them.</param>
    public static void AssertNone(string? directory = null) =>
        Assert.All([Config(directory), .. Private(directory), .. Private(directory).SelectMany(PrivateFile.Leftovers)],
            file => Assert.False(File.Exists(file), $"This user has {file}. The test would remove it."));

    /// <summary>
    /// With what a program has left that a test stopped in the middle of its work. An earlier version does not
    /// remove that itself, and the next test would find it.
    /// </summary>
    public static void Delete(string? directory = null)
    {
        File.Delete(Config(directory));
        foreach (var file in Private(directory))
        {
            File.Delete(file);
            PrivateFile.DeleteLeftovers(file);
        }
    }

    private static string Config(string? directory) =>
        directory is null ? KoratConfigPaths.GetWritePath() : Path.Combine(directory, KoratConfigPaths.ConfigFileName);

    /// <summary>Written with <see cref="PrivateFile"/>, unlike the configuration, so only these can leave a temporary file of it.</summary>
    private static string[] Private(string? directory) =>
    [
        Path.Combine(directory ?? KoratConfigPaths.BaseDir, "credentials"),
        Gateway.PublisherIdentityStore.FilePath(directory),
    ];
}
