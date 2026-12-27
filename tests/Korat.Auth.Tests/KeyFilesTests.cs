using Korat.Cloud.Security;
using Korat.Cloud.Web.Auth.Security;
using Microsoft.Extensions.Configuration;

namespace Korat.Auth.Tests;

/// <summary>A Hub that cannot use its keys must not start with new ones.</summary>
public sealed class KeyFilesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("korat-keys-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public void A_folder_with_keys_is_told_from_a_new_one_and_stays_as_it_was()
    {
        var folder = Path.Combine(_home, "keys");
        Assert.False(KeyFiles.CheckFolder(folder));

        File.WriteAllText(Path.Combine(folder, "key-1.xml"), "<key/>");
        Assert.True(KeyFiles.CheckFolder(folder));
        Assert.Equal("key-1.xml", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(folder))));
    }

    [Theory]
    [InlineData(UnixFileMode.None, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)] // the key
    [InlineData(UnixFileMode.UserRead, UnixFileMode.UserRead | UnixFileMode.UserExecute)] // a new key
    [InlineData(UnixFileMode.UserRead, UnixFileMode.None)] // the folder
    public void A_folder_of_another_user_stops_the_start(UnixFileMode key, UnixFileMode folder)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // root reads everything
        var path = Directory.CreateDirectory(Path.Combine(_home, "keys")).FullName;
        var file = Path.Combine(path, "key-1.xml");
        File.WriteAllText(file, "<key/>");
        File.SetUnixFileMode(file, key);
        File.SetUnixFileMode(path, folder);
        try { AssertNamesPathAndFix(path, Assert.Throws<InvalidOperationException>(() => KeyFiles.CheckFolder(path))); }
        finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void A_key_folder_that_is_no_folder_stops_the_start()
    {
        var path = Path.Combine(_home, "keys");
        File.WriteAllText(path, "");
        AssertNamesPathAndFix(path, Assert.Throws<InvalidOperationException>(() => KeyFiles.CheckFolder(path)));
    }

    [Fact]
    public void A_signing_key_that_cannot_be_read_is_not_replaced_by_the_other_source()
    {
        // Nobody can read a folder as a file, so this holds for root too.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenIddict:SigningKeyPath"] = _home,
            ["OpenIddict:SigningKeyBase64"] = "AAAA",
        }).Build();

        AssertNamesPathAndFix(_home, Assert.Throws<InvalidOperationException>(() => OpenIddictSigningKey.IsAvailable(configuration)));
        AssertNamesPathAndFix(_home, Assert.Throws<InvalidOperationException>(() => OpenIddictSigningKey.Resolve(configuration)));
    }

    private static void AssertNamesPathAndFix(string path, Exception failure)
    {
        Assert.Contains($"'{path}'", failure.Message);
        Assert.Contains($"chown -R {Environment.GetEnvironmentVariable("APP_UID") ?? Environment.UserName} {path}`", failure.Message);
    }
}
