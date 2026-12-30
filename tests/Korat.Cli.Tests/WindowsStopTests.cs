using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Korat.Cli.Commands;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

/// <summary>
/// The ways to stop <c>korat up</c> and the service on Windows, each with the real executable. Its
/// MCP server ignores a closed stdin and was started through a script, so there is a
/// <c>cmd.exe</c> in between. Neither may be left behind.
/// </summary>
public sealed class WindowsStopTests
{
    [SkippableTheory]
    [InlineData("Ctrl+C", "service", "run")]
    [InlineData("Ctrl+C", "up")]
    [InlineData("Ctrl+Break", "service", "run")]
    [InlineData("Ctrl+Break", "up")]
    public async Task A_key_in_the_console_stops_it_together_with_its_MCP_servers(string key, params string[] command)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks a Windows console");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await PrepareAsync(hub, home);
        var korat = home.Start(command);
        var servers = await ServeAsync(hub, korat);

        var exitCode = await korat.PressAsync(key);

        await AssertGoneAsync(servers);
        Assert.Equal(0, exitCode);
    }

    /// <summary>There the service does not end by itself when somebody has to sign in.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_in_the_console_stops_a_service_that_waits_for_a_sign_in(bool refused)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks a Windows console");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        if (refused) await hub.SignInAsync(home);
        var korat = home.Start("service", "run");
        if (refused)
        {
            var connection = await hub.NextConnectionAsync();
            hub.Answer = message => message.PayloadCase == Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase.Hello
                ? [FakeHub.Deny("Invalid node auth token")] : null;
            connection.Drop(Grpc.Core.StatusCode.Unauthenticated);
        }
        await korat.SaysAsync(refused ? "Run `korat login` to sign in again." : "Run `korat login` first.");

        Assert.Equal(0, await korat.InterruptAsync());
    }

    /// <summary>For example a browser with a sign-in page. Only a forced end takes it along.</summary>
    [SkippableFact]
    public async Task An_orderly_stop_leaves_open_what_a_server_has_started_for_the_user()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks a Windows job");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        // The script itself ends with its stdin, the program that it opened does not.
        await PrepareAsync(hub, home, $"@start \"\" /b \"{Child}\" ignore-stdin\r\n@findstr \"^\" >nul\r\n");
        var korat = home.Start("service", "run");
        var (_, opened) = await OpenSessionAsync(hub, korat);

        Assert.Equal(0, await korat.InterruptAsync());

        Assert.False(opened.WaitForExit(TimeSpan.FromSeconds(2)));
        opened.Kill();
    }

    /// <summary>
    /// Then a server may still run, so Windows has to end everything that korat has started. The
    /// server here cannot end, because a debugger holds it.
    /// </summary>
    [SkippableTheory]
    [InlineData(false, "service", "run")]
    [InlineData(false, "up")]
    [InlineData(true, "service", "run")]
    [InlineData(true, "up")]
    public async Task Without_a_confirmed_end_of_a_server_nothing_is_left_open(bool reconnects, params string[] command)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks a Windows job");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        // The shell in between ends at once, so korat does not find the opened program as a child of
        // the server. 259 is the exit code that Windows also reports for a program that still runs.
        await PrepareAsync(hub, home,
            $"@cmd /c start \"\" /b \"{Child}\" ignore-stdin\r\n@findstr \"^\" >nul\r\n@exit 259\r\n");
        var korat = home.Start(command);
        var (connection, opened) = await OpenSessionAsync(hub, korat);
        var server = int.Parse(await PowerShellAsync(
            $"(Get-CimInstance Win32_Process -Filter 'ParentProcessId={korat.Process.Id} AND Name=\"cmd.exe\"').ProcessId"),
            CultureInfo.InvariantCulture);
        using var debugger = Process.Start(new ProcessStartInfo(Child, ["hold-exit", $"{server}"]) { RedirectStandardOutput = true })!;
        try
        {
            Assert.Equal("READY", await debugger.StandardOutput.ReadLineAsync().WaitAsync(FakeHub.Deadline));
            if (reconnects)
            {
                connection.Drop();
                await hub.NextConnectionAsync();
                await korat.SaysAsync("Could not confirm local process shutdown");
            }
            Assert.False(opened.HasExited);
            var started = opened.StartTime;

            Assert.Equal(0, await korat.InterruptAsync());

            Assert.Contains("Could not confirm local process shutdown", korat.Error);
            await AssertGoneAsync([opened]);
            // By itself it would end 30 seconds after its start.
            Assert.True(DateTime.Now - started < TimeSpan.FromSeconds(28), "The check took too long.");
        }
        finally { debugger.Kill(); }
    }

    /// <summary>So that `korat service reinstall` does not start what it cannot finish.</summary>
    [SkippableFact, SupportedOSPlatform("windows")]
    public async Task A_command_can_tell_whether_it_would_end_together_with_a_publisher()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks a Windows job");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await PrepareAsync(hub, home);
        var korat = home.Start("service", "run");
        var servers = await ServeAsync(hub, korat);

        Assert.All(servers, server => Assert.True(WindowsJob.Ties(server, korat.Process)));
        using var outside = Process.GetCurrentProcess();
        Assert.False(WindowsJob.Ties(outside, korat.Process));
        Assert.False(WindowsJob.Ties(outside, outside)); // not a publisher at all
    }

    /// <summary>The task manager does this, and <c>korat service stop</c> without a scheduled task.</summary>
    [SkippableTheory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task Ending_only_its_process_ends_its_MCP_servers(params string[] command)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks how Windows ends a process");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await PrepareAsync(hub, home);
        var korat = home.Start(command);
        var servers = await ServeAsync(hub, korat);

        korat.Process.Kill(entireProcessTree: false);

        await AssertGoneAsync(servers);
    }

    [SkippableFact]
    public async Task The_task_scheduler_stops_it_together_with_its_MCP_servers()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows has the task scheduler");
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        await PrepareAsync(hub, home);
        // The task runs korat's own code, but in the process of a program that first sets the environment.
        var run = Path.Combine(home.Directory, "run");
        await File.WriteAllLinesAsync(run, [.. home.Variables.Select(v => $"{v.Key}={v.Value}"),
            Path.ChangeExtension(KoratHome.BuiltExecutable("Korat.Cli"), ".dll"), "service", "run", "--background"]);
        // A name of its own: the installed service of this computer is not touched.
        var task = $"KoratTest-{Guid.NewGuid():N}";
        await SchedulerAsync("/Create", "/TN", task, "/TR", $"\"{Child}\" run \"{run}\"", "/SC", "ONCE", "/ST", "00:00", "/F");
        try
        {
            var clock = Stopwatch.StartNew();
            await SchedulerAsync("/Run", "/TN", task);
            var asked = clock.ElapsedMilliseconds;
            Process[] servers;
            try { servers = await ServeAsync(hub); }
            catch (Exception ex)
            {
                var report = await PowerShellAsync($"schtasks /Query /TN {task} /V /FO LIST; Get-ScheduledTaskInfo -TaskName {task} | Format-List; " +
                    "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'PublisherTestChild|Korat|taskeng|taskhost' } | Select-Object ProcessId,ParentProcessId,CreationDate,KernelModeTime,UserModeTime,CommandLine | Format-List; " +
                    $"Get-WinEvent -LogName Microsoft-Windows-TaskScheduler/Operational -MaxEvents 400 -ErrorAction SilentlyContinue | Where-Object {{ $_.Message -match '{task}' }} | Select-Object TimeCreated,Id,Message | Format-List; " +
                    "Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=(Get-Date).AddMinutes(-2)} -ErrorAction SilentlyContinue | Select-Object TimeCreated,ProviderName,Id,Message | Format-List; " +
                    $"Get-ChildItem -Recurse -File '{home.Directory}' | Select-Object FullName,Length,LastWriteTime | Format-List; Get-ChildItem -Recurse -File '{home.Directory}' -Include *.log | Get-Content");
                throw new InvalidOperationException($"asked after {asked} ms, now {DateTime.UtcNow:O} {clock.ElapsedMilliseconds} ms\n{report}", ex);
            }
            await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "scheduler-times.txt"), $"{DateTime.UtcNow:O} asked {asked} ms, served {clock.ElapsedMilliseconds} ms\n");

            await SchedulerAsync("/End", "/TN", task);

            await AssertGoneAsync(servers);
        }
        finally
        {
            await SchedulerAsync("/Delete", "/TN", task, "/F");
        }
    }

    // Longer than an orderly stop takes. The server ends by itself only 30 seconds after its start.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly string Child = Path.Combine(AppContext.BaseDirectory, "PublisherTestChild.exe");

    private static async Task PrepareAsync(FakeHub hub, KoratHome home, string? script = null)
    {
        await File.WriteAllTextAsync(Path.Combine(home.Directory, "stubborn-mcp.cmd"), script ?? $"@\"{Child}\" %*\r\n");
        home.Environment["PATH"] = home.Directory + ";" + Environment.GetEnvironmentVariable("PATH");
        await hub.SignInAsync(home, new LocalMcpServer
        {
            DisplayName = "stubborn", LaunchCommand = "stubborn-mcp", LaunchArguments = "ignore-stdin",
        });
    }

    /// <summary>Opens a session and returns the server and the <c>cmd.exe</c> that started it.</summary>
    private static async Task<Process[]> ServeAsync(FakeHub hub, RunningKorat? korat = null)
    {
        var (_, server) = await OpenSessionAsync(hub, korat);
        var shell = Process.GetProcessById(await ParentAsync(server.Id));
        Assert.Equal("cmd", shell.ProcessName, ignoreCase: true);
        Assert.False(server.HasExited || shell.HasExited);
        return [server, shell];
    }

    private static async Task<(HubConnection Connection, Process Answered)> OpenSessionAsync(FakeHub hub, RunningKorat? korat)
    {
        var connection = await hub.NextConnectionAsync();
        if (korat is not null) await korat.SaysAsync("'stubborn'");
        else await connection.NextAsync(Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase.SyncMcpServers);
        await connection.SendFrameAsync("a", "stubborn", "hello\n");
        var ready = await connection.ReadUntilAsync("a", "\n");
        return (connection, Process.GetProcessById(int.Parse(ready.Split(' ')[1], CultureInfo.InvariantCulture)));
    }

    private static async Task AssertGoneAsync(Process[] processes)
    {
        using var deadline = new CancellationTokenSource(Patience);
        foreach (var process in processes)
        {
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { Assert.Fail($"{process.ProcessName} is still running."); }
        }
    }

    internal static async Task<int> ParentAsync(int process) => int.Parse(await PowerShellAsync(
        $"(Get-CimInstance Win32_Process -Filter 'ProcessId={process}').ParentProcessId"), CultureInfo.InvariantCulture);

    private static Task<string> PowerShellAsync(string command) =>
        RunAsync("powershell.exe", "-NoProfile", "-Command", command);

    private static Task SchedulerAsync(params string[] arguments) => RunAsync("schtasks.exe", arguments);

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        Assert.True(process.ExitCode == 0, $"{program} {arguments[0]}: {await output}{await error}");
        return (await output).Trim();
    }
}
