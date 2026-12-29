using System.Diagnostics;
using System.Globalization;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Config;
using Korat.Cli.Service;
using static Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// The whole life of the installed service with the real systemd and the program as it is released.
/// It installs a service for the user who runs it, so it needs a user of its own on a machine that is
/// thrown away. <c>tests/service/check_linux_service.sh</c> prepares both and sets the variables.
/// </summary>
public sealed class LinuxServiceTests : IAsyncLifetime
{
    private static readonly string? Korat = Environment.GetEnvironmentVariable("KORAT_TEST_SERVICE_PROGRAM");
    private static readonly string? NewSession = Environment.GetEnvironmentVariable("KORAT_TEST_NEW_SESSION");
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private FakeHub _hub = null!;
    private HubConnection _connection = null!;

    public async Task InitializeAsync()
    {
        if (Korat is null) return;
        Assert.False(File.Exists(SystemdController.UnitPath), "This user has a korat service. The test would replace it.");
        OwnFiles.AssertNone();
        await MadeUpRelease.InstallOldAsync(Korat);
        await KoratAsync(0, $"korat {MadeUpRelease.OldVersion}+", "version");
        _hub = await FakeHub.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (Korat is null || _hub is null) return;
        // With systemd's own means: the test may have failed because korat's do not work.
        await RunAsync("systemctl", "--user", "disable", "--now", SystemdController.UnitName);
        await RunAsync("systemctl", "--user", "reset-failed", SystemdController.UnitName);
        File.Delete(SystemdController.UnitPath);
        await RunAsync("systemctl", "--user", "daemon-reload");
        OwnFiles.Delete();
        await _hub.DisposeAsync();
    }

    [SkippableFact]
    public async Task It_runs_from_the_installation_to_the_removal()
    {
        SkipWithoutPracticeUser();
        await SignInAsync("""echo "READY $$"; exec sleep 300""");

        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsync();
        Assert.Contains("Running   : True", await KoratAsync(0, "Installed : True", "service", "status"));

        // A crash: systemd starts it again, and the MCP server of the dead process does not stay behind.
        await RunAsync("kill", "-KILL", first.Service.ToString(CultureInfo.InvariantCulture));
        var second = await ServeAsync();
        await AssertGoneAsync(first);

        // A new session of the user, as after a restart of the computer: it starts by itself.
        var restart = await RunAsync("sh", "-c", NewSession!);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        var third = await ServeAsync();
        await AssertGoneAsync(second);

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        var fourth = await ServeAsync();
        await AssertGoneAsync(third);

        await AssertUpNamesTheServiceAsync();
        Assert.Equal(fourth.Service, await MainProcessAsync());

        await KoratAsync(0, "uninstalled", "service", "uninstall");
        await AssertGoneAsync(fourth);
        Assert.False(File.Exists(SystemdController.UnitPath));
        Assert.Equal("not-found", (await RunAsync("systemctl", "--user", "is-enabled", SystemdController.UnitName)).Output.Trim());
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : False", "service", "status"));
        restart = await RunAsync("sh", "-c", NewSession!);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Equal("inactive", (await RunAsync("systemctl", "--user", "is-active", SystemdController.UnitName)).Output.Trim());
    }

    [SkippableTheory]
    [InlineData("install.sh")]
    [InlineData("korat upgrade")]
    public async Task Its_update_ends_no_session_and_names_the_reinstallation(string way)
    {
        SkipWithoutPracticeUser();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await SignInAsync("""echo "READY $$"; while read -r line; do echo "heard $line"; done""");
        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsync();
        Assert.Equal(MadeUpRelease.OldVersion, _connection.Hello.CliVersion);

        var update = await release.UpdateAsync(way);

        MadeUpRelease.AssertNamesReinstallation(update);
        await KoratAsync(0, $"korat {MadeUpRelease.NewVersion}+", "version");
        await _connection.SendFrameAsync("a", "practice", "after the update\n");
        await _connection.ReadUntilAsync("a", "heard after the update");
        var another = await StartServerAsync("b");
        Assert.True(IsRunning(first.Server) && IsRunning(another));
        Assert.Equal(first.Service, await MainProcessAsync());

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        await AssertGoneAsync(first.Service, first.Server, another);
        await ServeAsync();
        Assert.Equal(MadeUpRelease.NewVersion, _connection.Hello.CliVersion);
    }

    [SkippableTheory]
    [InlineData("install.sh")]
    [InlineData("korat upgrade")]
    public async Task Its_update_names_the_reinstallation_when_it_does_not_run(string way)
    {
        SkipWithoutPracticeUser();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await SignInAsync("exec sleep 300");
        await KoratAsync(0, "installed successfully", "service", "install");
        await RunAsync("systemctl", "--user", "stop", SystemdController.UnitName);

        var update = await release.UpdateAsync(way);

        MadeUpRelease.AssertNamesReinstallation(update);
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : True", "service", "status"));
    }

    /// <summary>
    /// The earlier version is an older commit. With <c>korat upgrade</c> it updates itself. The restart is the one
    /// of everything that the user runs, as with the computer.
    /// </summary>
    [SkippableTheory]
    [InlineData("install.sh")]
    [InlineData("korat upgrade")]
    public async Task From_an_earlier_version_it_goes_on_and_starts_again_as_the_current_one(string way)
    {
        SkipWithoutEarlierVersion();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await release.InstallEarlierAsync();
        await AssertChangeAsync(release, way, MadeUpRelease.EarlierVersion, MadeUpRelease.NewVersion);
    }

    /// <summary>Both versions have the same unit, so that the service does not need its reinstallation here.</summary>
    [SkippableFact]
    public async Task Back_at_an_earlier_version_it_goes_on_and_starts_again_as_that_one()
    {
        SkipWithoutEarlierVersion();
        await using var release = await MadeUpRelease.StartAsync(Korat!, []);
        await release.InstallNewAsync();
        await AssertChangeAsync(release, "install.sh", MadeUpRelease.NewVersion, MadeUpRelease.EarlierVersion);
    }

    private async Task AssertChangeAsync(MadeUpRelease release, string way, string from, string to)
    {
        await WriteServerAsync("""echo "READY $$"; while read -r line; do echo "heard $line"; done""");
        await OwnFiles.WriteAsync(_hub, (says, arguments) => KoratAsync(0, says, arguments), "practice-mcp");
        await KoratAsync(0, "installed successfully", "service", "install");
        var first = await ServeAsync();
        await OwnFiles.AssertServesAsync(_connection, _hub, from);
        var files = await OwnFiles.ReadAsync();

        MadeUpRelease.AssertNamesReinstallation(await release.UpdateAsync(way, way == "korat upgrade" ? null : to));
        await KoratAsync(0, $"korat {to}+", "version");
        await _connection.SendFrameAsync("a", "practice", "after the update\n");
        await _connection.ReadUntilAsync("a", "heard after the update");
        var another = await StartServerAsync("b");
        Assert.True(IsRunning(first.Server) && IsRunning(another));
        Assert.Equal(first.Service, await MainProcessAsync());

        var restart = await RunAsync("sh", "-c", NewSession!);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        var second = await ServeAsync();
        await AssertGoneAsync(first.Service, first.Server, another);
        await OwnFiles.AssertServesAsync(_connection, _hub, to);

        await KoratAsync(0, "reinstalled successfully", "service", "reinstall");
        var third = await ServeAsync();
        await AssertGoneAsync(second);
        await OwnFiles.AssertServesAsync(_connection, _hub, to);
        Assert.Equal(files, await OwnFiles.ReadAsync());

        await KoratAsync(0, "uninstalled", "service", "uninstall");
        await AssertGoneAsync(third);
        Assert.False(File.Exists(SystemdController.UnitPath));
        Assert.Equal("not-found", (await RunAsync("systemctl", "--user", "is-enabled", SystemdController.UnitName)).Output.Trim());
        Assert.Contains("Running   : False", await KoratAsync(0, "Installed : False", "service", "status"));
    }

    [SkippableTheory]
    [InlineData("reinstall")]
    [InlineData("uninstall")]
    public async Task One_of_its_MCP_servers_cannot_remove_it(string command)
    {
        SkipWithoutPracticeUser();
        await SignInAsync($"""echo "READY $$"; '{Korat}' service {command} 2>&1; echo "ended with $?"; exec sleep 300""");
        await KoratAsync(0, "installed successfully", "service", "install");
        var unit = await File.ReadAllTextAsync(SystemdController.UnitPath);
        var connection = await _hub.NextConnectionAsync();
        await connection.NextAsync(SyncMcpServers);
        var service = await MainProcessAsync();

        await connection.SendFrameAsync("a", "practice", "hello\n");
        var answer = await connection.ReadUntilAsync("a", "ended with ");
        if (!answer.EndsWith('\n')) answer += await connection.ReadUntilAsync("a", "\n");

        Assert.Contains("Nothing was changed. Run the command in a terminal of its own.", answer);
        Assert.Contains("ended with 1", answer);
        Assert.Equal(service, await MainProcessAsync());
        Assert.True(connection.IsOpen);
        Assert.Equal(unit, await File.ReadAllTextAsync(SystemdController.UnitPath));
        Assert.Equal("enabled", (await RunAsync("systemctl", "--user", "is-enabled", SystemdController.UnitName)).Output.Trim());
    }

    /// <summary><c>korat up</c> starts beside the service and says that it takes its place.</summary>
    private async Task AssertUpNamesTheServiceAsync()
    {
        using var up = Process.Start(new ProcessStartInfo(Korat!, "up") { RedirectStandardError = true })!;
        try
        {
            var said = "";
            while (!said.Contains("The korat service is running", StringComparison.Ordinal))
                said += await up.StandardError.ReadLineAsync().WaitAsync(Patience) ?? throw new InvalidOperationException($"It ended: {said}");
            await _hub.NextConnectionAsync();
            Assert.False(up.HasExited);
        }
        finally
        {
            up.Kill(entireProcessTree: true);
            await up.WaitForExitAsync().WaitAsync(Patience);
        }
    }

    private static void SkipWithoutPracticeUser() =>
        Skip.If(Korat is null, "needs a user of its own, see tests/service/check_linux_service.sh");

    private static void SkipWithoutEarlierVersion() =>
        Skip.If(Korat is null || !MadeUpRelease.HasEarlier, "needs an earlier korat, see tests/service/check_linux_service.sh");

    private async Task SignInAsync(string script)
    {
        await WriteServerAsync(script);
        await _hub.SignInAsync(Path.Combine(Home, ".korat"), new LocalIdentityStore(),
            new LocalMcpServer { DisplayName = "practice", LaunchCommand = "practice-mcp" });
    }

    /// <summary>The server lies in a directory with a space, late in <c>PATH</c>, where only its name leads to it.</summary>
    private static async Task WriteServerAsync(string script)
    {
        var tools = Directory.CreateDirectory(Path.Combine(Home, "my tools")).FullName;
        var server = Path.Combine(tools, "practice-mcp");
        await File.WriteAllTextAsync(server, $"#!/bin/sh\n{script}\n");
        File.SetUnixFileMode(server, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Waits until the service has connected, and starts its MCP server.</summary>
    private async Task<(int Service, int Server)> ServeAsync()
    {
        _connection = await _hub.NextConnectionAsync();
        await _connection.NextAsync(SyncMcpServers);
        var server = await StartServerAsync("a");
        var service = await MainProcessAsync();
        Assert.True(IsRunning(service) && IsRunning(server));
        return (service, server);
    }

    private async Task<int> StartServerAsync(string session)
    {
        await _connection.SendFrameAsync(session, "practice", "hello\n");
        var ready = await _connection.ReadUntilAsync(session, "\n");
        return int.Parse(ready.Split(' ', '\r', '\n')[1], CultureInfo.InvariantCulture);
    }

    private static async Task<int> MainProcessAsync() => int.Parse((await RunAsync("systemctl", "--user", "show",
        "--property=MainPID", "--value", SystemdController.UnitName)).Output, CultureInfo.InvariantCulture);

    private static Task AssertGoneAsync((int Service, int Server) processes) =>
        AssertGoneAsync(processes.Service, processes.Server);

    /// <param name="processes">The service and its MCP servers.</param>
    private static async Task AssertGoneAsync(params int[] processes)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < Patience; await Task.Delay(100))
            if (!processes.Any(IsRunning)) return;
        Assert.Fail($"Still running of {string.Join(", ", processes)}: {string.Join(", ", processes.Where(IsRunning))}.");
    }

    private static bool IsRunning(int process) => Directory.Exists($"/proc/{process}");

    private static async Task<string> KoratAsync(int exitCode, string says, params string[] arguments)
    {
        var run = await RunAsync(Korat!, arguments);
        Assert.True(run.ExitCode == exitCode && run.Output.Contains(says, StringComparison.Ordinal), run.ToString());
        return run.Output;
    }

    private static async Task<KoratRun> RunAsync(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PATH"] = $"{Environment.GetEnvironmentVariable("PATH")}:{Path.Combine(Home, "my tools")}";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return new KoratRun(process.ExitCode, await output, await error);
    }
}
