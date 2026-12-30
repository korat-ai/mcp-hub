using System.Diagnostics;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using Korat.Cli.Connector;
using Korat.Cli.Gateway;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

public sealed class PrivateFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("korat-private-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Credentials => Path.Combine(_directory, "credentials");
    private string Key => PublisherIdentityStore.FilePath(_directory);

    private static CliCredentials SignIn(string token) =>
        new(token, "openid", DateTimeOffset.UtcNow.AddDays(1), "https://hub.example.test");

    [Fact]
    public async Task The_next_sign_in_removes_what_a_stopped_program_left()
    {
        var left = await LeaveAsync(Credentials);
        var others = LeaveSimilarNames("credentials");

        await new CredentialStore(_directory).SaveAsync(SignIn("new"));

        Assert.False(File.Exists(left));
        Assert.Equal("new", (await new CredentialStore(_directory).LoadAsync())!.AccessToken);
        Assert.All(others, file => Assert.True(File.Exists(file), file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logout_leaves_no_copy_of_a_sign_in(bool signedIn)
    {
        var left = await LeaveAsync(Credentials);
        File.Delete(Credentials);
        var store = new CredentialStore(_directory);
        var others = LeaveSimilarNames("credentials");
        if (signedIn)
        {
            await store.SaveAsync(SignIn("new"));
            await File.WriteAllTextAsync(left, "left after that");
        }

        Assert.True(await LogoutCommand.ExecuteAsync(store, TextWriter.Null));

        Assert.False(File.Exists(Credentials));
        Assert.False(File.Exists(left));
        Assert.All(others, file => Assert.True(File.Exists(file), file));
    }

    [Fact]
    public async Task Logout_without_a_sign_in_creates_nothing()
    {
        var home = Path.Combine(_directory, "never used");

        Assert.True(await LogoutCommand.ExecuteAsync(new CredentialStore(home), TextWriter.Null));

        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public async Task The_next_publisher_key_removes_what_a_stopped_program_left()
    {
        var left = await LeaveAsync(Key);
        File.Delete(Key);
        var others = LeaveSimilarNames("publisher-key.pem");

        using var created = PublisherIdentityStore.LoadOrCreate(_directory);

        Assert.False(File.Exists(left));
        Assert.True(File.Exists(Key));
        Assert.All(others, file => Assert.True(File.Exists(file), file));
    }

    [Fact]
    public async Task The_next_profile_removes_only_what_was_left_of_the_same_app()
    {
        var profiles = new AppProfileStore(_directory);
        var left = await LeaveAsync(profiles.FilePath("cursor"));
        var ofAnother = Path.Combine(_directory, ".cursor-2.json.05t5xckk.csa.tmp");
        await File.WriteAllTextAsync(ofAnother, "");

        using (await profiles.LockAsync("cursor", default))
            profiles.Save("cursor", new AppProfile
            {
                HubUrl = "https://hub.example.test",
                GatewayUrl = "https://hub.example.test",
                TokenEndpoint = "https://hub.example.test/token",
                ClientId = "client",
                RedirectUri = "http://127.0.0.1:1/",
                AccessToken = "access",
                RefreshToken = "refresh",
                ExpiresAt = default,
                PublisherKeys = [],
            });

        Assert.False(File.Exists(left));
        Assert.Equal("client", profiles.Load("cursor")!.ClientId);
        Assert.True(File.Exists(ofAnother));
    }

    /// <summary>The temporary file of another program that still has its turn.</summary>
    [Fact]
    public async Task A_file_that_is_still_being_written_stays()
    {
        var store = new CredentialStore(_directory, changeLimit: TimeSpan.FromMilliseconds(200));
        await store.SaveAsync(SignIn("before"));
        PublisherIdentityStore.LoadOrCreate(_directory).Dispose();
        File.Delete(Key);
        string[] written = [$"{_directory}/.credentials.05t5xckk.csa.tmp", $"{_directory}/.publisher-key.pem.05t5xckk.csa.tmp"];
        foreach (var file in written) await File.WriteAllTextAsync(file, "half");

        using (Turn(Credentials + ".write.lock"))
        using (Turn(Key + ".lock"))
        {
            await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(SignIn("another")));
            await Assert.ThrowsAsync<IOException>(() => store.DeleteAsync());
            Assert.Throws<InvalidOperationException>(() => PublisherIdentityStore.LoadOrCreate(_directory));
        }

        foreach (var file in written) Assert.Equal("half", await File.ReadAllTextAsync(file));
        Assert.Equal("before", (await store.LoadAsync())!.AccessToken);

        static FileStream Turn(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task Programs_that_sign_in_together_do_not_disturb_each_other()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(program => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++) await new CredentialStore(_directory).SaveAsync(SignIn($"{program}"));
        })));

        Assert.NotNull(await new CredentialStore(_directory).LoadAsync());
        Assert.Empty(PrivateFile.Leftovers(Credentials));
    }

    /// <summary>Its names have the letters and the digits up to 5.</summary>
    [Fact]
    public void Every_name_of_the_generator_is_found()
    {
        string[] names = ["55555555.555", "abcde345.zz5", .. Enumerable.Range(0, 200).Select(_ => Path.GetRandomFileName())];
        foreach (var name in names) File.WriteAllText(Path.Combine(_directory, $".credentials.{name}.tmp"), "");

        Assert.Equal(names.Length, PrivateFile.Leftovers(Credentials).Length);
        PrivateFile.DeleteLeftovers(Credentials);

        Assert.Empty(Directory.GetFiles(_directory));
    }

    /// <summary>A real process that is stopped before it has moved its file into place.</summary>
    private static async Task<string> LeaveAsync(string path)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(20);)
        {
            using var program = Process.Start(new ProcessStartInfo(PublisherProcessExitTests.ChildPath, ["write-private-file", path]))!;
            try
            {
                while (PrivateFile.Leftovers(path).Length == 0 && !program.HasExited && waited.Elapsed < TimeSpan.FromSeconds(20))
                    await Task.Delay(1);
            }
            finally
            {
                program.Kill();
                await program.WaitForExitAsync();
            }
            // Without one, it moved its file just before its end.
            if (PrivateFile.Leftovers(path) is [var left]) return left;
        }
        throw new TimeoutException("No program was stopped while it was writing.");
    }

    /// <summary>What a person or another program could have there.</summary>
    private string[] LeaveSimilarNames(string name)
    {
        string[] names = [$".{name}.tmp", $".{name}.backup.tmp", $".{name}.05t5xckk.csa", $"{name}.05t5xckk.csa.tmp",
            $".{name}.05T5XCKK.CSA.tmp", $".{name}.05t5xckk.csa.old.tmp", $".my-{name}.05t5xckk.csa.tmp",
            // The generator has no digit above 5.
            .. "6789".SelectMany(digit => new[] { $".{name}.{digit}5t5xckk.csa.tmp", $".{name}.05t5xck{digit}.csa.tmp",
                $".{name}.05t5xckk.{digit}sa.tmp", $".{name}.05t5xckk.cs{digit}.tmp" })];
        var files = names.Select(file => Path.Combine(_directory, file)).ToArray();
        foreach (var file in files) File.WriteAllText(file, "");
        return files;
    }
}
