using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Korat.Cli.Util;

/// <summary>Ends an MCP server on Windows together with everything that it has started.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProcessTree
{
    private const uint Processes = 0x0002;
    private const int NoMoreFiles = 18;

    /// <summary>
    /// npx and uvx take their own child with them when they are ended. After that nothing leads to
    /// the server behind it any more, so everything is looked up before the first process is ended.
    /// </summary>
    /// <exception cref="AggregateException">Not everything is known to have ended.</exception>
    public static void End(Process root, TimeSpan timeout)
    {
        var time = Stopwatch.StartNew();
        // Windows gives the id of a process to no other one while it is held here, even after its end.
        var tree = new List<Process> { root };
        var failures = new List<Exception>();
        try
        {
            // The last look finds nothing new. Until then something may have been started meanwhile.
            for (var ended = 0; failures.Count == 0; ended = tree.Count)
            {
                HoldStarted(tree, failures);
                if (ended == tree.Count) break;

                var errors = tree[ended..].ConvertAll(process => (process, TryKill(process)));
                foreach (var (process, error) in errors)
                {
                    var left = timeout - time.Elapsed;
                    if (!process.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                        failures.Add(new TimeoutException($"Process {process.Id} has not ended.", error));
                }
            }
        }
        finally
        {
            foreach (var process in tree.Skip(1)) process.Dispose();
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    /// <summary>An error alone means little: the process may be ending already.</summary>
    private static Exception? TryKill(Process process)
    {
        try
        {
            process.Kill();
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ex;
        }
    }

    /// <summary>Adds what the processes of the tree have started, and what those have started.</summary>
    private static void HoldStarted(List<Process> tree, List<Exception> failures)
    {
        var running = Running();
        for (var i = 0; i < tree.Count; i++)
        {
            var starter = tree[i];
            foreach (var (id, _) in running.Where(process => process.Starter == starter.Id))
            {
                if (tree.Exists(process => process.Id == id)) continue;
                Process? process = null;
                try
                {
                    process = Process.GetProcessById(id);
                    _ = process.SafeHandle;
                    // Meanwhile the id can belong to a new process, and the starter can have the id
                    // of an old one that this process really came from.
                    if (StarterOf(process) == starter.Id && process.StartTime >= starter.StartTime)
                    {
                        tree.Add(process);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // has ended
                catch (Win32Exception ex)
                {
                    failures.Add(ex); // for example because it runs as an administrator
                }
                process?.Dispose();
            }
        }
    }

    private static List<(int Id, int Starter)> Running()
    {
        using var snapshot = CreateToolhelp32Snapshot(Processes, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var running = new List<(int, int)>();
        var entry = new Entry { Size = Marshal.SizeOf<Entry>() };
        for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            running.Add((entry.Id, entry.Starter));
        return Marshal.GetLastPInvokeError() == NoMoreFiles ? running : throw new Win32Exception();
    }

    private static int StarterOf(Process process)
    {
        // PROCESS_BASIC_INFORMATION, which ends with the id of the process that started it
        var information = new nint[6];
        var status = NtQueryInformationProcess(process.SafeHandle, 0, information, information.Length * nint.Size, 0);
        return status >= 0 ? (int)information[5] : throw new Win32Exception(RtlNtStatusToDosError(status));
    }

    /// <summary>PROCESSENTRY32W</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public int Size;
        public uint Usage;
        public int Id;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public int Starter;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string File;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint what, uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref Entry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref Entry entry);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeProcessHandle process, int kind, [Out] nint[] information, int size, nint returned);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);
}
