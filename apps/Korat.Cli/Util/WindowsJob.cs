using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Korat.Cli.Util;

/// <summary>
/// Ties the MCP servers to the life of this process. The task scheduler, the task manager and
/// `korat service uninstall` end it without a warning, and Windows then keeps its children running.
/// A job ends them, together with everything they have started.
/// </summary>
internal sealed class WindowsJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint BreakawayOk = 0x0800;
    private const uint KillOnJobClose = 0x2000;
    private const uint QueryAccess = 0x0004;

    // Never closed here: Windows does it when this process has ended, however it ended.
    private readonly nint _job;
    private volatile bool _serverMayRun;

    [SupportedOSPlatform("windows")]
    private WindowsJob()
    {
        _job = CreateJobObjectW(0, NameFor(Environment.ProcessId));
        if (_job == 0) throw new Win32Exception();
        Limit(KillOnJobClose | BreakawayOk);
        // This process itself, so that no child can start before it belongs to the job.
        if (!AssignProcessToJobObject(_job, GetCurrentProcess())) throw new Win32Exception();
    }

    /// <summary>Returns null on other systems, and when Windows refuses.</summary>
    public static WindowsJob? Start()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return new WindowsJob();
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine($"MCP servers may keep running if korat is ended by force: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// An MCP server got no confirmed end, now or on an earlier connection. Windows then has to end
    /// it with this process, together with everything else in the job.
    /// </summary>
    public void KeepForUnconfirmedExit() => _serverMayRun = true;

    /// <summary>
    /// After an orderly stop, which ends the servers one by one. A browser that a server opened for
    /// a sign-in belongs to the job as well and stays open.
    /// </summary>
    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && !_serverMayRun) Limit(0);
    }

    /// <summary>Does the end of the publisher <paramref name="publisher"/> also end <paramref name="process"/>?</summary>
    [SupportedOSPlatform("windows")]
    public static bool Ties(Process process, Process publisher)
    {
        var job = OpenJobObjectW(QueryAccess, false, NameFor(publisher.Id));
        if (job == 0) return false; // it has none, for example because it is an older version
        try
        {
            return IsProcessInJob(process.SafeHandle, job, out var inside) ? inside : throw new Win32Exception();
        }
        finally { CloseHandle(job); }
    }

    private static string NameFor(int processId) => $"Local\\korat-publisher-{processId}";

    [SupportedOSPlatform("windows")]
    private void Limit(uint flags)
    {
        var limits = new ExtendedLimits { Flags = flags };
        if (!SetInformationJobObject(_job, ExtendedLimitInformation, limits, Marshal.SizeOf<ExtendedLimits>()))
            throw new Win32Exception();
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint Flags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenJobObjectW(uint access, bool inherit, [MarshalAs(UnmanagedType.LPWStr)] string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeHandle process, nint job, out bool inside);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int kind, in ExtendedLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
}
