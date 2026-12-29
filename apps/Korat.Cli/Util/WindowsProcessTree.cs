using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Korat.Cli.Util;

/// <summary>Ends an MCP server on Windows together with everything that it has started.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProcessTree
{
    private const int SystemProcessInformation = 5;
    private const int LengthMismatch = unchecked((int)0xC0000004);

    /// <summary>One process. Windows uses an id again, but not together with the same time.</summary>
    internal sealed record Entry(int Id, int Starter, long Created);

    /// <summary>
    /// npx and uvx take their own child with them when they are ended. After that nothing leads to
    /// the server behind it any more, so everything is looked up before the first process is ended.
    /// </summary>
    /// <exception cref="AggregateException">Not everything is known to have ended.</exception>
    public static void End(Process root, TimeSpan timeout) => End(root, timeout, Running);

    /// <param name="look">Returns all processes of the computer. A test changes them right after it.</param>
    internal static void End(Process root, TimeSpan timeout, Func<List<Entry>> look)
    {
        var time = Stopwatch.StartNew();
        var tree = new List<Entry> { new(root.Id, 0, root.StartTime.ToFileTime()) };
        // Windows gives the id of a process to no other one while it is held here, even after its end.
        var held = new Dictionary<Entry, Process> { [tree[0]] = root };
        var failures = new List<Exception>();
        try
        {
            // The last look finds nothing new. Until then something may have been started meanwhile.
            for (var ended = 0; failures.Count == 0; ended = tree.Count)
            {
                AddStarted(tree, held, look(), failures);
                if (ended == tree.Count) break;

                foreach (var entry in tree.Skip(Math.Max(ended, 1)))
                    if (Hold(entry, failures) is { } process) held.Add(entry, process);
                var errors = tree[ended..].Where(held.ContainsKey).Select(entry => held[entry])
                    .Select(process => (process, TryKill(process))).ToList();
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
            foreach (var process in held.Values.Where(process => process != root)) process.Dispose();
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    /// <summary>
    /// Adds what the processes of the tree have started, and what those have started. It does not
    /// matter whether one in between has ended since the look.
    /// </summary>
    private static void AddStarted(
        List<Entry> tree, Dictionary<Entry, Process> held, List<Entry> running, List<Exception> failures)
    {
        for (var i = 0; i < tree.Count; i++)
        {
            var starter = tree[i];
            foreach (var process in running)
            {
                // An older process comes from an earlier owner of the id.
                if (process.Starter != starter.Id || process.Created < starter.Created || tree.Contains(process)) continue;
                if (held.ContainsKey(starter) || running.Contains(starter)) tree.Add(process);
                // The starter ended before it could be held, so its id may have had another owner since.
                else failures.Add(new InvalidOperationException($"Process {process.Id} may belong to the server."));
            }
        }
    }

    /// <summary>Returns null if the process has ended, and also, with a failure, if korat may not touch it.</summary>
    private static Process? Hold(Entry entry, List<Exception> failures)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(entry.Id);
            _ = process.SafeHandle;
            if (process.StartTime.ToFileTime() == entry.Created) return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // has ended
        catch (Win32Exception ex)
        {
            failures.Add(ex); // for example because it runs as an administrator
        }
        process?.Dispose();
        return null;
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

    /// <summary>All processes of the computer at one moment.</summary>
    internal static List<Entry> Running()
    {
        var buffer = new byte[1 << 20];
        int status;
        while ((status = NtQuerySystemInformation(SystemProcessInformation, buffer, buffer.Length, out _)) == LengthMismatch)
            buffer = new byte[buffer.Length * 2];
        if (status < 0) throw new Win32Exception(RtlNtStatusToDosError(status));

        var running = new List<Entry>();
        for (var offset = 0; ;)
        {
            var process = MemoryMarshal.Read<Information>(buffer.AsSpan(offset));
            running.Add(new((int)process.Id, (int)process.Starter, process.Created));
            if (process.Next == 0) return running;
            offset += process.Next;
        }
    }

    /// <summary>The first part of SYSTEM_PROCESS_INFORMATION</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public int Next;
        public uint Threads;
        public long PrivateWorkingSet;
        public uint HardFaults;
        public uint MostThreads;
        public ulong Cycles;
        public long Created;
        public long UserTime;
        public long KernelTime;
        public ushort NameLength;
        public ushort NameSize;
        public nint Name;
        public int BasePriority;
        public nint Id;
        public nint Starter;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int kind, [Out] byte[] information, int size, out int needed);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);
}
