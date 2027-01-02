using Korat.Cli.Config;

namespace Korat.Cli.Tests;

/// <summary>
/// What korat has written for the user who runs the service tests, and what has to be the same after every start
/// of the service: the configuration with its servers, the sign-in and the key of the publisher.
/// </summary>
internal static class OwnFiles
{
    /// <summary>Lets the installed korat write them itself.</summary>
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

    /// <summary>The runtime has the sign-in and the servers, and its server answers this question of an app.</summary>
    public static async Task AssertServesAsync(HubConnection connection, FakeHub hub, string question)
    {
        Assert.Equal($"Bearer {hub.Token}", connection.Authorization);
        Assert.Equal([("practice", false), ("second one", true)],
            connection.Servers.Select(server => (server.DisplayName, server.EncryptedOnly)));
        await connection.SendFrameAsync("a", "practice", $"{question}\n");
        await connection.ReadUntilAsync("a", $"heard {question}");
    }

    /// <summary>Comes before a test, which removes them at its end. Without it they could be those of a person.</summary>
    /// <param name="directory">Has all of them. Without it, they are where korat keeps them.</param>
    public static void AssertNone(string? directory = null) =>
        Assert.All(Paths(directory), file => Assert.False(File.Exists(file), $"This user has {file}. The test would remove it."));

    public static void Delete()
    {
        // A test that did not sign in may have left no directory for them.
        foreach (var file in Paths().Where(File.Exists)) File.Delete(file);
    }

    private static string[] Paths(string? directory = null) =>
    [
        directory is null ? KoratConfigPaths.GetWritePath() : Path.Combine(directory, KoratConfigPaths.ConfigFileName),
        Path.Combine(directory ?? KoratConfigPaths.BaseDir, "credentials"),
        Gateway.PublisherIdentityStore.FilePath(directory),
    ];
}
