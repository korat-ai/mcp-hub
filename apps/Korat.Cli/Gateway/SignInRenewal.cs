using Grpc.Core;
using Korat.Cli.Auth;

namespace Korat.Cli.Gateway;

/// <summary>
/// Keeps an open connection signed in. A token of the sign-in provider lives for hours, a
/// connection for weeks. The hub gets each renewed token over the open connection, so that no
/// session on it is cut. It ends a connection whose token has expired.
/// </summary>
internal static class SignInRenewal
{
    /// <summary>The first attempt comes this early, so that a provider that fails for some minutes cuts no session.</summary>
    private static readonly TimeSpan Lead = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>Short enough for several attempts within <see cref="Lead"/>.</summary>
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(2);

    /// <summary>A token that lives for less than twice the usual lead is renewed at half of its life, not all the time.</summary>
    internal static TimeSpan LeadFor(TimeSpan lifetime) => lifetime / 2 < Lead ? lifetime / 2 : Lead;

    /// <param name="presented">The sign-in that opened the connection.</param>
    /// <param name="report">Tells the user once that it does not work, and once that it works again.</param>
    public static async Task RunAsync(NodeGatewayConnection connection, CredentialStore store,
        CliCredentials? presented, Action<string> report, CancellationToken ct,
        TimeSpan? checkInterval = null, TimeSpan? firstLead = null)
    {
        // Without an issuer it is a token of the hub itself. That one lives for up to a year.
        if (presented?.Issuer is null || !connection.GatewayHello.AcceptsSignInRenewal) return;

        var known = presented; // what the hub has
        var lead = firstLead ?? LeadFor(known.ExpiresAt - DateTimeOffset.UtcNow);
        var usualPause = checkInterval ?? CheckInterval;
        var pause = usualPause;
        var failed = false;
        for (; ; await Task.Delay(pause, ct))
        {
            if (!CredentialStore.IsExpiring(known, lead)) continue;

            string? failure = null;
            try
            {
                // Asks the provider if no other command has done that yet.
                var current = await store.LoadAsync(lead, ct);
                if (current?.Issuer is null || !CloudOrigin.Same(current.CloudUrl, known.CloudUrl))
                    failure = "this computer is no longer signed in to this hub through the sign-in provider";
                else if (current.AccessToken == known.AccessToken)
                    failure = "the sign-in provider gave no new token";
                else if (await connection.RenewSignInAsync(current.AccessToken, ct))
                    (known, lead) = (current, LeadFor(current.ExpiresAt - DateTimeOffset.UtcNow));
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
                report($"Could not renew the sign-in: {failure}. Trying again. The hub ends the connection when " +
                    "the sign-in expires. Run `korat login` if this continues.");
            else if (failure is null && failed)
                report("The sign-in is renewed.");
            failed = failure is not null;
            pause = !failed ? usualPause : pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }
}
