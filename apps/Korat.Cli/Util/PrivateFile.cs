using System.Diagnostics;

namespace Korat.Cli.Util;

/// <summary>
/// Writes files that only their owner may read (0600 on Unix). The content goes into a temporary
/// file that is restricted from the start and is then moved into place, so a reader never sees
/// half a file and the content never lies there with wider permissions.
/// </summary>
/// <remarks>
/// Only write while holding the lock of the file. A temporary file found then belongs
/// to a program that was stopped before it moved its file into place.
/// </remarks>
internal static class PrivateFile
{
    // A Windows rename can still hold the new file open when a reader arrives.
    // Read one version through one handle and allow the next rename to go ahead.
    private static StreamReader OpenWindowsReader(string path, FileOptions options) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, options: options | FileOptions.SequentialScan));

    public static string ReadAllText(string path)
    {
        if (!OperatingSystem.IsWindows()) return File.ReadAllText(path);
        using var reader = OpenWindowsReader(path, FileOptions.None);
        return reader.ReadToEnd();
    }

    public static async Task<string> ReadAllTextAsync(string path, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return await File.ReadAllTextAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        using var reader = OpenWindowsReader(path, FileOptions.Asynchronous);
        return await reader.ReadToEndAsync(ct);
    }

    public static void Write(string path, string content, bool retryReplacement = false)
    {
        // What stays now goes with the next change. It is no reason not to write this one.
        try { DeleteLeftovers(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Path.GetRandomFileName()}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(new FileStream(temporary, options)))
                writer.Write(content);
            if (retryReplacement && OperatingSystem.IsWindows())
                ReplaceOnWindows(temporary, path);
            else
                File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { /* best effort */ }
            throw;
        }
    }

    private static void ReplaceOnWindows(string temporary, string path)
    {
        // Older readers may still deny replacement. Keep the writer lock and the
        // already serialized file. Never repeat the request that produced it.
        const int accessDenied = unchecked((int)0x80070005);
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);
        for (var waited = Stopwatch.StartNew(); ; Thread.Sleep(20))
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                (ex.HResult is accessDenied or sharingViolation or lockViolation) &&
                waited.Elapsed < TimeSpan.FromSeconds(1))
            {
                // A persistent failure goes through the caller's existing error path.
            }
        }
    }

    /// <summary>The temporary files of this file, and nothing else that has a similar name.</summary>
    public static string[] Leftovers(string path)
    {
        var (directory, start) = (Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.");
        if (!Directory.Exists(directory)) return [];
        return [.. Directory.EnumerateFiles(directory).Where(file => Path.GetFileName(file) is var name &&
            name.StartsWith(start, StringComparison.Ordinal) && IsRandomName(name.AsSpan(start.Length)))];
    }

    public static void DeleteLeftovers(string path)
    {
        foreach (var file in Leftovers(path)) File.Delete(file);
    }

    /// <summary>From <see cref="Path.GetRandomFileName"/>, eight characters, a dot and three more, and then the ending.</summary>
    private static bool IsRandomName(ReadOnlySpan<char> name) =>
        name.Length == 16 && name[8] == '.' && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        !name[..8].ContainsAnyExcept(RandomCharacters) && !name[9..12].ContainsAnyExcept(RandomCharacters);

    private static ReadOnlySpan<char> RandomCharacters => "abcdefghijklmnopqrstuvwxyz012345";
}
