using Korat.Cli.Config;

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

    /// <summary>For the next test. The tests make sure that this user had none.</summary>
    public static void Delete()
    {
        File.Delete(KoratConfigPaths.GetWritePath());
        File.Delete(Path.Combine(KoratConfigPaths.BaseDir, "credentials"));
        File.Delete(Gateway.PublisherIdentityStore.FilePath());
    }
}
