namespace Korat.Cli.Util;

/// <summary>
/// Writes files that only their owner may read (0600 on Unix). The content goes into a temporary
/// file that is restricted from the start and is then moved into place, so a reader never sees
/// half a file and the content never lies there with wider permissions.
/// </summary>
internal static class PrivateFile
{
    public static void Write(string path, string content) => Move(path, content, overwrite: true);

    /// <summary>
    /// Creates the file unless it exists. False: another process was first, and its file stays.
    /// </summary>
    public static bool TryCreate(string path, string content)
    {
        try
        {
            Move(path, content, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
    }

    private static void Move(string path, string content, bool overwrite)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Path.GetRandomFileName()}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(new FileStream(temporary, options)))
                writer.Write(content);
            File.Move(temporary, path, overwrite);
        }
        catch
        {
            try { File.Delete(temporary); } catch { /* best effort */ }
            throw;
        }
    }
}
