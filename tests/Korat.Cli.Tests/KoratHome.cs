using System.Diagnostics;
using System.Text;
using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// An isolated home directory for the built <c>korat</c> executable. Use it for what an
/// in-process test cannot show: process exit codes, stderr, and what a command leaves on disk.
/// </summary>
internal sealed class KoratHome : IAsyncDisposable
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);
    private readonly List<Process> _started = [];

    public KoratHome()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("korat-home-").FullName;
        ConfigPath = Path.Combine(Directory, "config", "config.json");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
    }

    public string Directory { get; }
    public string ConfigPath { get; }
    public string KoratDirectory => Path.Combine(Directory, ".korat");
    public LocalIdentityStore Config => new(ConfigPath);
    public Dictionary<string, string?> Environment { get; } = [];
    /// <summary>What <see cref="Start"/> starts.</summary>
    public string Program { get; set; } = BuiltExecutable("Korat.Cli");

    /// <summary>What sets a korat process apart from one of the person who runs the tests.</summary>
    public IEnumerable<KeyValuePair<string, string?>> Variables => new Dictionary<string, string?>
    {
        ["HOME"] = Directory,
        ["USERPROFILE"] = Directory,
        ["XDG_CONFIG_HOME"] = Path.Combine(Directory, ".config"),
        ["KORAT_CONFIG"] = ConfigPath,
        ["KORAT_TELEMETRY"] = "0",
        ["NO_PROXY"] = "127.0.0.1,localhost",
    }.Concat(Environment);

    /// <summary>
    /// The executable in an app's own build output, not the copy beside the tests. The tests run
    /// on the ASP.NET framework, so their directory lacks assemblies that framework provides.
    /// </summary>
    public static string BuiltExecutable(string app)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory); // …/tests/Korat.Cli.Tests/bin/<configuration>/<framework>
        var project = output.Parent!.Parent!.Parent!;
        return Path.Combine(project.Parent!.Parent!.FullName, "apps", app, "bin",
            output.Parent.Name, output.Name, OperatingSystem.IsWindows() ? app + ".exe" : app);
    }

    public async Task<KoratRun> RunAsync(params string[] arguments)
    {
        var running = Start(arguments);
        await running.Process.WaitForExitAsync().WaitAsync(RunTimeout);
        running.Process.WaitForExit(); // drains the redirected output
        return new KoratRun(running.Process.ExitCode, running.Output, running.Error);
    }

    public RunningKorat Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(Program, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var name in start.Environment.Keys.Where(name =>
                     name.StartsWith("KORAT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (var (name, value) in Variables)
            start.Environment[name] = value;

        var process = new Process { StartInfo = start };
        var running = new RunningKorat(process);
        process.Start();
        _started.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return running;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in _started)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(RunTimeout);
                }
            }
            catch (InvalidOperationException) { /* already gone */ }
            process.Dispose();
        }
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch { /* best-effort */ }
    }
}

internal sealed record KoratRun(int ExitCode, string Output, string Error)
{
    public override string ToString() => $"exit {ExitCode}\n--- stdout\n{Output}\n--- stderr\n{Error}";
}

internal sealed class RunningKorat
{
    private readonly StringBuilder _output = new();
    private readonly StringBuilder _error = new();

    public RunningKorat(Process process)
    {
        Process = process;
        process.OutputDataReceived += (_, line) => Append(_output, line.Data);
        process.ErrorDataReceived += (_, line) => Append(_error, line.Data);
    }

    public Process Process { get; }
    public string Output { get { lock (_output) return _output.ToString(); } }
    public string Error { get { lock (_error) return _error.ToString(); } }

    /// <summary>Waits until stdout or stderr contains <paramref name="text"/>.</summary>
    public async Task SaysAsync(string text)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < FakeHub.Deadline; await Task.Delay(50))
            if (Output.Contains(text, StringComparison.Ordinal) || Error.Contains(text, StringComparison.Ordinal))
                return;
        Assert.Fail($"'{text}' never appeared.\n--- stdout\n{Output}\n--- stderr\n{Error}");
    }

    /// <summary>Presses Ctrl+C and returns the exit code.</summary>
    public Task<int> InterruptAsync() =>
        OperatingSystem.IsWindows() ? PressAsync("Ctrl+C") : SignalAsync("-INT");

    /// <summary>Presses Ctrl+C or Ctrl+Break in its console and returns the exit code. Windows only.</summary>
    public async Task<int> PressAsync(string key)
    {
        using var press = Process.Start(Path.Combine(AppContext.BaseDirectory, "PublisherTestChild.exe"),
            ["press", key, Process.Id.ToString()]);
        await press.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        Assert.Equal(0, press.ExitCode);
        // WaitForExitAsync would also wait for the output, which a server left behind keeps open.
        Assert.True(Process.WaitForExit(TimeSpan.FromSeconds(20)), $"It is still running after {key}.");
        return Process.ExitCode;
    }

    /// <summary>Stops it the way systemd does and returns the exit code. Unix only.</summary>
    public Task<int> TerminateAsync() => SignalAsync("-TERM");

    private async Task<int> SignalAsync(string signal)
    {
        using (var kill = Process.Start("kill", [signal, Process.Id.ToString()]))
            await kill.WaitForExitAsync();
        await Process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        return Process.ExitCode;
    }

    private static void Append(StringBuilder target, string? line)
    {
        if (line is null) return;
        lock (target) target.Append(line).Append('\n');
    }
}
