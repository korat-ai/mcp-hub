using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Korat.Cli.Mcp;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

/// <summary>
/// The forced end of a server on Windows that a launcher such as npx or uvx has started. The launcher
/// here runs two servers, each behind a shell that ends together with the launcher.
/// </summary>
public sealed class WindowsProcessTreeTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    [SkippableFact]
    public async Task Everything_behind_the_launcher_ends_and_another_session_goes_on()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks how Windows ends processes");
        await using var session = await StartAsync();
        await using var another = await StartAsync();

        await session.Launcher.ShutdownAsync(Grace).WaitAsync(FakeHub.Deadline);

        Assert.All(session.Servers, server => Assert.True(HasEnded(server)));
        Assert.All(another.Servers, server => Assert.False(HasEnded(server)));
    }

    /// <summary>One of the servers cannot end, because a debugger holds it.</summary>
    [SkippableFact]
    public async Task A_server_that_does_not_end_is_reported_although_its_launcher_has_ended()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks how Windows ends processes");
        await using var session = await StartAsync();
        var (held, other) = (session.Servers[0], session.Servers[1]);
        using var debugger = Process.Start(new ProcessStartInfo(PublisherProcessExitTests.ChildPath, ["hold-exit", $"{held.Id}"])
        {
            RedirectStandardOutput = true,
        })!;
        try
        {
            Assert.Equal("READY", await debugger.StandardOutput.ReadLineAsync().WaitAsync(FakeHub.Deadline));

            // Any other kind of error would mean that the launcher itself still runs.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.Launcher.ShutdownAsync(Grace).WaitAsync(FakeHub.Deadline));

            Assert.False(HasEnded(held));
            Assert.True(HasEnded(other));
        }
        finally { debugger.Kill(); }
    }

    /// <summary>
    /// The shell of one server ends by itself right after korat has looked for everything that runs,
    /// and before korat can hold it.
    /// </summary>
    [SkippableTheory, SupportedOSPlatform("windows")]
    [InlineData(true)] // korat has seen the server behind it, so it ends the server as well
    [InlineData(false)] // the shell started the server only after the look: korat cannot be sure, and says so
    public async Task A_shell_that_ends_during_the_stop_hides_no_server(bool seen)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "checks how Windows ends processes");
        await using var session = await StartAsync();
        await using var another = await StartAsync();
        var (server, neighbour) = (session.Servers[0], session.Servers[1]);
        var before = WindowsProcessTree.Running();
        var shell = before.Single(process => process.Id == server.Id).Starter;
        using var launcher = Process.GetProcessById(before.Single(process => process.Id == shell).Starter);
        Assert.Equal("PublisherTestChild", launcher.ProcessName);
        var looks = 0;

        var error = Record.Exception(() => WindowsProcessTree.End(launcher, TimeSpan.FromSeconds(5), () =>
        {
            var running = WindowsProcessTree.Running();
            if (looks++ > 0) return running;
            EndAndForget(shell);
            return seen ? running : running.FindAll(process => process.Id != server.Id);
        }));

        if (seen) Assert.Null(error);
        else Assert.IsType<AggregateException>(error);
        Assert.Equal(seen, HasEnded(server));
        Assert.True(HasEnded(neighbour));
        Assert.True(HasEnded(launcher));
        Assert.All(another.Servers, other => Assert.False(HasEnded(other)));
    }

    /// <summary>Returns when Windows does not know the process any more.</summary>
    private static void EndAndForget(int id)
    {
        using (var process = Process.GetProcessById(id))
        {
            process.Kill();
            process.WaitForExit();
        }
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(5); Thread.Sleep(10))
        {
            try { Process.GetProcessById(id).Dispose(); }
            catch (ArgumentException) { return; }
        }
        Assert.Fail("The shell is still there.");
    }

    /// <summary>HasExited says yes as soon as the end has begun, also for a process that is held there.</summary>
    private static bool HasEnded(Process process) => process.WaitForExit(0);

    private static async Task<Session> StartAsync()
    {
        var launcher = new McpServerProcess(PublisherProcessExitTests.ChildPath, "launch 2");
        var session = new Session(launcher, []);
        try
        {
            using var timeout = new CancellationTokenSource(FakeHub.Deadline);
            var said = string.Empty;
            while (said.Count(c => c == '\n') < 2)
                said += Encoding.ASCII.GetString(await launcher.StdoutChunks.ReadAsync(timeout.Token));
            foreach (var line in said.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var server = Process.GetProcessById(int.Parse(line.Split(' ')[1], CultureInfo.InvariantCulture));
                session.Servers.Add(server);
                _ = server.SafeHandle; // so that the test keeps looking at exactly this process
            }
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private sealed record Session(McpServerProcess Launcher, List<Process> Servers) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var server in Servers)
            {
                server.Kill();
                server.Dispose();
            }
            try { await Launcher.ShutdownAsync(TimeSpan.Zero); }
            catch (InvalidOperationException) { } // the test has seen it already
        }
    }
}
