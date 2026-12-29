using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Korat.Cli.Config;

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

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// For the commands that install and remove the service: one waits until the other has ended. Otherwise
    /// a removal could come between the registration and the start of the runtime, and find nothing to stop.
    /// </summary>
    public IDisposable WaitForTurn() => Open(path + ".lock", FileShare.None, TimeSpan.FromMinutes(1));

    /// <summary>
    /// Makes a publisher that starts the only one: ends the recorded one and records this one in its
    /// place. A second one next to it would not be on record, and nothing could stop it.
    /// </summary>
    public void TakeOver(Process current)
    {
        // Held until the end: of two that start together, the later one has to see the earlier one.
        using var file = Open(path, FileShare.Read, Patience);
        using (var earlier = Find())
            if (earlier is not null && earlier.Id != current.Id) End(earlier);
        file.SetLength(0);
        file.Write(Encoding.ASCII.GetBytes(string.Create(
            CultureInfo.InvariantCulture, $"{current.Id} {current.StartTime.ToUniversalTime().Ticks}")));
    }

    private static FileStream Open(string file, FileShare share, TimeSpan patience)
    {
        KoratConfigPaths.EnsureDirSecure(Path.GetDirectoryName(file)!);
        for (var waited = Stopwatch.StartNew(); ; Thread.Sleep(50))
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            }
            catch (IOException) when (waited.Elapsed < patience)
            {
                // Another process has it at this moment.
            }
        }
    }

    /// <summary>
    /// Ends the recorded publisher and waits until it is gone. Returns false when there is no record,
    /// or when it no longer describes a running process: the OS reuses ids, so the start time must
    /// match as well.
    /// </summary>
    public bool Stop()
    {
        // Not in the middle of a TakeOver: the new publisher is not on record yet then.
        using var file = Open(path, FileShare.Read, Patience);
        using var process = Find();
        if (process is null || process.Id == Environment.ProcessId)
            return false;
        End(process);
        return true;
    }

    private static void End(Process publisher)
    {
        var reason = "It is still running.";
        try
        {
            publisher.Kill(entireProcessTree: false);
        }
        catch (Win32Exception ex)
        {
            reason = ex.Message; // also when somebody else is ending it at this moment
        }
        if (publisher.WaitForExit(Patience)) return;
        throw new InvalidOperationException(
            $"The publisher runtime with the process id {publisher.Id} could not be stopped: {reason} If it was started " +
            "in a terminal opened as administrator, open one like that and run the command there.");
    }

    /// <summary>The recorded publisher, if it still runs.</summary>
    public Process? Find()
    {
        if (!File.Exists(path) || Read().Split(' ') is not [var id, var ticks] ||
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

    private string Read()
    {
        // Also while a publisher that starts holds the file.
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }
}
