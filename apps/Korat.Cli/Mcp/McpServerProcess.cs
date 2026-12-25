using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace Korat.Cli.Mcp;

internal interface IMcpServerProcess : IAsyncDisposable
{
    ChannelReader<byte[]> StdoutChunks { get; }
    Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);

    Task WriteCheckedAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct, Action beforeWrite)
    {
        beforeWrite();
        return WriteStdinAsync(bytes, ct);
    }
}

/// <summary>
/// One MCP-server subprocess plus two byte-pumps:
///   stdin  ← <see cref="WriteStdinAsync"/> (frames arriving from the agent)
///   stdout → <see cref="ReadStdoutAsync"/> (bytes to be wrapped in outbound frames)
///
/// Lifetime is tied to a single relay session. <see cref="ShutdownAsync"/> closes stdin
/// to signal end-of-input, waits briefly, then kills the process if it has not exited.
/// </summary>
internal sealed class McpServerProcess : IMcpServerProcess
{
    private static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ForcedExitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PipeCleanupTimeout = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly Channel<byte[]> _stdoutChannel =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly Task _stdoutPumpTask;
    private readonly Task _stderrPumpTask;
    private readonly object _shutdownGate = new();
    private Task? _shutdownTask;

    /// <summary>
    /// Spawns the process. The constructor returns once the OS has forked and the
    /// stdin/stdout pipes are open — there is no readiness handshake (we don't speak
    /// MCP framing yet).
    /// </summary>
    public McpServerProcess(string launchCommand, string launchArguments, Action? beforeStart = null)
    {
        if (string.IsNullOrWhiteSpace(launchCommand))
            throw new ArgumentException("launchCommand must not be empty.", nameof(launchCommand));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        ProcessStartInfo psi;

        if (OperatingSystem.IsWindows())
        {
            // On Windows, CreateProcess (UseShellExecute=false) can only launch real PE
            // executables (.exe). Common MCP launchers like 'npx' and 'npm' are installed
            // as .cmd shims on Windows (npx.cmd, npm.cmd) which CreateProcess cannot run
            // directly. Wrap them via cmd.exe /c to let the command processor resolve the
            // shim and handle quoting — while keeping UseShellExecute=false so stdin/stdout
            // redirection (required by the bridge) still works.
            //
            // Only wrap when the command looks like a bare name (no path separator, no .exe
            // extension). Absolute paths to .exe files are launched directly.
            bool needsCmdWrapper = NeedsWindowsCmdWrapper(launchCommand);

            string fileName;
            string arguments;
            if (needsCmdWrapper)
            {
                fileName = "cmd.exe";
                // /c tells cmd.exe to run the command and then exit.
                // Wrap launchCommand and launchArguments in double-quotes so cmd.exe
                // treats the whole thing as a single command to expand. Inner quotes in
                // launchArguments are passed through as-is; this covers the common case
                // of `npx <server>` and `uvx <server> --flag`.
                arguments = BuildWindowsCmdArguments(launchCommand, launchArguments);
            }
            else
            {
                fileName = launchCommand;
                arguments = launchArguments ?? string.Empty;
            }

            psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = home,
            };

            // Augment PATH with the npm global-bin directory (%APPDATA%\npm) and similar
            // per-user tool directories so npx/uvx/node resolve correctly even when
            // korat service run was started by a Scheduled Task whose PATH may not include
            // all per-user tool locations.
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var extraDirs = new[]
            {
                Path.Combine(appData, "npm"),           // npm global bin on Windows
                Path.Combine(home, ".local", "bin"),    // uv / uvx install location
            };

            var pathParts = currentPath.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var toAdd = extraDirs.Where(d => !pathParts.Contains(d));
            var augmented = string.Join(';', toAdd.Concat(pathParts));
            psi.Environment["PATH"] = augmented;
            if (!needsCmdWrapper)
                psi.FileName = FindExecutable(launchCommand, pathParts, extraDirs);
        }
        else
        {
            psi = new ProcessStartInfo
            {
                FileName = launchCommand,
                Arguments = launchArguments ?? string.Empty,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            // Defense-in-depth: if the daemon was started with a restricted PATH (launchd/systemd
            // minimal environment) ensure common tool directories are present so commands like
            // npx/uvx/node/python resolve without relying solely on the baked-in unit PATH.
            // WorkingDirectory defaults to the user's home so relative paths in MCP server
            // configs resolve sensibly instead of landing in '/'.

            // Set a safe working directory — avoid leaving it as '/' which causes
            // "No such file or directory" when the server tries to resolve relative paths.
            if (string.IsNullOrEmpty(psi.WorkingDirectory) || psi.WorkingDirectory == "/")
                psi.WorkingDirectory = home;

            // Augment PATH with directories that tools like npx/uvx/node typically live in
            // under homebrew, nvm, and ~/.local/bin installs, without clobbering any PATH
            // already baked into the unit by 'korat service install'.
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var extraDirs = new[]
            {
                Path.Combine(home, ".local", "bin"),
                "/opt/homebrew/bin",
                "/opt/homebrew/sbin",
                "/usr/local/bin",
            };

            var pathParts = currentPath.Split(':', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);

            var toAdd = extraDirs.Where(d => !pathParts.Contains(d));
            var augmented = string.Join(':', toAdd.Concat(pathParts));

            psi.Environment["PATH"] = augmented;
            psi.FileName = FindExecutable(launchCommand, pathParts, extraDirs);
        }

        _process = new Process { StartInfo = psi };
        try
        {
            beforeStart?.Invoke();
            if (!_process.Start())
                throw new InvalidOperationException("Failed to start MCP subprocess.");
        }
        catch
        {
            _process.Dispose();
            _pumpCts.Dispose();
            throw;
        }

        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
        _stderr = _process.StandardError;
        _stdoutPumpTask = Task.Run(StdoutPumpAsync);

        // Only the ordinary owner path writes diagnostics to the operator's console.
        // A member's server may echo employee input on stderr, including partial lines.
        _stderrPumpTask = Task.Run(async () =>
        {
            try { await DrainDiagnosticsAsync(_stderr, Console.Error, member: beforeStart is not null); }
            catch { /* best-effort */ }
        });
    }

    /// <summary>
    /// The child gets the extended PATH, but the OS looks the executable itself up in ours.
    /// So a bare command that only the extra directories have is given its full path.
    /// </summary>
    private static string FindExecutable(string command, IEnumerable<string> ownPath, IEnumerable<string> extraDirs)
    {
        if (command.Contains('/') || command.Contains('\\') || In(ownPath) is not null)
            return command;
        return In(extraDirs) ?? command;

        string? In(IEnumerable<string> directories) =>
            directories.Select(directory => Path.Combine(directory, command)).FirstOrDefault(IsExecutable);

        static bool IsExecutable(string file) => File.Exists(file) && (OperatingSystem.IsWindows() ||
            (File.GetUnixFileMode(file) &
             (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
    }

    internal static async Task DrainDiagnosticsAsync(StreamReader input, TextWriter output, bool member)
    {
        if (member)
        {
            await input.BaseStream.CopyToAsync(Stream.Null);
            return;
        }
        while (await input.ReadLineAsync() is { } line) output.WriteLine($"[mcp] {line}");
    }

    /// <summary>
    /// Returns true when the given command name should be launched via <c>cmd.exe /c</c>
    /// on Windows. This is the case for bare command names (no directory separator, no
    /// <c>.exe</c> extension) such as <c>npx</c>, <c>npm</c>, <c>uvx</c>, <c>uv</c>,
    /// <c>node</c>, and <c>python</c> — all of which are commonly installed on Windows as
    /// <c>.cmd</c> shims that <c>CreateProcess</c> (UseShellExecute=false) cannot resolve
    /// directly.
    ///
    /// Pure string logic — no OS calls. Safe to call cross-platform (e.g. from tests).
    /// </summary>
    internal static bool NeedsWindowsCmdWrapper(string launchCommand)
    {
        if (string.IsNullOrWhiteSpace(launchCommand))
            return false;

        // If the command contains a directory separator it is an absolute/relative path.
        // Assume the caller knows what they're doing (e.g. "C:\tools\server.exe").
        // Use hardcoded separator chars so this pure helper is cross-platform testable.
        if (launchCommand.Contains('\\') || launchCommand.Contains('/'))
            return false;

        // Explicit .exe extension — CreateProcess can launch it directly.
        if (launchCommand.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        // Bare name without extension — likely a .cmd shim (npx, npm, uvx, etc.).
        return true;
    }

    /// <summary>
    /// Builds the <c>cmd.exe</c> argument string for wrapping a bare command in
    /// <c>/c "inner"</c> form. Pure string logic — no OS calls.
    /// </summary>
    internal static string BuildWindowsCmdArguments(string launchCommand, string launchArguments)
    {
        var inner = string.IsNullOrWhiteSpace(launchArguments)
            ? launchCommand
            : $"{launchCommand} {launchArguments}";
        return $"/c \"{inner}\"";
    }

    /// <summary>Channel of stdout byte chunks. Reader-side iterated by the bridge.</summary>
    public ChannelReader<byte[]> StdoutChunks => _stdoutChannel.Reader;

    /// <summary>Writes <paramref name="bytes"/> to the subprocess's stdin and flushes.</summary>
    public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => WriteCheckedAsync(bytes, cancellationToken, static () => { });

    public async Task WriteCheckedAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken, Action beforeWrite)
    {
        lock (_shutdownGate)
        {
            if (_shutdownTask is not null || _process.HasExited)
                throw new InvalidOperationException("MCP server subprocess has exited or is stopping.");
        }

        var stdin = _stdin.BaseStream;
        beforeWrite();
        await stdin.WriteAsync(bytes, cancellationToken);
        await stdin.FlushAsync(cancellationToken);
    }

    private async Task StdoutPumpAsync()
    {
        var ct = _pumpCts.Token;
        var stdout = _stdout.BaseStream;
        var buffer = new byte[4096];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await stdout.ReadAsync(buffer, ct);
                if (read <= 0)
                    break;

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                await _stdoutChannel.Writer.WriteAsync(chunk, ct);
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            _stdoutChannel.Writer.TryComplete(ex);
            return;
        }

        _stdoutChannel.Writer.TryComplete();
    }

    /// <summary>
    /// Closes stdin, allows a graceful exit, and confirms the direct subprocess has exited.
    /// The first shutdown or dispose call sets the grace period for all callers.
    /// </summary>
    public Task ShutdownAsync(TimeSpan? gracePeriod = null)
    {
        lock (_shutdownGate)
        {
            if (_shutdownTask is not null)
                return _shutdownTask;

            var grace = gracePeriod ?? DefaultGracePeriod;
            // Validate before publishing the shutdown task so an invalid argument cannot prevent disposal.
            if (grace < TimeSpan.Zero || grace.TotalMilliseconds > uint.MaxValue - 1L)
                return Task.FromException(new ArgumentOutOfRangeException(nameof(gracePeriod)));

            return _shutdownTask = Task.Run(() => ShutdownCoreAsync(grace));
        }
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private async Task ShutdownCoreAsync(TimeSpan gracePeriod)
    {
        // Closing a writer can flush. A blocked stdin write must not delay the exit deadline.
        var closeInput = Task.Run(() =>
        {
            try { _stdin.BaseStream.Close(); } catch (IOException) { /* The child closed its pipe. */ }
        });

        try
        {
            using var graceTimeout = new CancellationTokenSource(gracePeriod);
            try
            {
                await _process.WaitForExitAsync(graceTimeout.Token);
            }
            catch (OperationCanceledException) when (graceTimeout.IsCancellationRequested)
            {
                await ForceExitAsync();
            }
        }
        finally
        {
            _pumpCts.Cancel();
            _stdoutChannel.Writer.TryComplete();
            try { await Task.WhenAll(closeInput, _stdoutPumpTask, _stderrPumpTask).WaitAsync(PipeCleanupTimeout); }
            catch { /* Pipe cleanup is best-effort. Descendants may still hold inherited pipes. */ }

            _stdout.Dispose();
            _stderr.Dispose();
            _process.Dispose();
            _pumpCts.Dispose();
        }
    }

    private async Task ForceExitAsync()
    {
        if (_process.HasExited)
            return;

        Exception? killError = null;
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or AggregateException)
        {
            // A tree kill may fail while inspecting descendants. Still try the direct child.
            if (_process.HasExited)
                return;
            try { _process.Kill(); }
            catch (Exception directError) when (directError is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                killError = new AggregateException(ex, directError);
            }
        }

        using var exitTimeout = new CancellationTokenSource(ForcedExitTimeout);
        try
        {
            await _process.WaitForExitAsync(exitTimeout.Token);
        }
        catch (OperationCanceledException) when (exitTimeout.IsCancellationRequested)
        {
            if (!_process.HasExited)
                throw new TimeoutException("Could not confirm that the MCP server subprocess exited.", killError);
        }
    }
}
