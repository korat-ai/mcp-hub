using Grpc.Core;
using Korat.Cli.Auth;

namespace Korat.Cli.Gateway;

/// <summary>
/// Keeps an open connection signed in. A token of the sign-in provider lives for hours, a
/// connection for weeks. The hub gets each renewed token over the open connection, so that no
/// session on it is cut.
/// </summary>
internal static class SignInRenewal
{
    /// <summary>What a runtime that does this says in its hello.</summary>
    public const string Capability = "renew-sign-in";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>A provider that refuses for good is not asked twice a minute for days.</summary>
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(5);

    /// <param name="presented">The sign-in that opened the connection.</param>
    /// <param name="report">Tells the user once that it does not work, and once that it works again.</param>
    public static async Task RunAsync(NodeGatewayConnection connection, CredentialStore store,
        CliCredentials? presented, Action<string> report, CancellationToken ct, TimeSpan? checkInterval = null)
    {
        // Without an issuer it is a token of the hub itself. That one lives for up to a year.
        if (presented?.Issuer is null || !connection.GatewayHello.AcceptsSignInRenewal) return;

        var known = presented; // what the hub has
        var usualPause = checkInterval ?? CheckInterval;
        var pause = usualPause;
        var failed = false;
        for (; ; await Task.Delay(pause, ct))
        {
            if (!CredentialStore.IsExpiring(known)) continue;

            string? failure = null;
            try
            {
                // Asks the provider if no other command has done that yet.
                var current = await store.LoadAsync(ct);
                if (current?.Issuer is null || !CloudOrigin.Same(current.CloudUrl, known.CloudUrl))
                    failure = "this computer is no longer signed in to this hub through the sign-in provider";
                else if (current.AccessToken == known.AccessToken)
                    failure = "the sign-in provider gave no new token";
                else if (await connection.RenewSignInAsync(current.AccessToken, ct))
                    known = current;
                else
                    failure = "the hub could not verify the new token";
            }
            catch (Exception) when (connection.Disconnected.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return; // the heartbeat sees it as well, and the runtime reconnects
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failure = ex is RpcException rpc ? rpc.Status.Detail : ex.Message;
            }

            if (failure is not null && !failed)
                report($"Could not renew the sign-in: {failure}. Trying again. Run `korat login` if this continues.");
            else if (failure is null && failed)
                report("The sign-in is renewed.");
            failed = failure is not null;
            pause = !failed ? usualPause : pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }
}
