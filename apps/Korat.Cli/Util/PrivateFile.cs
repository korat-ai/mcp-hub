namespace Korat.Cli.Util;

/// <summary>
/// Writes files that only their owner may read (0600 on Unix). The content goes into a temporary
/// file that is restricted from the start and is then moved into place, so a reader never sees
/// half a file and the content never lies there with wider permissions.
/// </summary>
/// <remarks>
/// Only for a program that holds the lock of the file. A temporary file that it finds then belongs
/// to a program that was stopped before it moved its file into place.
/// </remarks>
internal static class PrivateFile
{
    public static void Write(string path, string content)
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
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { /* best effort */ }
            throw;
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

    private static ReadOnlySpan<char> RandomCharacters => "abcdefghijklmnopqrstuvwxyz0123456789";
}
