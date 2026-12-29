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
            if (!CreateHardLinkW(previous, program, 0)) throw new Win32Exception();
            Rename(next, program);
        }
        catch
        {
            Remove(next);
            Remove(previous);
            throw;
        }
    }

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
        if (file.IsInvalid || !SetFileInformationByHandle(file, fileRenameInfoEx, info, info.Length)) throw new Win32Exception();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string file, nint security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, int size);
}
