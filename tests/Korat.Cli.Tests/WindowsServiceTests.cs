using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Config;
using Korat.Cli.Service;
using Microsoft.Win32;
using static Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// The whole life of the installed service with the real Task Scheduler and the program as it is
/// released. It installs a service for the user who runs it, so it needs a machine that is thrown
/// away. <c>tests/service/check_windows_service.ps1</c> prepares one and sets the variables.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceTests : IAsyncLifetime
{
    private static readonly string? Korat = Environment.GetEnvironmentVariable("KORAT_TEST_WINDOWS_SERVICE_PROGRAM");
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Log = Path.Combine(Home, ".korat", "logs", "service.log");
    private static readonly string Child = Path.Combine(AppContext.BaseDirectory, "PublisherTestChild.exe");

    // The task starts a runtime that has ended with the next full minute.
    private static readonly TimeSpan NextMinute = TimeSpan.FromSeconds(65);

    private FakeHub _hub = null!;
    private HubConnection _connection = null!;
    private readonly List<Process> _byHand = [];

    public async Task InitializeAsync()
    {
        if (Korat is null) return;
        Assert.False(await TaskExistsAsync() || ScheduledTaskController.ReadRunKeyValue() is not null,
            "This user has a korat service. The test would replace it.");
        Assert.False(File.Exists(Log), "This user has a log of the korat service.");
        OwnFiles.AssertNone();
        await MadeUpRelease.InstallOldAsync(Korat);
        await KoratAsync(0, $"korat {MadeUpRelease.OldVersion}+", "version");
        _hub = await FakeHub.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (Korat is null || _hub is null) return;
        // With the means of Windows: the test may have failed because korat's do not work.
        if (await TaskExistsAsync()) await SchedulerAsync("/Delete", "/F");
        using (var run = Registry.CurrentUser.OpenSubKey(RunKeyCommand.KeyPath, writable: true))
            run?.DeleteValue(RunKeyCommand.ValueName, throwOnMissingValue: false);
        foreach (var process in _byHand)
        {
            process.Kill();
            await process.WaitForExitAsync();
            process.Dispose();
        }
        foreach (var id in await RuntimesAsync())
            try
            {
                using var runtime = Process.GetProcessById(id);
                runtime.Kill();
                // Until then it can still have its files open.
                await runtime.WaitForExitAsync();
            }
            catch (ArgumentException) { /* gone */ }
        OwnFiles.Delete();
        if (File.Exists(Log)) File.Delete(Log);
        await _hub.DisposeAsync();
    }

    [SkippableFact]
    public async Task It_runs_from_the_installation_to_the_removal()
    {
        SkipWithoutThrowAwayMachine();
        await SignInAsync();

        await KoratAsync(0, "Scheduled task 'KoratNode' registered.", "service", "install");
        var first = await ServeAsync();
        await AssertNoWindowAsync(first.Service);
        var status = await KoratAsync(0, "Installed : True", "service", "status");
        Assert.Contains("Running   : True", status);
        Assert.Contains($"Log       : {Log}\r\n", status);
        await AssertSettingsAsync();

        // The minutes that follow, and one more installation, do not start a second runtime.
        await Task.Delay(NextMinute);
        Assert.Equal([first.Service.Id], await RuntimesAsync());
        await KoratAsync(0, "installed successfully", "service", "install");
        await Task.Delay(NextMinute);
        Assert.Equal([first.Service.Id], await RuntimesAsync());

        // A crash: it comes back by itself, and the MCP server of the dead process does not stay behind.
        first = (first.Service, await StartServerAsync("b"));
        first.Service.Kill();
        await AssertGoneAsync(first);
        var second = await ServeAsync();
        Assert.Equal([second.Service.Id], await RuntimesAsync());
        await AssertNoWindowAsync(second.Service);
        await LogSaysAsync($"[{second.Service.Id}] [service] Publisher runtime ");

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        await AssertGoneAsync(second);
        var third = await ServeAsync();
        Assert.Equal([third.Service.Id], await RuntimesAsync());

        // Neither belongs to the service: a publisher in a terminal, and an MCP client that waits for the hub.
        var up = StartByHand("up");
        await _hub.NextConnectionAsync();
        for (var waited = Stopwatch.StartNew(); !(await ConsoleAsync(up)).Output.Contains("The korat service is running"); await Task.Delay(200))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "It did not name the service.");
        _hub.Rest = context => Task.Delay(Timeout.Infinite, context.RequestAborted);
        var client = StartByHand("connect", "practice", "--agent", "claude", "--setup", "--no-browser");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(up.HasExited, "`korat up` ended by itself.");
        Assert.False(client.HasExited, "`korat connect` ended by itself.");

        await KoratAsync(0, "Scheduled task 'KoratNode' removed.", "service", "uninstall");
        await AssertGoneAsync(third);
        Assert.False(up.HasExited || client.HasExited);
        Assert.False(await TaskExistsAsync());
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : False", "service", "status"));
        await Task.Delay(NextMinute);
        Assert.Empty(await RuntimesAsync());
    }

    [SkippableFact]
    public async Task Its_log_has_what_happened_and_nothing_that_was_said()
    {
        SkipWithoutThrowAwayMachine();
        await SignInAsync($"@echo confidential diagnosis 1>&2\r\n@\"{Child}\" echo\r\n",
            new LocalMcpServer { DisplayName = "broken", LaunchCommand = Path.Combine(Home, "no such program.exe"), LaunchArguments = "--key confidential" });
        await KoratAsync(0, "installed successfully", "service", "install");
        await ServeAsync();

        await _connection.SendFrameAsync("a", "practice", "confidential question\n");
        await _connection.ReadUntilAsync("a", "heard confidential question");
        await _connection.SendFrameAsync("b", "broken", "confidential question\n");
        await LogSaysAsync("could not start MCP server 'broken'");
        _connection.Drop();
        await _hub.NextConnectionAsync();

        await LogSaysAsync($"[service] korat {_connection.Hello.CliVersion}+");
        await LogSaysAsync("spawning MCP server 'practice'");
        var log = await LogSaysAsync("Disconnected from cloud");
        Assert.All(new[] { "confidential", "heard", "READY", _hub.Token }, said => Assert.DoesNotContain(said, log));
    }

    /// <summary>Also when the terminal has no shell and starts nothing but korat. Nobody reads the output through a pipe.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Started_in_a_terminal_it_writes_there(bool shell)
    {
        SkipWithoutThrowAwayMachine();
        var terminal = shell ? StartByHand(new ProcessStartInfo("cmd.exe", $"/d /c \"\"{Korat}\" service run\""))
            : StartByHand("service", "run");
        await RuntimeAsync();

        for (var waited = Stopwatch.StartNew(); !(await ConsoleAsync(terminal)).Output.Contains("Run `korat login` first."); await Task.Delay(200))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "It said nothing there.");

        Assert.False(File.Exists(Log));
    }

    [SkippableTheory]
    [InlineData("powershell.exe")]
    [InlineData("korat upgrade")]
    public async Task Its_update_ends_no_session_and_names_the_reinstallation(string way)
    {
        SkipWithoutThrowAwayMachine();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await SignInAsync($"@\"{Child}\" echo\r\n");
        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsync();
        Assert.Equal(MadeUpRelease.OldVersion, _connection.Hello.CliVersion);

        var update = await release.UpdateAsync(way);

        MadeUpRelease.AssertNamesReinstallation(update);
        await KoratAsync(0, $"korat {MadeUpRelease.NewVersion}+", "version");
        await _connection.SendFrameAsync("a", "practice", "after the update\n");
        await _connection.ReadUntilAsync("a", "heard after the update");
        using var another = await StartServerAsync("b");
        Assert.False(first.Server.HasExited || another.HasExited);
        Assert.Equal([first.Service.Id], await RuntimesAsync());

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        await AssertGoneAsync(first.Service, first.Server, another);
        await ServeAsync();
        Assert.Equal(MadeUpRelease.NewVersion, _connection.Hello.CliVersion);

        // Everybody could start it before. Windows may first create the profile of that user, and a practice
        // server ends by itself after 30 seconds, so this comes when no session is needed any more.
        await KoratAsync(0, $"korat {MadeUpRelease.NewVersion}+", ordinary: true, "version");
    }

    /// <summary>The launchers put processes of their own between the service and the server, see <see cref="LauncherTests"/>.</summary>
    [SkippableTheory]
    [InlineData("npx.cmd")]
    [InlineData("uvx.exe")]
    public async Task A_server_behind_a_launcher_outlives_its_update_and_ends_with_it(string launcher)
    {
        SkipWithoutThrowAwayMachine();
        var packages = Environment.GetEnvironmentVariable("KORAT_TEST_LAUNCHERS");
        Skip.If(packages is null, "needs npx, uvx and the packages from tests/launchers, see docs/dev/cli.md");
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        // The service gets no variables from here, so that everything is in the command.
        await _hub.SignInAsync(Path.Combine(Home, ".korat"), new LocalIdentityStore(), new LocalMcpServer
        {
            DisplayName = "practice",
            LaunchCommand = Environment.GetEnvironmentVariable("PATH")!.Split(';').Select(d => Path.Combine(d, launcher)).First(File.Exists),
            LaunchArguments = (launcher == "npx.cmd"
                ? $"-y --offline \"--cache={packages}\\npm-cache\" \"--package={packages}\\korat-check-launcher-1.0.0.tgz\" korat-launcher-check"
                : $"--offline --cache-dir \"{packages}\\uv-cache\" --no-index --find-links \"{packages}\" korat-launcher-check@1.0.0") + " ignore-stdin",
        });
        await KoratAsync(0, "installed successfully", "service", "install");
        var processes = await ServeAsync();

        var update = await release.UpdateAsync("powershell.exe");

        MadeUpRelease.AssertNamesReinstallation(update);
        Assert.Equal("after the update", (await AskAsync("after the update")).Received);
        Assert.All(processes, process => Assert.False(process.HasExited));

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        await AssertGoneAsync(processes);
        processes = await ServeAsync();
        Assert.Equal(MadeUpRelease.NewVersion, _connection.Hello.CliVersion);

        await KoratAsync(0, "Scheduled task 'KoratNode' removed.", "service", "uninstall");
        await AssertGoneAsync(processes);

        async Task<LauncherTests.Answer> AskAsync(string question)
        {
            await _connection.SendFrameAsync("a", "practice", question + "\n");
            return JsonSerializer.Deserialize<LauncherTests.Answer>(await _connection.ReadUntilAsync("a", "\n"), JsonSerializerOptions.Web)!;
        }

        async Task<Process[]> ServeAsync()
        {
            var service = await RuntimeAsync();
            _connection = await _hub.NextConnectionAsync();
            await _connection.NextAsync(SyncMcpServers);
            var between = await LauncherTests.BetweenAsync(service, (await AskAsync("hello")).Process);
            Assert.True(between.Count > 1, "The launcher has no process of its own.");
            Assert.All(between, process => Assert.False(process.HasExited));
            return [.. between, Process.GetProcessById(service)];
        }
    }

    [SkippableTheory]
    [InlineData("powershell.exe")]
    [InlineData("korat upgrade")]
    public async Task Its_update_names_the_reinstallation_when_it_does_not_run(string way)
    {
        SkipWithoutThrowAwayMachine();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await SignInAsync();
        await KoratAsync(0, "installed successfully", "service", "install");
        await RuntimeAsync();
        await SchedulerAsync("/Change", "/DISABLE");
        foreach (var runtime in await RuntimesAsync()) Process.GetProcessById(runtime).Kill();

        var update = await release.UpdateAsync(way);

        MadeUpRelease.AssertNamesReinstallation(update);
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : True", "service", "status"));
        Assert.Empty(await RuntimesAsync());
    }

    /// <summary>
    /// The earlier version is an older commit, before the service got its log. No test can sign in to the
    /// desktop anew, so the Task Scheduler starts the service again after its end.
    /// </summary>
    [SkippableFact]
    public async Task From_an_earlier_version_it_goes_on_and_starts_again_as_the_current_one()
    {
        SkipWithoutEarlierVersion();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await release.InstallEarlierAsync();
        await WriteOwnFilesAsync();
        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsAsync(MadeUpRelease.EarlierVersion);
        var files = await OwnFiles.ReadAsync();

        MadeUpRelease.AssertNamesReinstallation(await release.UpdateAsync("powershell.exe"));
        await KoratAsync(0, $"korat {MadeUpRelease.NewVersion}+", "version");
        using var another = await AssertGoesOnAsync(first);

        first.Service.Kill();
        await AssertGoneAsync(first.Service, first.Server, another);
        var second = await ServeAsAsync(MadeUpRelease.NewVersion);
        Assert.Equal("service run", await TaskArgumentsAsync());
        Assert.False(File.Exists(Log));

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        await AssertGoneAsync(second);
        var third = await ServeAsAsync(MadeUpRelease.NewVersion);
        Assert.Equal("service run --background", await TaskArgumentsAsync());
        await AssertNoWindowAsync(third.Service);
        await LogSaysAsync($"[{third.Service.Id}] [service] korat {MadeUpRelease.NewVersion}+");

        Assert.Equal(files, await OwnFiles.ReadAsync());
        await AssertRemovedAsync(third);
    }

    /// <summary>The earlier version does not know how the task of the current one starts it.</summary>
    [SkippableFact]
    public async Task Back_at_an_earlier_version_it_starts_again_only_after_its_reinstallation()
    {
        SkipWithoutEarlierVersion();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await release.InstallNewAsync();
        await WriteOwnFilesAsync();
        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsAsync(MadeUpRelease.NewVersion);
        var files = await OwnFiles.ReadAsync();

        MadeUpRelease.AssertNamesReinstallation(await release.UpdateAsync("powershell.exe", MadeUpRelease.EarlierVersion));
        await KoratAsync(0, $"korat {MadeUpRelease.EarlierVersion}+", "version");
        using var another = await AssertGoesOnAsync(first);

        var connections = _hub.Authorizations.Count;
        var before = await LastRunAsync();
        first.Service.Kill();
        await AssertGoneAsync(first.Service, first.Server, another);
        // The task starts it once more, and it ends with 1.
        var last = before;
        for (var waited = Stopwatch.StartNew(); last.Started == before.Started || last.Result != "1"; last = await LastRunAsync())
        {
            Assert.True(waited.Elapsed < NextMinute + TimeSpan.FromSeconds(10), $"The task was {before} and is {last}.");
            await Task.Delay(500);
        }
        // Because of the option that it does not know.
        Assert.Equal("service run --background", await TaskArgumentsAsync());
        var refused = await RunAsync(Korat!, "service", "run", "--background");
        Assert.True(refused.ExitCode == 1 && refused.Error.Contains("'--background'", StringComparison.Ordinal), refused.ToString());
        Assert.Empty(await RuntimesAsync());
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : True", "service", "status"));
        Assert.Equal(connections, _hub.Authorizations.Count);

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        var second = await ServeAsAsync(MadeUpRelease.EarlierVersion);
        Assert.Equal("service run", await TaskArgumentsAsync());

        Assert.Equal(files, await OwnFiles.ReadAsync());
        await AssertRemovedAsync(second);
    }

    private Task WriteOwnFilesAsync()
    {
        var server = Path.Combine(Directory.CreateDirectory(Path.Combine(Home, "my tools")).FullName, "practice-mcp.cmd");
        File.WriteAllText(server, $"@\"{Child}\" echo\r\n");
        return OwnFiles.WriteAsync(_hub, (says, arguments) => KoratAsync(0, says, arguments), $"\"{server}\"");
    }

    /// <summary>It has the sign-in and the servers that were there before, and its server answers.</summary>
    private async Task<(Process Service, Process Server)> ServeAsAsync(string version)
    {
        var processes = await ServeAsync();
        Assert.Equal([processes.Service.Id], await RuntimesAsync());
        await OwnFiles.AssertServesAsync(_connection, _hub, version);
        return processes;
    }

    /// <summary>The same process with the same session, which also starts a server for another one.</summary>
    private async Task<Process> AssertGoesOnAsync((Process Service, Process Server) processes)
    {
        await _connection.SendFrameAsync("a", "practice", "after the update\n");
        await _connection.ReadUntilAsync("a", "heard after the update");
        var another = await StartServerAsync("b");
        Assert.False(processes.Server.HasExited || another.HasExited);
        Assert.Equal([processes.Service.Id], await RuntimesAsync());
        Assert.Contains("Running   : True", await KoratAsync(0, "Installed : True", "service", "status"));
        return another;
    }

    private static async Task AssertRemovedAsync((Process Service, Process Server) processes)
    {
        await KoratAsync(0, "Scheduled task 'KoratNode' removed.", "service", "uninstall");
        await AssertGoneAsync(processes);
        Assert.Empty(await RuntimesAsync());
        Assert.False(await TaskExistsAsync());
        Assert.Null(ScheduledTaskController.ReadRunKeyValue());
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : False", "service", "status"));
    }

    private static async Task<string> TaskArgumentsAsync() =>
        (await StoredTaskAsync()).Descendants(Definition + "Arguments").Single().Value;

    /// <summary>When the task has started korat for the last time, and the exit code of that.</summary>
    private static async Task<(string Started, string Result)> LastRunAsync()
    {
        var run = Checked(await RunAsync("powershell.exe", "-NoProfile", "-Command",
            $"$run = Get-ScheduledTaskInfo -TaskName {SchTasksCommand.TaskName}; $run.LastRunTime.ToString('s'); $run.LastTaskResult"), 0).Split('\n');
        return (run[0].Trim(), run[1].Trim());
    }

    /// <summary>If it ended, the task would start it again every minute.</summary>
    [SkippableFact]
    public async Task It_stays_until_somebody_signs_in()
    {
        SkipWithoutThrowAwayMachine();
        await KoratAsync(0, "installed successfully", "service", "install");
        var waiting = await RuntimeAsync();

        await Task.Delay(NextMinute);
        Assert.Equal([waiting], await RuntimesAsync());
        await SignInAsync();

        Assert.Equal(waiting, (await ServeAsync()).Service.Id);
    }

    [SkippableTheory]
    [InlineData("install")]
    [InlineData("reinstall")]
    [InlineData("uninstall")]
    public async Task One_of_its_MCP_servers_cannot_remove_it(string command)
    {
        SkipWithoutThrowAwayMachine();
        await SignInAsync($"@\"{Korat}\" service {command} 2>&1\r\n@echo ended with %errorlevel%\r\n@\"{Child}\" ignore-stdin\r\n");
        await KoratAsync(0, "installed successfully", "service", "install");
        var runtime = await RuntimeAsync();
        var connection = await _hub.NextConnectionAsync();
        await connection.NextAsync(SyncMcpServers);

        await connection.SendFrameAsync("a", "practice", "hello\n");
        var answer = await connection.ReadUntilAsync("a", "ended with ");
        // The end of the line may come later, or may already be there.
        if (!answer.EndsWith('\n')) answer += await connection.ReadUntilAsync("a", "\n");

        Assert.Contains("Nothing was changed. Run the command in a terminal of its own.", answer);
        Assert.Contains("ended with 1", answer);
        Assert.True(connection.IsOpen);
        Assert.Equal([runtime], await RuntimesAsync());
        Assert.True(await TaskExistsAsync());
    }

    [SkippableFact]
    public async Task Without_the_right_to_create_a_task_it_starts_from_the_registry()
    {
        SkipWithoutThrowAwayMachine();
        await SignInAsync();
        var rights = await RefuseNewTasksAsync();
        (Process Service, Process Server) second;
        try
        {
            await KoratAsync(0, "falling back to per-user registry autostart", "service", "install");
            var first = await ServeAsync();
            await AssertNoWindowAsync(first.Service);
            Assert.Equal($"\"{Korat}\" service run --background", ScheduledTaskController.ReadRunKeyValue());
            Assert.False(await TaskExistsAsync());
            Assert.Contains("Running   : True", await KoratAsync(0, "Installed : True", "service", "status"));

            await KoratAsync(0, "Publisher runtime stopped.", "service", "uninstall");
            await AssertGoneAsync(first);
            Assert.Null(ScheduledTaskController.ReadRunKeyValue());
            Assert.Contains("Running   : False", await KoratAsync(0, "Installed : False", "service", "status"));

            await KoratAsync(0, "falling back to per-user registry autostart", "service", "install");
            second = await ServeAsync();
        }
        finally { await RootFolderAsync($"$folder.SetSecurityDescriptor('{rights}', 0)"); }

        // Now a task is allowed: it takes over, and only one runtime is left.
        await KoratAsync(0, "Scheduled task 'KoratNode' registered.", "service", "install");
        await AssertGoneAsync(second);
        Assert.Null(ScheduledTaskController.ReadRunKeyValue());
        var third = await ServeAsync();
        Assert.Equal([third.Service.Id], await RuntimesAsync());
    }

    /// <summary>Nobody is signed in, so every runtime waits and none ends by itself.</summary>
    [SkippableFact]
    public async Task Installed_twice_from_the_registry_it_runs_once_until_it_is_removed()
    {
        SkipWithoutThrowAwayMachine();
        var rights = await RefuseNewTasksAsync();
        try
        {
            await KoratAsync(0, "Publisher runtime started for this session.", "service", "install");
            var first = Assert.Single(await RuntimesAsync());
            await KoratAsync(0, "Publisher runtime started for this session.", "service", "install");
            Assert.NotEqual(first, Assert.Single(await RuntimesAsync()));

            // Nothing waits between the two: the runtime has to be on record when its installation ends.
            await KoratAsync(0, "Publisher runtime started for this session.", "service", "install");
            await KoratAsync(0, "Publisher runtime stopped.", "service", "uninstall");
        }
        finally { await RootFolderAsync($"$folder.SetSecurityDescriptor('{rights}', 0)"); }

        await AssertNothingWaitsForASignInAsync();
    }

    /// <summary>`schtasks /End` ends only a runtime that the task has started.</summary>
    [SkippableFact]
    public async Task Its_removal_also_ends_a_runtime_that_was_started_by_hand()
    {
        SkipWithoutThrowAwayMachine();
        await KoratAsync(0, "installed successfully", "service", "install");
        await RuntimeAsync();
        // The task starts its own again with the next full minute, so there has to be time until then.
        while (DateTime.Now.Second is < 3 or > 20) await Task.Delay(500);

        var byHand = StartByHand("service", "run");
        for (var waited = Stopwatch.StartNew(); await TaskStateAsync() != "Ready"; )
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "The task still runs.");
        Assert.Equal([byHand.Id], await RuntimesAsync());

        await KoratAsync(0, "Scheduled task 'KoratNode' removed.", "service", "uninstall");

        Assert.False(await TaskExistsAsync());
        Assert.True(byHand.HasExited, "The runtime is still running.");
        await AssertNothingWaitsForASignInAsync();
    }

    /// <summary>In two terminals. Afterwards the service is either there, with its runtime, or it is not.</summary>
    [SkippableFact]
    public async Task Installed_and_removed_at_the_same_time_nothing_is_left_halfway()
    {
        SkipWithoutThrowAwayMachine();
        var rights = await RefuseNewTasksAsync();
        try
        {
            // The removal at one moment of the installation after the other.
            for (var later = 0; later <= 1500; later += 100)
            {
                var installation = KoratAsync(0, "", "service", "install");
                await Task.Delay(later);
                await AssertAllOrNothingAsync(installation, KoratAsync(0, "", "service", "uninstall"));
            }
            await KoratAsync(0, "", "service", "uninstall");

            // And not by chance: while another command has its turn, neither begins.
            Task<string> install, uninstall;
            using (new FileStream(Path.Combine(Home, ".korat", "service.pid.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                (install, uninstall) = (KoratAsync(0, "", "service", "install"), KoratAsync(0, "", "service", "uninstall"));
                await Task.Delay(TimeSpan.FromSeconds(5));
                Assert.False(install.IsCompleted || uninstall.IsCompleted, "It did not wait for its turn.");
                Assert.Null(ScheduledTaskController.ReadRunKeyValue());
                Assert.Empty(await RuntimesAsync());
            }
            await AssertAllOrNothingAsync(install, uninstall);
        }
        finally { await RootFolderAsync($"$folder.SetSecurityDescriptor('{rights}', 0)"); }

        static async Task AssertAllOrNothingAsync(Task install, Task uninstall)
        {
            await Task.WhenAll(install, uninstall);
            Assert.Equal(ScheduledTaskController.ReadRunKeyValue() is null ? 0 : 1, (await RuntimesAsync()).Length);
        }
    }

    private async Task AssertNothingWaitsForASignInAsync()
    {
        Assert.Empty(await RuntimesAsync());
        await SignInAsync();
        await Task.Delay(TimeSpan.FromSeconds(15)); // a runtime that waits looks for a sign-in every 5 seconds
        Assert.Empty(_hub.Authorizations);
        Assert.Empty(await RuntimesAsync());
    }

    private Process StartByHand(params string[] arguments) => StartByHand(new ProcessStartInfo(Korat!, arguments));

    private Process StartByHand(ProcessStartInfo start)
    {
        start.CreateNoWindow = true;
        var process = Process.Start(start)!;
        _byHand.Add(process);
        return process;
    }

    /// <summary>Not from schtasks, which says it in the language of Windows.</summary>
    private static async Task<string> TaskStateAsync() => Checked(await RunAsync("powershell.exe", "-NoProfile", "-Command",
        $"(Get-ScheduledTask -TaskName {SchTasksCommand.TaskName}).State"), 0).Trim();

    /// <summary>As on a computer where an administrator does not allow it. Returns the earlier rights.</summary>
    private static async Task<string> RefuseNewTasksAsync()
    {
        using var user = WindowsIdentity.GetCurrent();
        var rights = await RootFolderAsync("$folder.GetSecurityDescriptor(4)");
        const string createsFiles = "0x2";
        await RootFolderAsync($"$folder.SetSecurityDescriptor('{rights.Insert(rights.IndexOf('('), $"(D;;{createsFiles};;;{user.User})")}', 0)");
        return rights;
    }

    private static async Task<string> RootFolderAsync(string command) => Checked(await RunAsync("powershell.exe", "-NoProfile", "-Command",
        "$ErrorActionPreference = 'Stop'; $scheduler = New-Object -ComObject Schedule.Service; $scheduler.Connect(); " +
        $"$folder = $scheduler.GetFolder('\\'); {command}"), 0).Trim();

    /// <summary>The ordinary user is not signed in to a desktop here, so Windows does not start the runtime.</summary>
    [SkippableFact]
    public async Task An_ordinary_user_can_install_it_and_is_told_when_an_administrator_did()
    {
        SkipWithoutThrowAwayMachine();
        Assert.DoesNotContain("falling back", await KoratAsync(0, "Scheduled task 'KoratNode' registered.", true, "service", "install"));
        // After a crash its process id may belong to Windows itself, and an ordinary user cannot look at that process.
        var home = (await RunAsync("cmd.exe", true, "/d", "/c", "echo %USERPROFILE%")).Output.Trim();
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".korat")).FullName, "service.pid"), "4 1");
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : True", true, "service", "status"));
        await KoratAsync(0, "Scheduled task 'KoratNode' removed.", true, "service", "uninstall");
        Assert.False(await TaskExistsAsync());

        var user = new NTAccount(Environment.MachineName, OrdinaryUser).Translate(typeof(SecurityIdentifier)).Value;
        var definition = Path.Combine(Path.GetTempPath(), "korat-check.xml");
        await File.WriteAllTextAsync(definition, SchTasksCommand.BuildDefinition(user, Korat!), Encoding.Unicode);
        await SchedulerAsync("/Create", "/XML", definition);
        foreach (var command in new[] { "uninstall", "reinstall" })
        {
            var run = await RunAsync(Korat!, true, "service", command);
            Checked(run, 1, "", "terminal opened as administrator");
            Assert.DoesNotContain("falling back", run.Output);
            Assert.True(await TaskExistsAsync());
        }
        Assert.DoesNotContain("false", (await StoredTaskAsync()).Descendants(Definition + "Enabled").Select(e => e.Value));
    }

    /// <summary>
    /// Recorded output, not a Russian Windows: the words come from Microsoft's language pack
    /// (ru-RU\schtasks.exe.mui), and a script says them in place of schtasks.
    /// </summary>
    [SkippableFact]
    public async Task Its_status_does_not_depend_on_the_language_of_Windows()
    {
        SkipWithoutThrowAwayMachine();
        await WithStandInAsync(async (scheduler, says) =>
        {
            var record = new ServiceProcessFile(Path.Combine(Path.GetDirectoryName(scheduler)!, "service.pid"));
            var service = new ScheduledTaskController(scheduler, record);

            await says("Папка: \\\r\nИмя задачи:    \\KoratNode\r\nСостояние:     Выполняется\r\n", 0);
            using var runtime = Process.GetCurrentProcess();
            record.TakeOver(runtime);
            Assert.True(await service.GetStatusAsync() is { IsInstalled: true, IsRunning: true });

            await says("Папка: \\\r\nИмя задачи:    \\KoratNode\r\nСостояние:     Готово\r\n", 0);
            File.Delete(Path.Combine(Path.GetDirectoryName(scheduler)!, "service.pid"));
            Assert.True(await service.GetStatusAsync() is { IsInstalled: true, IsRunning: false });

            await says("ОШИБКА: указанное имя задачи \"KoratNode\" не существует в системе.\r\n", NoSuchFile);
            Assert.True(await service.GetStatusAsync() is { IsInstalled: false, IsRunning: false });
        });
    }

    // What `schtasks /Query /HRESULT` answered on windows-2025 when there was no task: to an administrator and
    // to an ordinary user. The third stands for every other answer. It says that the Task Scheduler does not run.
    private const int NoSuchFile = unchecked((int)0x80070002);
    private const int NoSuchPath = unchecked((int)0x80070003);
    private const int NoAnswer = unchecked((int)0x800706BA);

    /// <summary>Said by a script in place of schtasks: the Task Scheduler of Windows cannot be switched off.</summary>
    [SkippableTheory]
    [InlineData(NoSuchFile, false)] // as after a removal that could not stop the runtime
    [InlineData(NoSuchFile, true)]
    [InlineData(NoSuchPath, true)]
    [InlineData(NoAnswer, true)]
    [InlineData(NoAnswer, false)]
    public async Task Its_removal_succeeds_only_when_there_is_no_task(int answer, bool fallback)
    {
        SkipWithoutThrowAwayMachine();
        await WithStandInAsync(async (scheduler, says) =>
        {
            await says("", answer);
            var directory = Path.GetDirectoryName(scheduler)!;
            var record = new ServiceProcessFile(Path.Combine(directory, "service.pid"));
            var service = new ScheduledTaskController(scheduler, record);
            using var runtime = Process.Start(new ProcessStartInfo(Child, "ignore-stdin") { CreateNoWindow = true })!;
            record.TakeOver(runtime);
            if (fallback)
                using (var run = Registry.CurrentUser.CreateSubKey(RunKeyCommand.KeyPath))
                    run.SetValue(RunKeyCommand.ValueName, "made up");

            if (answer == NoAnswer)
                Assert.Contains("0x800706BA", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.UninstallAsync())).Message);
            else
                await service.UninstallAsync();

            // The runtime and the registry fallback are gone in any case.
            Assert.Null(ScheduledTaskController.ReadRunKeyValue());
            Assert.True(runtime.HasExited);
            Assert.Equal(["/Query"], await File.ReadAllLinesAsync(Path.Combine(directory, "commands")));
            if (answer == NoAnswer)
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetStatusAsync());
            else
                Assert.False((await service.GetStatusAsync()).IsInstalled);
        });
    }

    /// <summary>In any other order the task could start one more runtime, which nothing would stop.</summary>
    [SkippableFact]
    public async Task Its_task_is_switched_off_before_its_runtime_is_ended()
    {
        SkipWithoutThrowAwayMachine();
        await WithStandInAsync(async (scheduler, says) =>
        {
            await says("", 0);
            var directory = Path.GetDirectoryName(scheduler)!;
            await new ScheduledTaskController(scheduler, new ServiceProcessFile(Path.Combine(directory, "service.pid"))).UninstallAsync();
            Assert.Equal(["/Query", "/Change", "/End", "/Delete"], await File.ReadAllLinesAsync(Path.Combine(directory, "commands")));
        });
    }

    /// <summary>A script in place of schtasks, which notes each command and gives the answer it was told.</summary>
    private static async Task WithStandInAsync(Func<string, Func<string, int, Task>, Task> check)
    {
        var directory = Directory.CreateTempSubdirectory("korat-scheduler-");
        try
        {
            var script = Path.Combine(directory.FullName, "schtasks.cmd");
            await check(script, async (text, exitCode) =>
            {
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "answer"), text);
                await File.WriteAllTextAsync(script,
                    $"@>>\"%~dp0commands\" echo(%~1\r\n@type \"%~dp0answer\"\r\n@exit /b {exitCode}\r\n");
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    private static readonly XNamespace Definition = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static string OrdinaryUser => Environment.GetEnvironmentVariable("KORAT_TEST_ORDINARY_USER")!;

    private static void SkipWithoutThrowAwayMachine() =>
        Skip.If(Korat is null, "needs a machine that is thrown away, see tests/service/check_windows_service.ps1");

    private static void SkipWithoutEarlierVersion() =>
        Skip.If(Korat is null || !MadeUpRelease.HasEarlier, "needs an earlier korat, see tests/service/check_windows_service.ps1");

    /// <summary>What Windows has stored. A real battery and three days are not available to a test.</summary>
    private static async Task AssertSettingsAsync()
    {
        var settings = (await StoredTaskAsync()).Descendants(Definition + "Settings").Single();
        string? Setting(string name) => settings.Element(Definition + name)?.Value;
        Assert.Equal("false", Setting("DisallowStartIfOnBatteries"));
        Assert.Equal("false", Setting("StopIfGoingOnBatteries"));
        Assert.Equal("PT0S", Setting("ExecutionTimeLimit"));
        Assert.Equal("IgnoreNew", Setting("MultipleInstancesPolicy"));
    }

    private static async Task<XDocument> StoredTaskAsync() => XDocument.Parse(await SchedulerAsync("/Query", "/XML"));

    /// <summary>Windows shows a console program through its console, and there is none.</summary>
    private static async Task AssertNoWindowAsync(Process service)
    {
        const int invalidHandle = 6;
        Checked(await ConsoleAsync(service), invalidHandle);
    }

    private static Task<KoratRun> ConsoleAsync(Process process) => RunAsync(Child, "read-console", $"{process.Id}");

    private static async Task<string> LogSaysAsync(string text)
    {
        for (var (waited, log) = (Stopwatch.StartNew(), ""); ; await Task.Delay(100))
        {
            if (File.Exists(Log))
            {
                using var reader = new StreamReader(new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                log = await reader.ReadToEndAsync();
            }
            if (log.Contains(text)) return log;
            Assert.True(waited.Elapsed < FakeHub.Deadline, $"'{text}' never appeared.\n{log}");
        }
    }

    private async Task SignInAsync(string script = "", params LocalMcpServer[] more)
    {
        var tools = Directory.CreateDirectory(Path.Combine(Home, "my tools")).FullName;
        var server = Path.Combine(tools, "practice-mcp.cmd");
        await File.WriteAllTextAsync(server, script.Length > 0 ? script : $"@\"{Child}\" ignore-stdin\r\n");
        await _hub.SignInAsync(Path.Combine(Home, ".korat"), new LocalIdentityStore(),
            [new LocalMcpServer { DisplayName = "practice", LaunchCommand = server }, .. more]);
    }

    /// <summary>Waits until the service runs and has connected, and starts its MCP server.</summary>
    private async Task<(Process Service, Process Server)> ServeAsync()
    {
        var runtime = await RuntimeAsync();
        _connection = await _hub.NextConnectionAsync();
        await _connection.NextAsync(SyncMcpServers);
        return (Process.GetProcessById(runtime), await StartServerAsync("a"));
    }

    private async Task<Process> StartServerAsync(string session)
    {
        await _connection.SendFrameAsync(session, "practice", "hello\n");
        var ready = await _connection.ReadUntilAsync(session, "\n");
        return Process.GetProcessById(int.Parse(ready.Split(' ', '\r', '\n')[1], CultureInfo.InvariantCulture));
    }

    private static Task AssertGoneAsync((Process Service, Process Server) processes) =>
        AssertGoneAsync(processes.Service, processes.Server);

    private static async Task AssertGoneAsync(params Process[] processes)
    {
        // By itself the server would end 30 seconds after its start.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var process in processes)
        {
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { Assert.Fail($"{process.ProcessName} is still running."); }
        }
    }

    private static async Task<int> RuntimeAsync()
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < NextMinute + TimeSpan.FromSeconds(10); await Task.Delay(500))
            if (await RuntimesAsync() is [var runtime]) return runtime;
        throw new TimeoutException("The service did not start.");
    }

    /// <summary>Every publisher runtime of this machine, from Windows and not from korat's own record.</summary>
    private static async Task<int[]> RuntimesAsync() => [.. Checked(await RunAsync("powershell.exe", "-NoProfile", "-Command",
            "Get-CimInstance Win32_Process -Filter \"Name='korat.exe'\" | Where-Object CommandLine -Like '*service run*' | ForEach-Object ProcessId"), 0)
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(id => int.Parse(id, CultureInfo.InvariantCulture))];

    private static async Task<bool> TaskExistsAsync() =>
        (await RunAsync("schtasks.exe", "/Query", "/TN", SchTasksCommand.TaskName)).ExitCode == 0;

    private static async Task<string> SchedulerAsync(string command, params string[] arguments) =>
        Checked(await RunAsync("schtasks.exe", [command, "/TN", SchTasksCommand.TaskName, .. arguments]), 0);

    private static Task<string> KoratAsync(int exitCode, string says, params string[] arguments) =>
        KoratAsync(exitCode, says, false, arguments);

    private static async Task<string> KoratAsync(int exitCode, string says, bool ordinary, params string[] arguments) =>
        Checked(await RunAsync(Korat!, ordinary, arguments), exitCode, says);

    private static string Checked(KoratRun run, int exitCode, string says = "", string complains = "")
    {
        Assert.True(run.ExitCode == exitCode && run.Output.Contains(says, StringComparison.Ordinal) &&
            run.Error.Contains(complains, StringComparison.Ordinal), run.ToString());
        return run.Output;
    }

    private static Task<KoratRun> RunAsync(string program, params string[] arguments) => RunAsync(program, false, arguments);

    private static async Task<KoratRun> RunAsync(string program, bool ordinary, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        if (ordinary)
        {
            start.UserName = OrdinaryUser;
            start.Domain = Environment.MachineName;
            start.PasswordInClearText = Environment.GetEnvironmentVariable("KORAT_TEST_ORDINARY_PASSWORD");
            start.LoadUserProfile = true;
            start.WorkingDirectory = Path.GetDirectoryName(program);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        // Also bounds the output: a runtime that holds it open would block every script that reads it.
        await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));
        return new KoratRun(process.ExitCode, await output, await error);
    }
}
