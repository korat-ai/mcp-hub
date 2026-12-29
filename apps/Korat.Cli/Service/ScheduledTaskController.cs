using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using Korat.Cli.Config;
using Korat.Cli.Util;

namespace Korat.Cli.Service;

/// <summary>
/// Windows per-user service controller.
///
/// Primary mechanism: a per-user Scheduled Task (<c>schtasks.exe</c>), which
/// runs in the interactive session with the user's full PATH — the true analog of a
/// macOS LaunchAgent or <c>systemctl --user</c> unit. It needs no administrator rights.
///
/// Fallback mechanism: when <c>schtasks /Create</c> fails (e.g. on locked-down or
/// GPO-restricted machines), the controller writes a per-user autostart entry to
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>. The Run-key entry
/// launches <c>korat service run --background</c> at every interactive logon — no admin rights
/// required. Unlike the scheduled task it does NOT restart on crash, and the start
/// is deferred to the next sign-in (unless explicitly triggered in the same session).
///
/// <c>schtasks.exe</c> writes in the language of Windows. Only its exit codes are read here.
///
/// WHY a Scheduled Task over a Windows Service (SCM):
///   SCM services run in session 0 under a service account and get the system PATH,
///   not the interactive-user PATH. That means per-user npx/uvx/node installs (nvm,
///   %APPDATA%\npm, winget user-scope) would not resolve. SCM also requires elevation.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ScheduledTaskController : IServiceController
{
    // Delegate the string constants to the cross-platform pure-helper classes so
    // tests can access them without triggering CA1416 (class is [SupportedOSPlatform]).
    internal const string TaskName     = SchTasksCommand.TaskName;
    internal const string RunKeyValueName = RunKeyCommand.ValueName;
    internal const string RunKeyPath      = RunKeyCommand.KeyPath;

    private static readonly TimeSpan FallbackStart = TimeSpan.FromSeconds(30);

    private readonly string _scheduler;
    private readonly ServiceProcessFile _processFile;

    // With its directory: Windows would otherwise look for it in the current one first.
    public ScheduledTaskController()
        : this(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), DefaultProcessFile) { }

    /// <summary>For tests, with a stand-in for <c>schtasks.exe</c>.</summary>
    internal ScheduledTaskController(string scheduler, ServiceProcessFile processFile) =>
        (_scheduler, _processFile) = (scheduler, processFile);

    private static ServiceProcessFile DefaultProcessFile =>
        new(Path.Combine(KoratConfigPaths.BaseDir, "service.pid"));

    /// <summary>
    /// How Windows starts the installed service: without a window and with a log. It says so itself, because
    /// a terminal that starts <c>korat service run</c> without a shell looks the same to the program.
    /// </summary>
    internal const string RunInBackground = "service run --background";

    /// <summary>
    /// Called by <c>korat service run</c> before anything else. Whatever has started it, afterwards it is
    /// the only runtime of this user, and a later command can find and stop it.
    /// </summary>
    internal static void TakeOver()
    {
        using var current = Process.GetCurrentProcess();
        DefaultProcessFile.TakeOver(current);
    }

    // ── Install ───────────────────────────────────────────────────────────────

    public async Task InstallAsync(CancellationToken ct = default)
    {
        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine current executable path.");
        using var turn = _processFile.WaitForTurn();

        // ── Primary: schtasks /Create ──────────────────────────────────────────
        var rc = await CreateTaskAsync(exePath, ct);

        if (rc == 0)
        {
            Console.WriteLine($"Scheduled task '{TaskName}' registered.");

            // An earlier fallback would start its own runtime at every sign-in.
            if (ReadRunKeyValue() is not null) StopAndRemoveFallback();

            // Start immediately so the daemon is live without needing to log out.
            if (await RunTaskCommandAsync("/Run", "", ct) != 0)
                Console.WriteLine("Note: task is registered but could not start immediately. Windows tries again within a minute.");
            else
                Console.WriteLine("Publisher runtime started.");

            return;
        }

        // The task stays, and the fallback would only be in its way. When Windows does not tell whether
        // there is one, the fallback is still right: should a task start later, its runtime takes over.
        if (await QueryTaskAsync(ct) == 0) throw TaskNeedsAdministrator();

        // ── Fallback: HKCU Run key ─────────────────────────────────────────────
        // schtasks failed (rc != 0). Do NOT inspect the localized error string —
        // just attempt the registry fallback unconditionally.
        Console.WriteLine(
            $"Note: schtasks /Create failed (rc={rc}) — falling back to per-user registry autostart.");
        Console.WriteLine(
            "      (Task Scheduler may be restricted by Group Policy on this machine.)");

        WriteRunKeyValue(exePath);
        Console.WriteLine(
            $"Logon autostart registered at HKCU\\{RunKeyPath}\\{RunKeyValueName}.");
        Console.WriteLine(
            "Note: the publisher runtime will start automatically at your NEXT sign-in.");
        Console.WriteLine(
            "      Unlike a scheduled task, it will NOT restart automatically on crash.");
        Console.WriteLine(
            "      Admin / Task Scheduler was unavailable on this machine.");

        // Start an immediate detached instance for THIS session.
        await StartFallbackAsync(exePath, ct);
    }

    // ── Uninstall ─────────────────────────────────────────────────────────────

    public async Task UninstallAsync(CancellationToken ct = default)
    {
        using var turn = _processFile.WaitForTurn();

        // 1. The scheduled task.
        var query = await QueryTaskAsync(ct);
        bool taskRemoved = query == 0;
        if (taskRemoved)
        {
            // Switched off first. It starts the runtime every minute, also between the next two
            // commands, and a runtime started there would outlive its task.
            if (await RunTaskCommandAsync("/Change", "/DISABLE", ct) != 0) throw TaskNeedsAdministrator();
            await RunTaskCommandAsync("/End", "", ct);
            if (await RunTaskCommandAsync("/Delete", "/F", ct) != 0) throw TaskNeedsAdministrator();
            Console.WriteLine($"Scheduled task '{TaskName}' removed.");
        }

        // 2. The runtime and the fallback, also when the Task Scheduler does not answer: the fallback was
        // perhaps chosen for that reason. `/End` alone would leave a runtime that somebody started by hand.
        bool fallbackRemoved = StopAndRemoveFallback();

        if (!taskRemoved && !IsMissing(query)) throw TaskIsUnknown(query);
        if (!taskRemoved && !fallbackRemoved)
            Console.WriteLine("Service was not installed (neither scheduled task nor registry entry found).");
    }

    /// <summary>Windows lets an ordinary terminal see such a task and end its runtime, but not change or remove it.</summary>
    private static InvalidOperationException TaskNeedsAdministrator() => new(
        $"Windows does not let this terminal change the scheduled task '{TaskName}'. It was probably created in a " +
        "terminal opened as administrator. Open one like that and run the command there.");

    private static InvalidOperationException TaskIsUnknown(int answer) => new(
        $"Windows did not tell whether the scheduled task '{TaskName}' exists (0x{answer:X8}). If it does, it still " +
        "starts the publisher runtime. Run the command again when the Task Scheduler works.");

    public bool StoppingEndsThisCommand()
    {
        try
        {
            using var publisher = _processFile.Find();
            using var current = Process.GetCurrentProcess();
            return publisher is not null && publisher.Id != current.Id && WindowsJob.Ties(current, publisher);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Note: could not check whether the publisher runtime runs this command: {ex.Message}");
            return false;
        }
    }

    // ── Status ────────────────────────────────────────────────────────────────

    public async Task<ServiceStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var query = await QueryTaskAsync(ct);
        bool taskExists = query == 0;
        if (!taskExists && ReadRunKeyValue() is null)
            return IsMissing(query)
                ? new ServiceStatus(false, false, "Service not installed. Run `korat service install`.")
                : throw TaskIsUnknown(query);

        using var runtime = _processFile.Find();
        bool running = runtime is not null;
        var detail = (taskExists, running) switch
        {
            (true, true) => "Scheduled task is registered and the publisher runtime is running.",
            (true, false) => "Scheduled task is registered, but no running publisher runtime is on record. Windows starts " +
                             "it within a minute. If it does not, an earlier korat version installed the service: that " +
                             "one starts only at sign-in, and its runtime may run without a record. " +
                             "`korat service reinstall` replaces it.",
            (false, true) => "The publisher runtime is running. Logon autostart registered via HKCU Run-key " +
                             "(Task Scheduler was unavailable). No crash-restart.",
            (false, false) => "Logon autostart registered via HKCU Run-key (Task Scheduler was unavailable), but the " +
                              "publisher runtime is not running. It will start at next sign-in, or run " +
                              "`korat service reinstall` to start it now. No crash-restart.",
        };
        // An earlier version wrote none, and it may still be the one that runs.
        return new ServiceStatus(true, running, detail, File.Exists(ServiceLog.DefaultFile) ? ServiceLog.DefaultFile : null);
    }

    // ── Task Scheduler ────────────────────────────────────────────────────────

    private async Task<int> CreateTaskAsync(string exePath, CancellationToken ct)
    {
        using var user = WindowsIdentity.GetCurrent();
        var file = Path.Combine(Path.GetTempPath(), $"korat-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, SchTasksCommand.BuildDefinition(user.User!.Value, exePath), Encoding.Unicode, ct);
            return await RunTaskCommandAsync("/Create", $"/XML \"{file}\" /F", ct);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// 0 when the task exists. <c>/HRESULT</c> because the exit code is otherwise 1 for every failure, and
    /// only the text would tell a missing task from a Task Scheduler that does not answer.
    /// </summary>
    private Task<int> QueryTaskAsync(CancellationToken ct) => RunTaskCommandAsync("/Query", "/HRESULT", ct);

    /// <summary>
    /// Windows calls the file missing for an administrator and the path missing for an ordinary user. An
    /// ordinary user gets the same answer for the task of another user.
    /// </summary>
    private static bool IsMissing(int answer) => (uint)answer is 0x80070002 or 0x80070003;

    private async Task<int> RunTaskCommandAsync(string command, string arguments, CancellationToken ct) =>
        (await ShellHelper.RunAsync(_scheduler, $"{command} /TN \"{TaskName}\" {arguments}", ct)).ExitCode;

    // ── Internal platform helpers (called from unit-testable pure helpers) ─────

    [SupportedOSPlatform("windows")]
    private static void WriteRunKeyValue(string exePath)
    {
        var value = RunKeyCommand.BuildRunKeyValue(exePath);
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(RunKeyValueName, value);
    }

    internal static string? ReadRunKeyValue()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(RunKeyValueName) as string;
    }

    /// <summary>
    /// Ends the runtime on record, whatever has started it, and removes the Run key. In this order: while
    /// the key is there, a command that failed can be repeated. False when there was neither.
    /// </summary>
    private bool StopAndRemoveFallback()
    {
        var stopped = _processFile.Stop();
        if (stopped) Console.WriteLine("Publisher runtime stopped.");
        if (ReadRunKeyValue() is null) return stopped;
        if (!stopped)
            Console.WriteLine("Note: no running publisher runtime is on record. One that an older korat version started " +
                              "keeps running until you sign out.");
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(RunKeyValueName, throwOnMissingValue: false);
        Console.WriteLine("Logon autostart registry entry removed.");
        return true;
    }

    /// <summary>
    /// Starts the runtime and waits until it is on record. Until then the next command could not find it,
    /// and an uninstallation would leave it running.
    /// </summary>
    private async Task StartFallbackAsync(string exePath, CancellationToken ct)
    {
        try
        {
            using var runtime = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = RunInBackground,
                // The shell hands over no handles. Otherwise the runtime would keep the output of this
                // command open, and a script that reads it would never go on.
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            }) ?? throw new InvalidOperationException("Windows did not start it.");
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < FallbackStart && !runtime.HasExited; await Task.Delay(100, ct))
            {
                using var recorded = _processFile.Find();
                if (recorded?.Id != runtime.Id) continue;
                Console.WriteLine("Publisher runtime started for this session.");
                return;
            }
            runtime.Kill();
            throw new InvalidOperationException("It ended or did not get ready in time.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            Console.WriteLine($"Note: could not start the publisher runtime for this session: {ex.Message}");
        }
    }
}

/// <summary>
/// The definition of the scheduled task. Not attributed with <c>[SupportedOSPlatform]</c> so it
/// can be unit-tested cross-platform without analyzer warnings.
/// </summary>
internal static class SchTasksCommand
{
    /// <summary>Name of the scheduled task (flat, no subfolder path).</summary>
    internal const string TaskName = "KoratNode";

    /// <summary>
    /// The XML for <c>schtasks /Create /XML</c>. The parameters of <c>/Create</c> cannot express it: such a
    /// task needs an administrator, stays off on battery power and is ended after three days.
    /// </summary>
    /// <remarks>
    /// The second trigger brings a runtime back that has ended, within a minute. While one runs, it does
    /// nothing. <c>RestartOnFailure</c> does not help: Windows ignores it for a program that was ended by
    /// force. The repetition of the logon trigger starts only with the next sign-in.
    /// </remarks>
    /// <param name="userId">The SID of the user. A sign-in trigger for every user needs an administrator.</param>
    internal static string BuildDefinition(string userId, string exePath) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Triggers>
            <LogonTrigger>
              <UserId>{userId}</UserId>
            </LogonTrigger>
            <TimeTrigger>
              <Repetition>
                <Interval>PT1M</Interval>
              </Repetition>
              <StartBoundary>2026-01-01T00:00:00</StartBoundary>
            </TimeTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>{userId}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>LeastPrivilege</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exePath)}</Command>
              <Arguments>{ScheduledTaskController.RunInBackground}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;
}

/// <summary>
/// Pure string helpers for building HKCU Run-key values.
/// Not attributed with <c>[SupportedOSPlatform]</c> so these can be unit-tested
/// cross-platform without analyzer warnings without triggering CA1416.
/// </summary>
internal static class RunKeyCommand
{
    /// <summary>Name of the HKCU Run-key value used as a fallback.</summary>
    internal const string ValueName = "KoratNode";

    /// <summary>
    /// Full registry key path for the per-user logon autostart entries.
    /// Opened under <c>HKCU</c> (no elevation required).
    /// </summary>
    internal const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>
    /// Builds the registry value string that will be stored in
    /// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
    ///
    /// The value is: <c>"&lt;exePath&gt;" service run --background</c>
    /// (the exe path is double-quoted so Windows handles spaces in the path correctly
    /// when it expands the Run-key command at logon).
    ///
    /// Example: <c>"C:\Program Files\korat\korat.exe" service run --background</c>
    /// </summary>
    internal static string BuildRunKeyValue(string exePath)
        => $"\"{exePath}\" {ScheduledTaskController.RunInBackground}";
}
