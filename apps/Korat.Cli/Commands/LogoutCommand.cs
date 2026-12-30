using System.CommandLine;
using Korat.Cli.Auth;

namespace Korat.Cli.Commands;

/// <summary>
/// <c>korat logout</c> — убирает пропуск с этой машины, а выданный самим хабом ещё и отзывает.
///
/// У провайдера входа конечной точки отзыва нет: в его документе discovery нет
/// <c>revocation_endpoint</c>, и отозвать выданный им пропуск отсюда нельзя вообще. Тогда
/// файл удаляется, и человеку прямо говорится, что пропуск действует до конца своего срока.
/// Закрывает доступ завершение сессии у провайдера; это делается там, а не отсюда.
///
/// Пропуск самого хаба (<see cref="HubSignIn"/>) живёт до года, поэтому просто забыть его
/// нельзя. Если хаб отзыв не подтвердил, команда так и говорит и завершается с ошибкой.
/// </summary>
public static class LogoutCommand
{
    public static Command Create()
    {
        var command = new Command("logout", "Sign out: remove the credentials from this machine and revoke a token that the hub issued");

        command.SetHandler(async () =>
        {
            try
            {
                if (!await ExecuteAsync(credentialStore: null, outputWriter: null))
                    Environment.ExitCode = 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Logout failed: {ex.Message}");
                Environment.ExitCode = 1;
            }
        });

        return command;
    }

    /// <summary>
    /// Testable core of the logout flow. Parameters with <see langword="null"/> defaults
    /// use real production objects; tests pass stubs via the override parameters.
    /// </summary>
    /// <returns>False when a token of the hub may still be valid.</returns>
    internal static async Task<bool> ExecuteAsync(
        CredentialStore? credentialStore,
        TextWriter? outputWriter,
        HttpMessageHandler? handlerOverride = null,
        CancellationToken ct = default)
    {
        var output = outputWriter ?? Console.Out;
        var store = credentialStore ?? new CredentialStore();

        if (!store.Exists)
        {
            // A login that was interrupted may have left its tokens beside the file.
            await store.DeleteAsync();
            await output.WriteLineAsync("Not logged in — no credentials found.");
            return true;
        }

        // Revoke first: a command that is interrupted in between can then be repeated.
        var creds = await store.ReadAsync(ct);
        var ofHub = creds is not null && HubSignIn.Issued(creds);
        var revoked = ofHub && await RevokeAsync(creds!, handlerOverride, ct);
        await store.DeleteAsync();

        await output.WriteLineAsync("Credentials removed from this machine.");
        if (!ofHub)
        {
            await output.WriteLineAsync(
                "Note: the access token itself is not revoked — it stays valid at the cloud until it " +
                "expires. To end the session everywhere, sign out at the sign-in provider.");
            return true;
        }

        await output.WriteLineAsync(revoked
            ? $"The token is revoked at {creds!.CloudUrl}."
            : $"{creds!.CloudUrl} did not confirm that the token is revoked, so it may still be valid. " +
              $"Revoke it at {creds.CloudUrl}/app/account/cli");
        return revoked;
    }

    private static async Task<bool> RevokeAsync(CliCredentials creds, HttpMessageHandler? handlerOverride, CancellationToken ct)
    {
        if (!CloudOrigin.TryParse(creds.CloudUrl, out var hub)) return false;
        using var http = new HttpClient(handlerOverride ?? new HttpClientHandler(), disposeHandler: handlerOverride is null)
        {
            BaseAddress = hub,
            Timeout = TimeSpan.FromSeconds(15),
        };
        return await new HubSignIn(http).RevokeAsync(creds, ct);
    }
}
