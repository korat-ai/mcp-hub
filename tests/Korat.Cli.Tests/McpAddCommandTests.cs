using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// Unit tests for <see cref="McpAddCommand.ShellSplit"/> and
/// <see cref="McpAddCommand.TokenizeArgs"/> edge cases.
/// </summary>
public class McpAddCommandTests
{
    [Fact]
    public async Task Encrypted_only_stays_until_it_is_turned_off()
    {
        await using var home = new KoratHome();
        async Task<bool> AddAsync(params string[] options)
        {
            var run = await home.RunAsync(["mcp", "add", "files", "--command", "cat", .. options]);
            Assert.True(run.ExitCode == 0, run.ToString());
            return Assert.Single(home.Config.LoadOrCreate().McpServers).EncryptedOnly;
        }

        Assert.False(await AddAsync());
        Assert.True(await AddAsync("--encrypted-only"));
        Assert.True(await AddAsync());
        Assert.False(await AddAsync("--encrypted-only=false"));
        Assert.False(await AddAsync());
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ShellSplit edge cases
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ShellSplit_simple_command_no_args()
    {
        var (cmd, args) = McpAddCommand.ShellSplit("dotnet");
        Assert.Equal("dotnet", cmd);
        Assert.Equal(string.Empty, args);
    }

    [Fact]
    public void ShellSplit_command_with_args()
    {
        var (cmd, args) = McpAddCommand.ShellSplit("dotnet run --project foo");
        Assert.Equal("dotnet", cmd);
        Assert.Equal("run --project foo", args);
    }

    [Fact]
    public void ShellSplit_quoted_command_with_spaces()
    {
        var (cmd, args) = McpAddCommand.ShellSplit("\"my prog.exe\" --flag value");
        Assert.Equal("my prog.exe", cmd);
        Assert.Equal("--flag value", args);
    }

    [Fact]
    public void ShellSplit_unterminated_quote_returns_trimmed_command()
    {
        // Unterminated opening quote — treat the rest as the command, no args.
        var (cmd, args) = McpAddCommand.ShellSplit("\"unclosed");
        Assert.Equal("unclosed", cmd);
        Assert.Equal(string.Empty, args);
    }

    [Fact]
    public void ShellSplit_leading_trailing_spaces_are_trimmed()
    {
        // The whole command line is Trim()'d first, so trailing spaces are removed.
        // Internal extra spaces between command and first arg are consumed by TrimStart()
        // on the arg portion.
        var (cmd, args) = McpAddCommand.ShellSplit("  dotnet   run  ");
        Assert.Equal("dotnet", cmd);
        Assert.Equal("run", args);
    }

    [Fact]
    public void ShellSplit_empty_string_returns_empty_tuple()
    {
        var (cmd, args) = McpAddCommand.ShellSplit(string.Empty);
        Assert.Equal(string.Empty, cmd);
        Assert.Equal(string.Empty, args);
    }

    [Fact]
    public void ShellSplit_whitespace_only_returns_empty_tuple()
    {
        var (cmd, args) = McpAddCommand.ShellSplit("   ");
        Assert.Equal(string.Empty, cmd);
        Assert.Equal(string.Empty, args);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // TokenizeArgs edge cases
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TokenizeArgs_empty_returns_empty_array()
    {
        Assert.Empty(McpAddCommand.TokenizeArgs(string.Empty));
    }

    [Fact]
    public void TokenizeArgs_whitespace_only_returns_empty_array()
    {
        Assert.Empty(McpAddCommand.TokenizeArgs("   "));
    }

    [Fact]
    public void TokenizeArgs_simple_args_split_on_spaces()
    {
        var tokens = McpAddCommand.TokenizeArgs("run --project foo");
        Assert.Equal(new[] { "run", "--project", "foo" }, tokens);
    }

    [Fact]
    public void TokenizeArgs_quoted_segment_with_spaces_is_single_token()
    {
        // --name "my server" → ["--name", "my server"]
        var tokens = McpAddCommand.TokenizeArgs("--name \"my server\"");
        Assert.Equal(new[] { "--name", "my server" }, tokens);
    }

    [Fact]
    public void TokenizeArgs_unterminated_quote_treats_rest_as_one_token()
    {
        // "\"unterminated" → ["unterminated"]  (quotes stripped, rest is one token)
        var tokens = McpAddCommand.TokenizeArgs("\"unterminated");
        Assert.Equal(new[] { "unterminated" }, tokens);
    }

    [Fact]
    public void TokenizeArgs_leading_and_trailing_spaces_ignored()
    {
        var tokens = McpAddCommand.TokenizeArgs("  a  b  ");
        Assert.Equal(new[] { "a", "b" }, tokens);
    }

    [Fact]
    public void TokenizeArgs_multiple_quoted_segments()
    {
        // --a "b c" --d "e f" → ["--a", "b c", "--d", "e f"]
        var tokens = McpAddCommand.TokenizeArgs("--a \"b c\" --d \"e f\"");
        Assert.Equal(new[] { "--a", "b c", "--d", "e f" }, tokens);
    }

    [Fact]
    public void TokenizeArgs_single_unquoted_arg()
    {
        var tokens = McpAddCommand.TokenizeArgs("--verbose");
        Assert.Equal(new[] { "--verbose" }, tokens);
    }

    /// <summary>The owner approves the list from TokenizeArgs, so it must be what really starts.</summary>
    [SkippableTheory]
    [InlineData("run --project foo")]
    [InlineData("  a  b  ")]
    [InlineData("--name \"my server\"")]
    [InlineData("--empty \"\" last")]
    [InlineData("a\tb")]
    [InlineData("a\" \"b c")]
    [InlineData("\\\"a b\\\"")]
    [InlineData("\"say \\\"hi\\\" now\" x")]
    [InlineData("\"say \"\"hi\"\" now\" x")]
    [InlineData("\"C:\\my dir\\\\\" x\\y \\")]
    [InlineData("a\\\\\\\"b c")]
    [InlineData("\"unterminated x")]
    [InlineData("\"unterminated\\")]
    [InlineData("a \"")]
    public async Task TokenizeArgs_gives_the_arguments_the_process_receives(string arguments)
    {
        Skip.If(OperatingSystem.IsWindows(), "needs printf from a POSIX shell");

        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/sh",
            Arguments = "-c \"printf '<%s>' \\\"$@\\\"\" sh " + arguments,
            RedirectStandardOutput = true,
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var received = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal(received, string.Concat(McpAddCommand.TokenizeArgs(arguments).Select(a => $"<{a}>")));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // #105/#96: TryValidateName
    // ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("my-server")]
    [InlineData("my_server")]
    [InlineData("My Server 1")]
    [InlineData("abc123")]
    public void TryValidateName_accepts_valid_names(string name)
    {
        Assert.True(McpAddCommand.TryValidateName(name, out var error));
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("bad/slash")]
    [InlineData("bad:colon")]
    [InlineData("emoji😀")]
    public void TryValidateName_rejects_invalid_names(string name)
    {
        Assert.False(McpAddCommand.TryValidateName(name, out var error));
        Assert.NotEqual(string.Empty, error);
    }

    [Fact]
    public void TryValidateName_rejects_names_over_64_chars()
    {
        var tooLong = new string('a', 65);
        Assert.False(McpAddCommand.TryValidateName(tooLong, out var error));
        Assert.Contains("64", error);
    }
}
