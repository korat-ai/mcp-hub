using System.Diagnostics;
using System.Text.Json;
using Korat.Cli.Auth;
using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// Tests for <see cref="CredentialStore"/>: как пропуск ложится на диск и как истёкший
/// пропуск обновляется при чтении.
///
/// Шов обновления всегда подставной — ни один тест здесь не ходит в сеть.
/// </summary>
public class CredentialStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    private CredentialStore BuildStore(CredentialStore.RefreshDelegate? refresh = null) =>
        new(_tempDir, refresh ?? NeverRefresh);

    private CredentialStore Impatient(CredentialStore.RefreshDelegate refresh) =>
        new(_tempDir, refresh, changeLimit: TimeSpan.FromMilliseconds(200));

    /// <summary>Умолчание для тестов, которым обновление неинтересно: «не вышло», без сети.</summary>
    private static Task<CliCredentials?> NeverRefresh(CliCredentials _, CancellationToken __) =>
        Task.FromResult<CliCredentials?>(null);

    private static CliCredentials Fresh(
        string accessToken = "eyJhbG.access.sig",
        string? refreshToken = "refresh-1") =>
        new(accessToken, "openid email offline_access", DateTimeOffset.UtcNow.AddHours(1),
            "https://cloud.example.com", refreshToken, "https://id.example.test/");

    private static CliCredentials Expired(
        string accessToken = "eyJhbG.stale.sig",
        string? refreshToken = "refresh-1") =>
        new(accessToken, "openid email offline_access", DateTimeOffset.UtcNow.AddMinutes(-5),
            "https://cloud.example.com", refreshToken, "https://id.example.test/");

    private string CredentialsFile => Path.Combine(_tempDir, "credentials");

    /// <summary>What a login or logout in another process holds while it changes the file.</summary>
    private FileStream Change() =>
        new(CredentialsFile + ".write.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>A renewal goes on when its caller stops waiting, and holds this file until it is done.</summary>
    internal static async Task UntilRenewalEndsAsync(string directory)
    {
        for (var waited = Stopwatch.StartNew(); ; await Task.Delay(20))
        {
            try
            {
                using var turn = new FileStream(Path.Combine(directory, "credentials.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(5)) { }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ── Диск ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SaveAsync_then_LoadAsync_round_trips_all_fields()
    {
        var store = BuildStore();
        var creds = new CliCredentials(
            AccessToken: "eyJhbG.access.sig",
            Scope: "openid email offline_access",
            ExpiresAt: DateTimeOffset.Parse("2126-08-28T00:00:00Z"),
            CloudUrl: "https://cloud.example.com",
            RefreshToken: "refresh-1",
            Issuer: "https://id.example.test/");

        await store.SaveAsync(creds);
        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        Assert.Equal("eyJhbG.access.sig", loaded!.AccessToken);
        // Обновляющий токен обязан пережить круг: без него следующий запуск CLI останется
        // с одним пропуском на несколько часов и потребует нового входа руками.
        Assert.Equal("refresh-1", loaded.RefreshToken);
        Assert.Equal("openid email offline_access", loaded.Scope);
        Assert.Equal(DateTimeOffset.Parse("2126-08-28T00:00:00Z"), loaded.ExpiresAt);
        Assert.Equal("https://cloud.example.com", loaded.CloudUrl);
        Assert.Equal("https://id.example.test/", loaded.Issuer);
    }

    [Fact]
    public async Task LoadAsync_returns_null_when_file_does_not_exist()
    {
        var store = BuildStore();
        Assert.Null(await store.LoadAsync());
        Assert.False(store.Exists);
    }

    [SkippableFact]
    public async Task SaveAsync_creates_file_with_mode_0600_on_unix()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no Unix file mode");

        var store = BuildStore();
        await store.SaveAsync(Fresh());

        var mode = File.GetUnixFileMode(Path.Combine(_tempDir, "credentials"));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public async Task Delete_removes_credentials_file()
    {
        var store = BuildStore();
        await store.SaveAsync(Fresh());
        Assert.True(store.Exists);

        await store.DeleteAsync();

        Assert.False(store.Exists);
        Assert.Null(await store.LoadAsync());
    }

    [Fact]
    public async Task SaveAsync_overwrites_existing_file_and_preserves_0600_mode()
    {
        var store = BuildStore();
        await store.SaveAsync(Fresh(accessToken: "eyJhbG.v1.sig"));
        await store.SaveAsync(Fresh(accessToken: "eyJhbG.v2.sig"));

        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(_tempDir, "credentials")));

        var loaded = await store.LoadAsync();
        Assert.Equal("eyJhbG.v2.sig", loaded!.AccessToken);
    }

    [Fact]
    public async Task SaveAsync_leaves_no_temp_files_on_success()
    {
        var store = BuildStore();
        await store.SaveAsync(Fresh());

        Assert.Equal([CredentialsFile, CredentialsFile + ".write.lock"],
            Directory.GetFiles(_tempDir).Order(StringComparer.Ordinal));
    }

    // ── Обновление при чтении ──────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_does_not_refresh_a_token_that_is_still_good()
    {
        var refreshed = 0;
        var store = BuildStore((_, _) =>
        {
            refreshed++;
            return Task.FromResult<CliCredentials?>(Fresh(accessToken: "eyJhbG.should.not.happen"));
        });
        await store.SaveAsync(Fresh());

        var loaded = await store.LoadAsync();

        Assert.Equal(0, refreshed);
        Assert.Equal("eyJhbG.access.sig", loaded!.AccessToken);
    }

    [Fact]
    public async Task LoadAsync_refreshes_an_expired_token_and_returns_the_fresh_one()
    {
        var store = BuildStore((_, _) =>
            Task.FromResult<CliCredentials?>(Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2")));
        await store.SaveAsync(Expired());

        var loaded = await store.LoadAsync();

        Assert.Equal("eyJhbG.renewed.sig", loaded!.AccessToken);
        Assert.True(loaded.ExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task LoadAsync_persists_the_refreshed_token_so_the_next_run_does_not_refresh_again()
    {
        // Не сохранить обновлённое — значит ходить к провайдеру на каждую команду, и это
        // видно только по нагрузке на провайдера, а не по поведению CLI.
        var refreshCalls = 0;
        var store = BuildStore((_, _) =>
        {
            refreshCalls++;
            return Task.FromResult<CliCredentials?>(Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2"));
        });
        await store.SaveAsync(Expired());

        await store.LoadAsync();
        var second = await store.LoadAsync();

        Assert.Equal(1, refreshCalls);
        Assert.Equal("eyJhbG.renewed.sig", second!.AccessToken);
        Assert.Equal("refresh-2", second.RefreshToken);
    }

    [Fact]
    public async Task LoadAsync_refreshes_shortly_before_expiry_not_after()
    {
        // Пропуск, которому осталось десять секунд, для команды уже бесполезен: она успеет
        // начать работу и получить 401 на середине. Обновление обязано случиться до, а не
        // после — иначе ошибка выглядит как случайная и не воспроизводится.
        var store = BuildStore((_, _) =>
            Task.FromResult<CliCredentials?>(Fresh(accessToken: "eyJhbG.renewed.sig")));
        await store.SaveAsync(new CliCredentials(
            "eyJhbG.almost.gone", "openid", DateTimeOffset.UtcNow.AddSeconds(10),
            "https://cloud.example.com", "refresh-1", "https://id.example.test/"));

        var loaded = await store.LoadAsync();

        Assert.Equal("eyJhbG.renewed.sig", loaded!.AccessToken);
    }

    [Fact]
    public async Task LoadAsync_refreshes_once_when_several_readers_find_the_same_expired_token()
    {
        // The provider accepts a refresh token once. The reader that comes second would fail.
        var refreshCalls = 0;
        CredentialStore.RefreshDelegate refresh = async (_, ct) =>
        {
            Interlocked.Increment(ref refreshCalls);
            await Task.Delay(300, ct);
            return Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2");
        };
        await BuildStore().SaveAsync(Expired());

        var loaded = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => BuildStore(refresh).LoadAsync())));

        Assert.Equal(1, refreshCalls);
        Assert.All(loaded, creds => Assert.Equal("eyJhbG.renewed.sig", creds!.AccessToken));
    }

    [Fact]
    public async Task LoadAsync_saves_the_refreshed_token_also_when_the_caller_stops_waiting()
    {
        // The provider has replaced the refresh token by then. Without the new one the user would
        // have to sign in again.
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource<CliCredentials?>();
        var store = BuildStore((_, _) =>
        {
            asked.SetResult();
            return answer.Task;
        });
        await store.SaveAsync(Expired());
        using var stop = new CancellationTokenSource();
        var loading = store.LoadAsync(stop.Token);
        await asked.Task;

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        answer.SetResult(Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2"));

        await UntilRenewalEndsAsync(_tempDir);
        Assert.Equal("refresh-2", (await BuildStore().LoadAsync())!.RefreshToken);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("logout")]
    public async Task LoadAsync_does_not_undo_what_the_user_did_while_the_provider_was_asked(string command)
    {
        var another = Fresh(accessToken: "eyJhbG.another.account", refreshToken: "refresh-of-another");
        var store = BuildStore(async (_, _) =>
        {
            // Neither waits until the provider has answered.
            var change = command == "login" ? BuildStore().SaveAsync(another) : BuildStore().DeleteAsync();
            await change.WaitAsync(TimeSpan.FromSeconds(3));
            return Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2");
        });
        await store.SaveAsync(Expired());

        var loaded = await store.LoadAsync();

        var expected = command == "login" ? another : null;
        Assert.Equal(expected, loaded);
        Assert.Equal(expected, await BuildStore().LoadAsync());
    }

    [Theory]
    [InlineData("login")]
    [InlineData("logout")]
    public async Task LoadAsync_does_not_undo_what_the_user_did_right_before_the_new_token_is_saved(string command)
    {
        var another = Fresh(accessToken: "eyJhbG.another.account", refreshToken: "refresh-of-another");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<CliCredentials?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = BuildStore((_, _) =>
        {
            asked.SetResult();
            return answer.Task;
        });
        await store.SaveAsync(Expired());
        var before = await File.ReadAllTextAsync(CredentialsFile);
        var renewal = store.LoadAsync();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Change())
        {
            // The change starts after the first read, before the provider returns.
            answer.SetResult(Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2"));
            await Task.Delay(300);
            Assert.False(renewal.IsCompleted);
            Assert.Equal(before, await File.ReadAllTextAsync(CredentialsFile));
            if (command == "login") await File.WriteAllTextAsync(CredentialsFile,
                JsonSerializer.Serialize(another, KoratCliJsonContext.Default.CliCredentials));
            else File.Delete(CredentialsFile);
        }

        var expected = command == "login" ? another : null;
        Assert.Equal(expected, await renewal);
        Assert.Equal(expected, await BuildStore().LoadAsync());
    }

    [Theory]
    [InlineData("login")]
    [InlineData("logout")]
    public async Task A_login_and_a_logout_wait_until_a_new_token_is_saved(string command)
    {
        // Otherwise they could fall between the last look at the file and the write.
        await BuildStore().SaveAsync(Expired());
        var before = await File.ReadAllTextAsync(CredentialsFile);
        Task change;
        using (Change())
        {
            change = command == "login" ? BuildStore().SaveAsync(Fresh()) : BuildStore().DeleteAsync();
            await Task.Delay(300);
            Assert.False(change.IsCompleted);
            Assert.Equal(before, await File.ReadAllTextAsync(CredentialsFile));
        }

        await change;
        Assert.Equal(command == "login" ? Fresh().AccessToken : null, (await BuildStore().LoadAsync())?.AccessToken);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("logout")]
    public async Task A_login_and_a_logout_that_cannot_change_the_file_say_so(string command)
    {
        await BuildStore().SaveAsync(Expired());
        var before = await File.ReadAllTextAsync(CredentialsFile);
        var store = Impatient(NeverRefresh);
        using var output = new StringWriter();
        // For example a renewal that hangs right before its write. It would undo the change later.
        using (Change())
        {
            var error = await Assert.ThrowsAsync<IOException>(() => command == "login"
                ? store.SaveAsync(Fresh())
                : LogoutCommand.ExecuteAsync(store, output));

            Assert.Contains("was not changed", error.Message);
            Assert.DoesNotContain("removed", output.ToString());
            Assert.Equal(before, await File.ReadAllTextAsync(CredentialsFile));
        }

        await LogoutCommand.ExecuteAsync(store, output);
        Assert.False(store.Exists);
    }

    [Fact]
    public async Task LoadAsync_leaves_the_file_alone_when_another_change_does_not_end()
    {
        await BuildStore().SaveAsync(Expired());
        var before = await File.ReadAllTextAsync(CredentialsFile);
        var store = Impatient((_, _) =>
            Task.FromResult<CliCredentials?>(Fresh(accessToken: "eyJhbG.renewed.sig", refreshToken: "refresh-2")));
        using (Change())
        {
            // That change may be a logout. So the renewed token is not used either.
            Assert.Equal("eyJhbG.stale.sig", (await store.LoadAsync())!.AccessToken);
            Assert.Equal(before, await File.ReadAllTextAsync(CredentialsFile));
        }

        Assert.Equal("eyJhbG.renewed.sig", (await store.LoadAsync())!.AccessToken);
    }

    [Fact]
    public async Task LoadAsync_keeps_the_expired_token_when_the_refresh_fails()
    {
        // Провайдер недоступен — не повод стирать чужой файл. Команда наверху сама решит,
        // что делать; доктор в этом состоянии обязан сказать «истёк», а не «не входил».
        var store = BuildStore(NeverRefresh);
        await store.SaveAsync(Expired());

        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        Assert.Equal("eyJhbG.stale.sig", loaded!.AccessToken);
        Assert.True(loaded.ExpiresAt <= DateTimeOffset.UtcNow);
        Assert.True(store.Exists);
    }

    [Fact]
    public async Task LoadAsync_does_not_try_to_refresh_when_there_is_no_refresh_token()
    {
        var attempted = false;
        var store = BuildStore((_, _) =>
        {
            attempted = true;
            return Task.FromResult<CliCredentials?>(null);
        });
        await store.SaveAsync(Expired(refreshToken: null));

        var loaded = await store.LoadAsync();

        Assert.False(attempted);
        Assert.Equal("eyJhbG.stale.sig", loaded!.AccessToken);
    }

    [Fact]
    public async Task LoadAsync_hands_the_stored_credentials_to_the_refresher_unchanged()
    {
        CliCredentials? seen = null;
        var store = BuildStore((creds, _) =>
        {
            seen = creds;
            return Task.FromResult<CliCredentials?>(null);
        });
        await store.SaveAsync(Expired());

        await store.LoadAsync();

        // Обновлять надо у того провайдера, который выдал, а не у того, что сейчас записан
        // умолчанием в CLI: умолчание могло поменяться с версией.
        Assert.Equal("refresh-1", seen!.RefreshToken);
        Assert.Equal("https://id.example.test/", seen.Issuer);
    }

    // ── Файл от прежней версии ────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_treats_a_pre_sso_credentials_file_as_not_logged_in()
    {
        // Так выглядел файл, пока пропуск выдавал хаб: поле называлось cliToken, и после
        // разбора новая запись остаётся без пропуска вообще. Отдать её наверх значило бы
        // слать пустой Bearer в каждую команду и получать невнятные 401.
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "credentials"),
            """{"cliToken":"korat_cli_old","scope":"full","expiresAt":"2126-01-01T00:00:00+00:00","cloudUrl":"https://cloud.example.com"}""");

        var loaded = await BuildStore().LoadAsync();

        Assert.Null(loaded);
    }

    [Fact]
    public async Task LoadAsync_treats_an_unreadable_credentials_file_as_not_logged_in()
    {
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "credentials"), "not json at all");

        var loaded = await BuildStore().LoadAsync();

        Assert.Null(loaded);
    }

    [Fact]
    public async Task Saved_file_carries_both_tokens()
    {
        // Страховка от беззвучной потери поля при смене сериализатора: обновляющий токен
        // должен реально оказаться в файле, а не только в возвращённой записи.
        var store = BuildStore();
        await store.SaveAsync(Fresh());

        var raw = await File.ReadAllTextAsync(Path.Combine(_tempDir, "credentials"));
        using var document = JsonDocument.Parse(raw);

        var properties = document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        Assert.Equal("eyJhbG.access.sig", properties["AccessToken"]);
        Assert.Equal("refresh-1", properties["RefreshToken"]);
    }
}
