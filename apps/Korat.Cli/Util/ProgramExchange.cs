using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Korat.Cli.Util;

/// <summary>
/// Puts a new program in the place of one that runs. Its name leads to the old or the new program at every
/// moment, wherever this is stopped. <c>install.ps1</c> has the same steps, and each of the two removes what
/// the other has left.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class ProgramExchange
{
    /// <summary>When Windows refuses it, the old program stays and nothing is left beside it.</summary>
    public static void Replace(string program, Stream content)
    {
        var unique = $"{program}.{Guid.NewGuid():N}";
        var (next, previous) = ($"{unique}.new", $"{unique}.old");
        try
        {
            using (var file = new FileStream(next, FileMode.CreateNew, FileAccess.Write))
            {
                content.CopyTo(file);
                // Before it gets the name, so that a power failure does not leave an empty program there.
                file.Flush(flushToDisk: true);
            }
            // Windows only takes the name from a program that runs when it has another one.
            Measure("link", () => { if (!CreateHardLinkW(previous, program, 0)) throw new Win32Exception(); }, next, program);
            Measure("rename", () => Rename(next, program), next, program);
        }
        catch
        {
            Remove(next);
            Remove(previous);
            throw;
        }
    }

    internal static readonly System.Collections.Concurrent.ConcurrentQueue<string> Seen = new();

    private static void Measure(string step, Action action, string next, string program)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                if (attempt > 1) Say($"{step} worked at attempt {attempt} after {clock.ElapsedMilliseconds} ms");
                return;
            }
            catch (Win32Exception ex)
            {
                if (attempt == 1 || attempt % 50 == 0)
                    Say($"{step} attempt {attempt} at {clock.ElapsedMilliseconds} ms: {ex.NativeErrorCode} at {_where}; new: {Holders(next)}; program: {Holders(program)}");
                if (clock.ElapsedMilliseconds > 20000) throw;
                Thread.Sleep(10);
            }
        }
    }

    private static void Say(string line)
    {
        Seen.Enqueue(line);
        Console.Error.WriteLine("EXCHANGE " + line);
        try { File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), "exchange.txt"), $"{DateTime.UtcNow:O} {line}\n"); } catch (IOException) { }
    }

    private static string _where = "";

    private static string Holders(string file)
    {
        var key = new StringBuilder(64);
        if (RmStartSession(out var session, 0, key) != 0) return "?";
        try
        {
            if (RmRegisterResources(session, 1, [file], 0, 0, 0, 0) != 0) return "?";
            uint count = 0, reasons = 0;
            var code = RmGetList(session, out var needed, ref count, null, ref reasons);
            if (needed == 0) return $"nobody ({code})";
            var found = new ProcessInfo[needed];
            count = needed;
            code = RmGetList(session, out needed, ref count, found, ref reasons);
            return code + ": " + string.Join(", ", found.Take((int)count).Select(p => $"{p.Id} {p.App}"));
        }
        finally { RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public uint Id;
        public System.Runtime.InteropServices.ComTypes.FILETIME Started;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string App;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public int Type;
        public uint Status, Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, nint ids, uint services, nint serviceNames);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? found, ref uint reasons);

    /// <summary>Removes what earlier updates have left. A program that still runs cannot be removed yet.</summary>
    public static void RemoveLeftovers(string program)
    {
        var name = Path.GetFileName(program);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(program)!))
            if (Path.GetFileName(file) is var other && other.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                Leftover().IsMatch(other[name.Length..]))
                Remove(file);
    }

    [GeneratedRegex(@"^\.[0-9a-f]{32}\.(old|new)$")]
    private static partial Regex Leftover();

    private static void Remove(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next update tries again */ }
    }

    /// <summary>In one step, also when a program runs there. <c>File.Move</c> cannot do that.</summary>
    private static void Rename(string from, string to)
    {
        const uint delete = 0x10000, shareAll = 7, openExisting = 3, replaceExisting = 1, posixSemantics = 2;
        const int fileRenameInfoEx = 22;
        // FILE_RENAME_INFO: the flags, a handle that is not used, the length of the name and the name.
        var name = Encoding.Unicode.GetBytes(to);
        var length = 2 * nint.Size;
        var info = new byte[length + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(info, replaceExisting | posixSemantics);
        BitConverter.TryWriteBytes(info.AsSpan(length), name.Length);
        name.CopyTo(info, length + sizeof(int));

        using var file = CreateFileW(from, delete, shareAll, 0, openExisting, 0, 0);
        _where = "open new";
        if (file.IsInvalid) throw new Win32Exception();
        _where = "replace";
        if (!SetFileInformationByHandle(file, fileRenameInfoEx, info, info.Length)) throw new Win32Exception();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string file, nint security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, int size);
}
