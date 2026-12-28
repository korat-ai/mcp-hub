using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;

namespace Korat.Cli.Tests;

/// <summary>
/// Servers that start with the real <c>npx</c> and <c>uvx</c>, as most published ones do. Both put
/// processes of their own between korat and the server. The packages come from
/// <c>tests/launchers</c>, and nothing is downloaded here, see <c>docs/dev/cli.md</c>.
/// </summary>
public sealed class LauncherTests(LauncherTests.Launchers launchers) : IClassFixture<LauncherTests.Launchers>
{
    private const string Npx = "npx", Uvx = "uvx";

    [SkippableTheory]
    [InlineData(Npx)]
    [InlineData(Uvx)]
    public async Task A_server_receives_the_approved_arguments_and_answers(string launcher)
    {
        const string Line = "--root \"two words\" https://example.test/?a=1&b=2 \"a & b\" @scope/name@1.2 --имя=é last";
        await using var server = launchers.Start(launcher, Line);

        var answer = await AskAsync(server, "привет & \"hello\"");

        Assert.Equal(McpAddCommand.TokenizeArgs(Line), answer.Arguments);
        Assert.Equal("привет & \"hello\"", answer.Received);
    }

    [SkippableTheory]
    [InlineData(Npx, "")]
    [InlineData(Uvx, "")]
    [InlineData(Npx, "ignore-stdin")]
    [InlineData(Uvx, "ignore-stdin")]
    public async Task After_the_stop_nothing_of_it_is_left(string launcher, string behaviour)
    {
        await using var server = launchers.Start(launcher, behaviour);
        var processes = await BetweenKoratAndAsync((await AskAsync(server, "hello")).Process);
        Assert.True(processes.Count > 1, "The launcher has no process of its own.");
        Assert.All(processes, process => Assert.False(process.HasExited));
        var names = processes.ToDictionary(process => process, process => process.ProcessName);

        await server.ShutdownAsync();

        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(100))
            if (processes.All(process => process.HasExited)) return;
        Assert.Fail("From korat to the server: " + string.Join(", ", processes.AsEnumerable().Reverse()
            .Select(process => $"{names[process]} {(process.HasExited ? "has ended" : "is still running")}")));
    }

    private sealed record Answer(int Process, string[] Arguments, string Received);

    private static async Task<Answer> AskAsync(McpServerProcess server, string line)
    {
        await server.WriteStdinAsync(Encoding.UTF8.GetBytes(line + "\n"), default);
        var output = new MemoryStream();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await foreach (var chunk in server.StdoutChunks.ReadAllAsync(deadline.Token))
        {
            output.Write(chunk);
            if (chunk[^1] == '\n') return JsonSerializer.Deserialize<Answer>(output.ToArray(), JsonSerializerOptions.Web)!;
        }
        throw new InvalidOperationException($"The server ended without an answer: {Encoding.UTF8.GetString(output.ToArray())}");
    }

    /// <summary>The server, the process that started it, and so on up to the one that korat started.</summary>
    private static async Task<List<Process>> BetweenKoratAndAsync(int server)
    {
        var processes = new List<Process>();
        for (var id = server; id != Environment.ProcessId; id = await ParentAsync(id))
        {
            Assert.True(id > 1, "The server is not a descendant of korat.");
            processes.Add(Process.GetProcessById(id));
        }
        return processes;
    }

    private static async Task<int> ParentAsync(int process)
    {
        if (OperatingSystem.IsWindows()) return await WindowsStopTests.ParentAsync(process);
        var parent = (await File.ReadAllLinesAsync($"/proc/{process}/status")).Single(line => line.StartsWith("PPid:", StringComparison.Ordinal));
        return int.Parse(parent["PPid:".Length..], CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The directory with the two packed servers. The launchers keep their files there too, and may
    /// not use the network, so that a failed download is not mistaken for a fault of korat.
    /// </summary>
    public sealed class Launchers
    {
        private readonly string? _directory = Environment.GetEnvironmentVariable("KORAT_TEST_LAUNCHERS");

        public Launchers()
        {
            if (_directory is null) return;
            foreach (var (name, value) in new[]
                     {
                         ("npm_config_offline", "true"), ("npm_config_cache", Path.Combine(_directory, "npm-cache")),
                         ("UV_OFFLINE", "1"), ("UV_CACHE_DIR", Path.Combine(_directory, "uv-cache")),
                         ("UV_NO_INDEX", "1"), ("UV_FIND_LINKS", _directory), ("UV_PYTHON_DOWNLOADS", "never"),
                     })
                Environment.SetEnvironmentVariable(name, value);
        }

        internal McpServerProcess Start(string launcher, string arguments)
        {
            Skip.If(_directory is null, "needs npx, uvx and the packages from tests/launchers, see docs/dev/cli.md");
            var package = launcher == Npx
                ? $"-y \"--package={Path.Combine(_directory, "korat-check-launcher-1.0.0.tgz")}\" korat-launcher-check"
                : "korat-launcher-check@1.0.0";
            return new McpServerProcess(launcher, $"{package} {arguments}");
        }
    }
}
