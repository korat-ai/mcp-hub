using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Korat.Cli.Service;

/// <summary>
/// Remembers which process is the background publisher on Windows. For the logon fallback no service
/// manager does, and the Task Scheduler tells it only in the language of Windows. Every korat command
/// runs the same executable, so its path cannot tell the publisher from an MCP client's
/// `korat connect`, or from the command that wants to stop it.
/// </summary>
internal sealed class ServiceProcessFile(string path)
{
    // The clock behind a start time may be adjusted a little while the process runs.
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    public void Write(Process process) => File.WriteAllText(path, string.Create(
        CultureInfo.InvariantCulture, $"{process.Id} {process.StartTime.ToUniversalTime().Ticks}"));

    /// <summary>
    /// Ends the recorded publisher. Returns false when there is no record, or when it no longer
    /// describes a running process: the OS reuses ids, so the start time must match as well.
    /// </summary>
    public bool Stop()
    {
        using var process = Find();
        if (process is null || process.Id == Environment.ProcessId)
            return false;
        process.Kill(entireProcessTree: false);
        File.Delete(path);
        return true;
    }

    /// <summary>The recorded publisher, if it still runs.</summary>
    public Process? Find()
    {
        if (!File.Exists(path) || File.ReadAllText(path).Split(' ') is not [var id, var ticks] ||
            !int.TryParse(id, CultureInfo.InvariantCulture, out var processId) ||
            !long.TryParse(ticks, CultureInfo.InvariantCulture, out var startTicks))
            return null;

        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return null; // not running
        }

        try
        {
            if (Math.Abs(process.StartTime.ToUniversalTime().Ticks - startTicks) <= StartTimeTolerance.Ticks)
                return process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // It belongs to somebody else, for example to Windows, or has just ended.
        }
        process.Dispose();
        return null;
    }
}
