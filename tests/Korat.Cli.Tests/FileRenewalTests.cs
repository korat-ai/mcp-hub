using System.Diagnostics;
using Korat.Cli.Auth;
using Korat.Cli.Connector;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

[Collection("Console state")]
public sealed class FileRenewalTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("korat-renewal-").FullName;
    private const string App = "test-app";

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [SkippableFact]
    public async Task Credentials_can_be_read_while_another_handle_has_delete_access()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows file sharing");
        var credentials = Credentials("before");
        var store = new CredentialStore(_directory, NeverRefresh);
        await store.SaveAsync(credentials);

        using var deleting = OpenWithDeleteAccess(Path.Combine(_directory, "credentials"));

        Assert.Equal(credentials, await store.LoadAsync());
    }

    [SkippableFact]
    public async Task App_profile_can_be_read_while_another_handle_has_delete_access()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows file sharing");
        var profiles = new AppProfileStore(_directory);
        var profile = Profile("before");
        using (await profiles.LockAsync(App, default))
            profiles.Save(App, profile);

        using var deleting = OpenWithDeleteAccess(profiles.FilePath(App));

        AssertProfile(profile, profiles.Load(App));
    }

    // On Windows, a handle with DELETE access requires subsequent opens to grant FileShare.Delete.
    // DeleteOnClose lets us hold such a handle on a disposable fixture without racing a real rename.
    // This isolates one sharing rule; it does not establish that replacement is possible yet.
    private static FileStream OpenWithDeleteAccess(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, options: FileOptions.DeleteOnClose);

    [Fact]
    public async Task Reading_credentials_does_not_prevent_the_normal_renewal_from_being_saved()
    {
        // Ordinary readers can use every version. Only the caller requiring two hours renews.
        // Carry a larger synthetic scope to keep the read handle open for more than a tiny JSON file.
        var scope = new string('s', 64 * 1024);
        var versions = Enumerable.Range(0, Updates + 1)
            .Select(i => Credentials($"state-{i}") with { Scope = scope }).ToArray();
        var snapshots = versions.ToDictionary(item => item.AccessToken);
        var refreshes = 0;
        var writer = new CredentialStore(_directory, (credentials, _) =>
        {
            Assert.Equal(versions[refreshes], credentials);
            return Task.FromResult<CliCredentials?>(versions[++refreshes]);
        });
        var reader = new CredentialStore(_directory, NeverRefresh);
        await writer.SaveAsync(versions[0]);

        await WhileReadingAsync(async () =>
        {
            var read = await reader.LoadAsync();
            Assert.NotNull(read);
            Assert.Equal(snapshots[read.AccessToken], read);
        }, async () =>
        {
            var renewed = versions[refreshes + 1];
            Assert.Equal(renewed, await writer.LoadAsync(TimeSpan.FromHours(2)));
            Assert.Equal(renewed, await reader.LoadAsync());
        });
        Assert.Equal(Updates, refreshes);
    }

    [Fact]
    public async Task Reading_app_profiles_does_not_prevent_the_normal_profile_update()
    {
        var before = Profile("before") with { AccessToken = "before-" + new string('b', 64 * 1024) };
        var renewed = before with
        {
            AccessToken = "after-" + new string('a', 64 * 1024),
            RefreshToken = "refresh-after",
            ExpiresAt = before.ExpiresAt.AddHours(24),
        };
        var writer = new AppProfileStore(_directory);
        var reader = new AppProfileStore(_directory);
        using (await writer.LockAsync(App, default))
            writer.Save(App, before);

        await WhileReadingAsync(() =>
        {
            var read = reader.Load(App);
            AssertProfile(read?.AccessToken == before.AccessToken ? before : renewed, read);
            return Task.CompletedTask;
        }, async () =>
        {
            using (await writer.LockAsync(App, default))
            {
                writer.Save(App, before);
                writer.Save(App, renewed);
            }
            AssertProfile(renewed, reader.Load(App));
        });
    }

    [SkippableFact]
    public async Task Credential_renewal_survives_a_briefly_busy_file_without_refreshing_again()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows file sharing");
        var before = Credentials("before");
        var renewed = Credentials("after") with { ExpiresAt = before.ExpiresAt.AddHours(24) };
        var refreshes = 0;
        var store = new CredentialStore(_directory, (credentials, _) =>
        {
            Assert.Equal(before, credentials);
            Interlocked.Increment(ref refreshes);
            return Task.FromResult<CliCredentials?>(renewed);
        });
        await store.SaveAsync(before);
        var path = Path.Combine(_directory, "credentials");

        // This handle admits the renewal's reads but denies the replacement of the old file.
        using var holding = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var loading = Task.Run(() => store.LoadAsync(TimeSpan.FromHours(2)));
        try
        {
            var waited = Stopwatch.StartNew();
            while (PrivateFile.Leftovers(path).Length == 0 && !loading.IsCompleted &&
                   waited.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(5);
            Assert.Single(PrivateFile.Leftovers(path));
            await Task.Delay(80);
            Assert.False(loading.IsCompleted);
        }
        finally
        {
            holding.Dispose();
            await loading.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(renewed, await loading);
        Assert.Equal(renewed, await new CredentialStore(_directory, NeverRefresh).LoadAsync());
        Assert.Equal(1, refreshes);
        Assert.Empty(PrivateFile.Leftovers(path));
    }

    [SkippableFact]
    public async Task Credential_renewal_keeps_the_old_file_and_warns_when_replacement_stays_blocked()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows file sharing");
        var before = Credentials("before");
        var renewed = Credentials("after") with { ExpiresAt = before.ExpiresAt.AddHours(24) };
        var refreshes = 0;
        var waited = new Stopwatch();
        var store = new CredentialStore(_directory, (credentials, _) =>
        {
            Assert.Equal(before, credentials);
            Interlocked.Increment(ref refreshes);
            waited.Start();
            return Task.FromResult<CliCredentials?>(renewed);
        });
        await store.SaveAsync(before);
        var path = Path.Combine(_directory, "credentials");

        using var holding = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var errors = new StringWriter();
        var original = Console.Error;
        Console.SetError(errors);
        var loading = Task.Run(() => store.LoadAsync(TimeSpan.FromHours(2)));
        try
        {
            Assert.Equal(before, await loading.WaitAsync(TimeSpan.FromSeconds(5)));
            waited.Stop();
            Assert.True(waited.Elapsed >= TimeSpan.FromMilliseconds(800), "Replacement stopped before its retry budget.");
            Assert.Equal(before, await new CredentialStore(_directory, NeverRefresh).LoadAsync());
            Assert.Equal(1, refreshes);
            Assert.Contains("warning: the renewed sign-in is not saved:", errors.ToString());
            Assert.Contains("Run `korat login` if the hub refuses this computer.", errors.ToString());
            Assert.Empty(PrivateFile.Leftovers(path));
        }
        finally
        {
            holding.Dispose();
            try
            {
                if (!loading.IsCompleted)
                    await loading.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { Console.SetError(original); }
        }
    }

    [SkippableFact]
    public async Task A_new_reader_yields_to_the_writer_and_can_cancel_its_own_wait()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows file sharing");
        var store = new CredentialStore(_directory, NeverRefresh);
        await store.SaveAsync(Credentials("before"));
        var path = Path.Combine(_directory, "credentials");
        var renewed = Credentials("after");
        Task<CliCredentials?> reader;
        using (new FileStream(path + ".write.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var cancel = new CancellationTokenSource();
            var other = store.LoadAsync(cancel.Token);
            reader = store.LoadAsync();
            await Task.Delay(80);
            Assert.False(reader.IsCompleted);
            Assert.False(other.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
            PrivateFile.Write(path, System.Text.Json.JsonSerializer.Serialize(renewed,
                KoratCliJsonContext.Default.CliCredentials));
        }
        Assert.Equal(renewed, await reader.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private const int Updates = 32;

    // Readers and writer use the production API. Wait for every reader to attempt a read before
    // replacing the file repeatedly. This exercises the race, but cannot force a specific rename/read overlap.
    private static async Task WhileReadingAsync(Func<Task> read, Func<Task> renew)
    {
        using var done = new CancellationTokenSource();
        var started = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var readers = started.Select(signal => Task.Run(async () =>
        {
            try { await read(); }
            finally { signal.SetResult(); }
            while (!done.IsCancellationRequested)
            {
                await read();
                await Task.Yield();
            }
        })).ToArray();

        try
        {
            await Task.WhenAll(started.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(10));
            for (var i = 0; i < Updates; i++)
                await renew();
        }
        finally
        {
            done.Cancel();
            await Task.WhenAll(readers);
        }
    }

    private static CliCredentials Credentials(string token) => new(token, "openid",
        DateTimeOffset.UtcNow.AddHours(1), "https://hub.example.test", $"refresh-{token}");

    private static Task<CliCredentials?> NeverRefresh(CliCredentials _, CancellationToken __) =>
        Task.FromResult<CliCredentials?>(null);

    private static AppProfile Profile(string token) => new()
    {
        HubUrl = "https://hub.example.test",
        GatewayUrl = "https://hub.example.test",
        TokenEndpoint = "https://hub.example.test/token",
        ClientId = "test-client",
        RedirectUri = "http://127.0.0.1:1/",
        AccessToken = token,
        RefreshToken = $"refresh-{token}",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        PublisherKeys = new() { ["test-server"] = "test-fingerprint" },
    };

    private static void AssertProfile(AppProfile expected, AppProfile? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.HubUrl, actual.HubUrl);
        Assert.Equal(expected.GatewayUrl, actual.GatewayUrl);
        Assert.Equal(expected.TokenEndpoint, actual.TokenEndpoint);
        Assert.Equal(expected.ClientId, actual.ClientId);
        Assert.Equal(expected.RedirectUri, actual.RedirectUri);
        Assert.Equal(expected.AccessToken, actual.AccessToken);
        Assert.Equal(expected.RefreshToken, actual.RefreshToken);
        Assert.Equal(expected.ExpiresAt, actual.ExpiresAt);
        Assert.Equal(expected.PublisherKeys.ToArray(), actual.PublisherKeys.ToArray());
    }
}
