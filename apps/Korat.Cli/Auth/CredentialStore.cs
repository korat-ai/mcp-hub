using System.Diagnostics;
using System.Text.Json;
using Korat.Cli.Config;
using Korat.Cli;
using Korat.Cli.Util;

namespace Korat.Cli.Auth;

/// <summary>
/// Пропуск в хаб, лежащий в <c>~/.korat/credentials</c> после <c>korat login</c>.
/// Файл на Unix — 0600.
/// </summary>
/// <param name="AccessToken">
///   Предъявляется хабу как <c>Authorization: Bearer</c>. Пропуск провайдера живёт часы,
///   пропуск самого хаба — до года.
/// </param>
/// <param name="Scope">Права, выданные провайдером (строка OAuth: <c>openid email offline_access</c>).</param>
/// <param name="ExpiresAt">Когда <see cref="AccessToken"/> перестанет действовать.</param>
/// <param name="CloudUrl">Хаб, которому этот пропуск предъявляется.</param>
/// <param name="RefreshToken">
///   Обменивается на новый <see cref="AccessToken"/>, когда тот истёк. <see langword="null"/>,
///   если провайдер его не выдал (не было права <c>offline_access</c>) — тогда конец срока
///   означает новый <c>korat login</c> руками.
/// </param>
/// <param name="Issuer">
///   Провайдер, выдавший пропуск, или <see langword="null"/>, если его выдал сам хаб
///   (<see cref="HubSignIn"/>). Хранится рядом с токенами, а не берётся из настроек при
///   обновлении: обновлять надо там же, где выдали, даже если умолчание CLI с тех пор
///   поменялось.
/// </param>
public sealed record CliCredentials(
    string AccessToken,
    string Scope,
    DateTimeOffset ExpiresAt,
    string CloudUrl,
    string? RefreshToken = null,
    string? Issuer = null);

/// <summary>
/// Читает и пишет <see cref="CliCredentials"/> в <c>~/.korat/credentials</c>. Тесты передают
/// свой <paramref name="dir"/>, поэтому настоящий домашний каталог в прогонах не трогается.
///
/// <see cref="LoadAsync"/> обновляет истёкший пропуск сам и сохраняет обновлённый. Так это
/// работает во всех командах разом: каждая из них и так вызывает <see cref="LoadAsync"/>, и
/// ни одной не приходится помнить про срок.
/// </summary>
public sealed class CredentialStore
{
    /// <summary>Меняет истёкшие учётные данные на свежие. <see langword="null"/> — не вышло.</summary>
    public delegate Task<CliCredentials?> RefreshDelegate(CliCredentials expired, CancellationToken ct);

    /// <summary>Longer than one renewal takes: two requests to the provider, 15 seconds each.</summary>
    private static readonly TimeSpan TurnLimit = TimeSpan.FromSeconds(40);

    /// <summary>Much longer than a change of the file takes.</summary>
    private static readonly TimeSpan ChangeLimit = TimeSpan.FromSeconds(5);

    private readonly string _dir;
    private readonly RefreshDelegate _refresh;
    private readonly TimeSpan _changeLimit;
    private readonly TimeProvider _clock;
    private string FilePath => Path.Combine(_dir, "credentials");

    /// <summary>
    /// Хранилище в каталоге <paramref name="dir"/>; <see langword="null"/> — каталог по
    /// умолчанию (<see cref="KoratConfigPaths.BaseDir"/>, то есть <c>~/.korat</c>).
    /// </summary>
    /// <param name="refresh">
    ///   Шов обновления. По умолчанию — настоящий обмен у провайдера, названного в самих
    ///   учётных данных. Тесты передают подделку, поэтому ни один тест не ходит в сеть.
    /// </param>
    /// <param name="changeLimit">How long a change waits for another one. Tests shorten it.</param>
    /// <param name="clock">Decides whether a token has expired.</param>
    public CredentialStore(string? dir = null, RefreshDelegate? refresh = null, TimeSpan? changeLimit = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _changeLimit = changeLimit ?? ChangeLimit;
        _dir = dir ?? KoratConfigPaths.BaseDir;
        _refresh = refresh ?? RefreshAtProviderAsync;
    }

    /// <summary>Есть ли вообще файл с учётными данными. Не читает и не обновляет его.</summary>
    public bool Exists => File.Exists(FilePath);

    /// <summary>
    /// Пишет учётные данные, создавая каталог при необходимости. На Unix каталог — 0700,
    /// файл — 0600. Запись атомарная: на Unix содержимое уходит во временный файл, уже
    /// ограниченный до 0600, и только потом переименовывается на место, так что пропуск
    /// ни мгновения не лежит с более широкими правами.
    /// </summary>
    public async Task SaveAsync(CliCredentials creds, CancellationToken ct = default)
    {
        KoratConfigPaths.EnsureDirSecure(_dir);
        using var change = await HoldFileAsync(ct);
        Write(creds);
    }

    private void Write(CliCredentials creds) => PrivateFile.Write(FilePath,
        JsonSerializer.Serialize(creds, KoratCliJsonContext.Default.CliCredentials), retryReplacement: true);

    /// <summary>
    /// For the moment of a change, and never while the provider is asked. A renewal compares and
    /// writes in one step this way, and no login or logout falls in between.
    /// </summary>
    /// <exception cref="IOException">
    /// Without the lock nobody changes the file. A logout that went on could be undone by a renewal
    /// that hangs right before its write, and the user would believe to be signed out.
    /// </exception>
    private async Task<FileStream> HoldFileAsync(CancellationToken ct = default) =>
        await LockAsync(FilePath + ".write.lock", _changeLimit, TimeSpan.FromMilliseconds(10), ct)
        ?? throw new IOException($"{FilePath} was not changed. Another korat process is changing it, or the folder " +
            "cannot be written. Try again, and stop other korat processes if this continues.");

    /// <summary>
    /// Читает учётные данные, обновляя пропуск, если тот истёк (или истечёт вот-вот) и есть
    /// чем обновлять. Обновлённый пропуск тут же сохраняется.
    ///
    /// Возвращает <see langword="null"/>, когда файла нет или он написан несовместимой
    /// версией CLI. Когда обновление не удалось, возвращаются прежние — истёкшие — данные:
    /// решение, что с этим делать, принимает команда. Молча стирать чужой файл из-за того,
    /// что провайдер сейчас недоступен, хранилище не вправе.
    /// </summary>
    public Task<CliCredentials?> LoadAsync(CancellationToken ct = default) => LoadAsync(DeviceFlowClient.ExpiryLeeway, ct);

    /// <summary>The same for a token that has to last for at least <paramref name="validFor"/>.</summary>
    public async Task<CliCredentials?> LoadAsync(TimeSpan validFor, CancellationToken ct = default)
    {
        var stored = await ReadForUseAsync(ct);
        if (stored is null)
            return null;

        if (!CanRefresh(stored, validFor))
            return stored;

        // A caller may stop waiting, for example because its connection broke. The renewal goes on:
        // the provider may already have replaced the refresh token, and the new one must reach the file.
        return await RenewAsync(stored, validFor).WaitAsync(ct);
    }

    private async Task<CliCredentials?> RenewAsync(CliCredentials? stored, TimeSpan validFor)
    {
        // A refresh token works once. The service, `korat up` and any other command can all find the
        // same expired sign-in at the same moment, and only one of them may renew it.
        using var turn = await LockAsync(FilePath + ".lock", TurnLimit, TimeSpan.FromMilliseconds(100));
        if (turn is null)
            return stored;
        stored = await ReadForUseAsync(default);
        if (stored is null || !CanRefresh(stored, validFor))
            return stored;

        var refreshed = await _refresh(stored, default);
        if (refreshed is null)
            return stored;

        // `korat login` and `korat logout` do not wait for the provider. What they did meanwhile counts.
        try
        {
            using var change = await HoldFileAsync();
            var latest = await ReadAsync(default);
            if (latest != stored)
                return latest;

            Write(refreshed);
            return refreshed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"warning: the renewed sign-in is not saved: {ex.Message} " +
                "Run `korat login` if the hub refuses this computer.");
            return stored;
        }
    }

    // Even a delete-sharing handle may keep Windows from replacing an open destination.
    // Leave a gap for a writer that has already taken its short change lock. Probe only:
    // holding a shared lock throughout the read could starve the writer one step earlier.
    // The writer's own final comparison uses ReadAsync directly, as does logout.
    private async Task<CliCredentials?> ReadForUseAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = FilePath + ".write.lock";
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(1250))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var probe = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    break;
                }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
                {
                    await Task.Delay(10, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // No lock yet, or a read-only installation. The data file decides.
                    break;
                }
            }
        }
        return await ReadAsync(ct);
    }

    private bool CanRefresh(CliCredentials creds, TimeSpan validFor) =>
        IsExpiring(creds, validFor, _clock) && !string.IsNullOrWhiteSpace(creds.RefreshToken);

    /// <summary>
    /// Null when another process holds the lock for too long, or when the directory cannot be
    /// written, so that a renewed sign-in could not be saved and would be lost.
    /// </summary>
    private static async Task<FileStream?> LockAsync(
        string path, TimeSpan limit, TimeSpan pause, CancellationToken ct = default)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < limit; await Task.Delay(pause, ct))
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process has it.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Removes the sign-in, and copies of it that an interrupted program has left.</summary>
    public async Task DeleteAsync()
    {
        if (!File.Exists(FilePath) && PrivateFile.Leftovers(FilePath).Length == 0)
            return;
        using var change = await HoldFileAsync();
        File.Delete(FilePath);
        PrivateFile.DeleteLeftovers(FilePath);
    }

    /// <summary>Истёк ли пропуск — с запасом, чтобы команда не осталась без него на середине.</summary>
    internal static bool IsExpiring(CliCredentials creds, TimeSpan validFor = default, TimeProvider? clock = null) =>
        creds.ExpiresAt - (clock ?? TimeProvider.System).GetUtcNow() <=
        (validFor > DeviceFlowClient.ExpiryLeeway ? validFor : DeviceFlowClient.ExpiryLeeway);

    /// <summary>
    /// То, что лежит в файле, без обновления истёкшего пропуска. Для выхода: обновлять пропуск
    /// ровно перед тем, как его выбросить, незачем.
    /// </summary>
    internal async Task<CliCredentials?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath))
            return null;

        WarnIfLoose();

        CliCredentials? creds;
        try
        {
            creds = JsonSerializer.Deserialize(
                await PrivateFile.ReadAllTextAsync(FilePath, ct),
                KoratCliJsonContext.Default.CliCredentials);
        }
        catch (JsonException)
        {
            Console.Error.WriteLine(
                $"warning: {FilePath} is not readable as credentials. Run `korat login`.");
            return null;
        }

        if (creds is null || string.IsNullOrWhiteSpace(creds.AccessToken))
        {
            // Так выглядит файл, написанный CLI до перехода на провайдера входа: поле с
            // пропуском там называлось иначе, и после разбора остаётся пустым. Это не
            // «сломанный файл», а «войди заново», и сказать надо именно это.
            Console.Error.WriteLine(
                $"warning: {FilePath} was written by an older CLI and no longer carries a usable token. " +
                "Run `korat login`.");
            return null;
        }

        return creds;
    }

    /// <summary>
    /// Обмен по умолчанию: сходить к провайдеру, названному в самих учётных данных. Свой
    /// <see cref="HttpClient"/> со сроком — обновление стоит на пути любой команды, и висеть
    /// на нём сто секунд по умолчанию BCL команда не должна.
    /// </summary>
    private static async Task<CliCredentials?> RefreshAtProviderAsync(CliCredentials creds, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var client = new DeviceFlowClient(http, issuer: creds.Issuer, output: TextWriter.Null);
            return await client.RefreshAsync(creds, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private void WarnIfLoose()
    {
        if (OperatingSystem.IsWindows())
            return;

        var mode = File.GetUnixFileMode(FilePath);
        if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
        {
            Console.Error.WriteLine(
                $"warning: {FilePath} is more permissive than 0600 (mode {mode}). " +
                $"Run: chmod 600 \"{FilePath}\"");
        }
    }
}
