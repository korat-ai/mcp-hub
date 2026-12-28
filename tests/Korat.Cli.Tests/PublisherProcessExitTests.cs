using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Korat.Cli.Mcp;

namespace Korat.Cli.Tests;

public class PublisherProcessExitTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(300);
    internal static string ChildPath => Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "PublisherTestChild.exe" : "PublisherTestChild");

    [Fact]
    public async Task Dispose_closes_stdin_and_waits_for_a_normal_exit()
    {
        await using var child = await StartAsync("eof");

        await child.Server.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        Assert.True(child.Process.HasExited, "Dispose completed before the child exited.");
        Assert.True(File.Exists(child.EofMarker), "The child never received EOF on stdin.");
    }

    [Fact]
    public async Task Shutdown_waits_for_grace_then_forces_and_observes_exit()
    {
        await using var child = await StartAsync("ignore-stdin");

        var timer = Stopwatch.StartNew();
        await child.Server.ShutdownAsync(ShutdownGrace).WaitAsync(TestTimeout);

        Assert.True(child.Process.HasExited, "Shutdown completed before the child exited.");
        Assert.True(timer.Elapsed >= ShutdownGrace / 2, "Shutdown killed the child before giving it time to exit.");
    }

    /// <summary>
    /// The direct child may only be the shell in between. Its end does not show that the server behind
    /// it has ended too, and on Windows korat then has to keep the job that ends the rest.
    /// </summary>
    [Theory]
    [InlineData(true)] // the shell ended, the server behind it did not
    [InlineData(false)] // nothing ended, and korat then ends the shell alone
    public async Task An_end_of_only_the_direct_child_is_not_a_confirmed_end(bool childEnded)
    {
        await using var child = await StartAsync("ignore-stdin");
        var refused = new AggregateException(new Win32Exception("Access is denied."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpServerProcess.ForceExitAsync(child.Process, KillTree, wholeTree: true).WaitAsync(TestTimeout));

        Assert.Same(refused, error.InnerException);
        Assert.True(child.Process.HasExited);

        void KillTree()
        {
            if (childEnded)
            {
                child.Process.Kill();
                child.Process.WaitForExit(TestTimeout);
            }
            throw refused;
        }
    }

    [Theory]
    [InlineData(true, false)] // everything ended
    [InlineData(false, true)] // no shell in between, as on Linux
    public async Task The_end_of_the_direct_child_is_enough_without_a_failure_or_a_shell(bool wholeTree, bool fails)
    {
        await using var child = await StartAsync("ignore-stdin");

        await McpServerProcess.ForceExitAsync(child.Process, () =>
        {
            child.Process.Kill(entireProcessTree: true);
            if (fails) throw new AggregateException(new Win32Exception("Access is denied."));
        }, wholeTree).WaitAsync(TestTimeout);

        Assert.True(child.Process.HasExited);
    }

    [Fact]
    public async Task An_invalid_grace_cannot_poison_disposal_or_allow_an_unbounded_wait()
    {
        await using var child = await StartAsync("eof");
        foreach (var invalid in new[] { Timeout.InfiniteTimeSpan, TimeSpan.MaxValue })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => child.Server.ShutdownAsync(invalid).WaitAsync(TestTimeout));
            Assert.False(child.Process.HasExited);
        }
        await AssertExitAfterDisposeAsync(child);
        Assert.True(File.Exists(child.EofMarker));
    }

    [Fact]
    public async Task Shutdown_and_dispose_share_one_exit_and_reject_new_input()
    {
        await using var child = await StartAsync("ignore-stdin");
        var shutdown = child.Server.ShutdownAsync(ShutdownGrace);
        var disposal = child.Server.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => child.Server.WriteStdinAsync(new byte[] { 1 }, CancellationToken.None));
        await Task.WhenAll(shutdown, disposal).WaitAsync(TestTimeout);
        Assert.True(child.Process.HasExited);
    }

    [Fact]
    public async Task Concurrent_and_repeated_dispose_calls_observe_the_exit()
    {
        await using var child = await StartAsync("ignore-stdin");

        var first = AssertExitAfterDisposeAsync(child);
        var second = AssertExitAfterDisposeAsync(child);
        await Task.WhenAll(first, second);
        await AssertExitAfterDisposeAsync(child);
    }

    [Fact]
    public async Task Dispose_does_not_wait_on_a_write_to_full_stdin()
    {
        await using var child = await StartAsync("ignore-stdin");

        // The child never reads. This is larger than the anonymous pipe buffer on supported hosts.
        var startWrite = Task.Factory.StartNew(
            () => child.Server.WriteStdinAsync(new byte[8 * 1024 * 1024], CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        var write = await startWrite.WaitAsync(TestTimeout);
        Assert.False(write.IsCompleted, "Expected a pending pipe write before disposal.");

        await Task.Run(() => AssertExitAfterDisposeAsync(child)).WaitAsync(TestTimeout);
        var error = await Record.ExceptionAsync(() => write.WaitAsync(TestTimeout));
        Assert.True(error is IOException or OperationCanceledException or ObjectDisposedException,
            $"Expected disposal to end the blocked write, got {error?.ToString() ?? "success"}.");
    }

    [Fact]
    public async Task Another_instance_can_start_during_shutdown_and_stay_running()
    {
        await using var first = await StartAsync("ignore-stdin");
        var firstDispose = AssertExitAfterDisposeAsync(first);

        await using var second = await StartAsync("eof");
        Assert.NotEqual(first.Process.Id, second.Process.Id);
        await firstDispose;
        Assert.False(second.Process.HasExited, "Closing the first instance stopped the second child.");
        await AssertExitAfterDisposeAsync(second);
        Assert.True(File.Exists(second.EofMarker), "The second child never received EOF on stdin.");
    }

    private static async Task AssertExitAfterDisposeAsync(TestChild child)
    {
        await child.Server.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        Assert.True(child.Process.HasExited, "Dispose completed before the child exited.");
    }

    private static async Task<TestChild> StartAsync(string mode)
    {
        var markerDirectory = mode == "eof" ? Directory.CreateTempSubdirectory("publisher-child-") : null;
        var arguments = markerDirectory is null ? mode : $"{mode} \"{markerDirectory.Name}\"";
        McpServerProcess? server = null;
        try
        {
            server = new McpServerProcess(ChildPath, arguments);
            using var timeout = new CancellationTokenSource(TestTimeout);
            var ready = new StringBuilder();
            await foreach (var chunk in server.StdoutChunks.ReadAllAsync(timeout.Token))
            {
                ready.Append(Encoding.ASCII.GetString(chunk));
                if (ready[^1] == '\n')
                    break;
            }

            const string prefix = "READY ";
            var line = ready.ToString();
            Assert.StartsWith(prefix, line);
            Assert.True(int.TryParse(line.AsSpan(prefix.Length).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var pid), $"Invalid child PID in {line.Trim()}.");

            var process = Process.GetProcessById(pid);
            try
            {
                Assert.False(process.HasExited, "The fixture exited before shutdown began.");
                // Keep the Windows process handle open so the test observes this exact child after disposal.
                if (OperatingSystem.IsWindows())
                    _ = process.SafeHandle;
                return new TestChild(server, process, markerDirectory);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        catch
        {
            try
            {
                if (server is not null)
                    await Task.Run(async () => await server.DisposeAsync()).WaitAsync(TestTimeout);
            }
            finally
            {
                markerDirectory?.Delete(recursive: true);
            }
            throw;
        }
    }

    private sealed record TestChild(McpServerProcess Server, Process Process, DirectoryInfo? MarkerDirectory)
        : IAsyncDisposable
    {
        public string? EofMarker => MarkerDirectory is null ? null : Path.Combine(MarkerDirectory.FullName, "eof");

        public async ValueTask DisposeAsync()
        {
            try
            {
                using (Process)
                {
                    // Cleanup also runs when the exit assertion fails. Do it after the assertion.
                    try
                    {
                        if (!Process.HasExited)
                            Process.Kill();
                    }
                    catch (InvalidOperationException) when (Process.HasExited) { }
                    await Task.Run(async () => await Server.DisposeAsync()).WaitAsync(TestTimeout);
                }
            }
            finally
            {
                MarkerDirectory?.Delete(recursive: true);
            }
        }
    }
}
