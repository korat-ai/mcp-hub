namespace Korat.Cloud.Security;

/// <summary>
/// Stops a start that cannot use the keys it was given. ASP.NET Core would log a warning and make
/// new keys, or answer every sign-in with an error, and the only sign would be people who are
/// signed out. The usual cause is a volume that an earlier image filled as root.
/// </summary>
internal static class KeyFiles
{
    /// <summary>The file, or null when there is none.</summary>
    public static byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unusable("read the signing key", path, ex);
        }
    }

    /// <summary>
    /// Makes sure that every key in the folder can be read and that a new one can be added, which
    /// ASP.NET Core does every 90 days. False: the folder has no keys yet.
    /// </summary>
    public static bool CheckFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var keys = Directory.GetFiles(folder, "*.xml");
            foreach (var key in keys)
                using (File.OpenRead(key)) { }
            using (new FileStream(Path.Combine(folder, $".{Path.GetRandomFileName()}.tmp"), new FileStreamOptions
                   {
                       Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.DeleteOnClose,
                   })) { }
            return keys.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unusable("use the Data Protection keys", folder, ex);
        }
    }

    private static InvalidOperationException Unusable(string what, string path, Exception cause)
    {
        // The .NET images set APP_UID to the number of the user that they run an app as.
        var user = Environment.GetEnvironmentVariable("APP_UID") ?? Environment.UserName;
        return new InvalidOperationException(
            $"The Hub cannot {what} in '{path}': {cause.Message} It did not start, because new keys would sign " +
            $"everybody out. Give the path to the user that the Hub runs as, for example with " +
            $"`chown -R {user} {path}` as root. See docs/operations/hub-image.md.", cause);
    }
}
