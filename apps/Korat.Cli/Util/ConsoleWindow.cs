using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Korat.Cli.Util;

/// <summary>
/// The window that Windows opens for a console program which was not started in a terminal. A person who
/// starts korat from the Start menu needs it. The installed service does not, and closing it would end the
/// service.
/// </summary>
/// <remarks>
/// <c>app.manifest</c> tells Windows not to open one. Windows 11 24H2 and Windows Server 2025 are the
/// first that follow it, so <see cref="OpenAsUsual"/> brings it back for all other commands. Earlier ones
/// always open it, so <see cref="Close"/> is for them.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class ConsoleWindow
{
    /// <summary>What Windows would have done without the manifest.</summary>
    public static void OpenAsUsual()
    {
        const int input = -10, output = -11, error = -12;
        if (GetConsoleProcessList(new uint[1], 1) > 0 || new[] { input, output, error }.Any(IsRedirected)) return;
        try
        {
            // With the default options nothing opens when the program that started korat did not want it.
            _ = AllocConsoleWithOptions(0, 0);
        }
        catch (EntryPointNotFoundException)
        {
            // An earlier Windows. It has done what it was asked for.
        }
    }

    /// <summary>Leaves the console. Its window closes when no other program uses it.</summary>
    public static void Close() => FreeConsole(); // fails when there is none, which is as good

    /// <summary>To a file or a pipe, and not to a console or nowhere.</summary>
    private static bool IsRedirected(int standardHandle)
    {
        const uint disk = 1, pipe = 3;
        return GetFileType(GetStdHandle(standardHandle)) is disk or pipe;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);

    [DllImport("kernel32.dll")]
    private static extern int AllocConsoleWithOptions(nint options, nint result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(nint handle);
}
