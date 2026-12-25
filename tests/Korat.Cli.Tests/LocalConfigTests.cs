using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// config.json holds the runtime's NodeId and its server list. A file the CLI cannot read must
/// survive every command: replacing it turned one bad edit into an unpublish of every server.
/// </summary>
public sealed class LocalConfigTests
{
    private const string Trailing = "{ \"NodeId\": \"node-1\", \"McpServers\": [ { \"DisplayName\": \"files\" }, ] ";

    [Theory]
    [InlineData(Trailing)]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData("null")]
    public void Loading_an_unreadable_config_leaves_it_alone_and_names_it(string content)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, content);

            var error = Assert.Throws<LocalConfigException>(() => new LocalIdentityStore(path).LoadOrCreate());

            Assert.Contains(path, error.Message);
            Assert.Equal(content, File.ReadAllText(path));
            Assert.Equal([path], Directory.GetFileSystemEntries(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_missing_config_still_creates_an_identity_once()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new LocalIdentityStore(Path.Combine(folder.FullName, "config.json"));
            var created = store.LoadOrCreate();
            Assert.NotEmpty(created.NodeId);
            Assert.Equal(created.NodeId, store.LoadOrCreate().NodeId);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // The cases below start the real executable: the exit code and the untouched file are
    // properties of the whole process, including the telemetry lookup that runs before parsing.

    [Theory]
    [InlineData("mcp", "add", "notes", "--command", "echo hi")]
    [InlineData("mcp", "remove", "files")]
    [InlineData("login", "--cloud", "http://127.0.0.1:1", "--issuer", "http://127.0.0.1:1", "--no-browser")]
    public async Task A_command_that_needs_a_broken_config_fails_and_changes_nothing(params string[] arguments)
    {
        await using var home = new KoratHome();
        await File.WriteAllTextAsync(home.ConfigPath, Trailing);

        var run = await home.RunAsync(arguments);

        Assert.True(run.ExitCode == 1, run.ToString());
        Assert.Contains(home.ConfigPath, run.Error);
        Assert.DoesNotContain("   at ", run.Error);
        Assert.Equal(Trailing, await File.ReadAllTextAsync(home.ConfigPath));
        Assert.Equal([home.ConfigPath], Directory.GetFileSystemEntries(Path.GetDirectoryName(home.ConfigPath)!));
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--help")]
    [InlineData("version")]
    public async Task Version_and_help_work_with_a_broken_config(string argument)
    {
        await using var home = new KoratHome();
        await File.WriteAllTextAsync(home.ConfigPath, Trailing);

        var run = await home.RunAsync(argument);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.NotEmpty(run.Output);
        Assert.Equal(Trailing, await File.ReadAllTextAsync(home.ConfigPath));
        Assert.Equal([home.ConfigPath], Directory.GetFileSystemEntries(Path.GetDirectoryName(home.ConfigPath)!));
    }

    [Fact]
    public async Task Version_does_not_create_an_identity()
    {
        await using var home = new KoratHome();
        var run = await home.RunAsync("--version");
        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.False(File.Exists(home.ConfigPath));
    }
}
