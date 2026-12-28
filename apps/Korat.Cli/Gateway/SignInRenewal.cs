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
    /// <summary>
    /// The first attempt comes this early at most, so that a provider that fails for some minutes cuts
    /// no session. A token that lives for less than twice as long is renewed at half of its life, not
    /// all the time.
    /// </summary>
    private static readonly TimeSpan LongestLead = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ShortestPause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(2);

    /// <param name="presented">The sign-in that opened the connection.</param>
    /// <param name="report">Tells the user once that it does not work, and once that it works again.</param>
    public static async Task RunAsync(NodeGatewayConnection connection, CredentialStore store,
        CliCredentials? presented, Action<string> report, CancellationToken ct,
        TimeSpan? checkInterval = null, TimeProvider? clock = null)
    {
        // Without an issuer it is a token of the hub itself. That one lives for up to a year.
        if (presented?.Issuer is null || !connection.GatewayHello.AcceptsSignInRenewal) return;

        clock ??= TimeProvider.System;
        var known = presented; // what the hub has
        var lead = LeadNow();
        var usualPause = checkInterval ?? CheckInterval;
        var pause = usualPause;
        var failed = false;
        for (; ; await Task.Delay(pause, clock, ct))
        {
            if (!CredentialStore.IsExpiring(known, lead, clock)) continue;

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
                {
                    known = current;
                    lead = LeadNow();
                }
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
            pause = failed ? PauseAfterFailure(pause, Left()) : usualPause;
        }

        TimeSpan Left() => known.ExpiresAt - clock.GetUtcNow();
        TimeSpan LeadNow() => Shorter(Left() / 2, LongestLead);
    }

    /// <summary>
    /// Pauses grow, but never beyond half of the time that is left: the next attempt has to come, and
    /// be answered, before the hub ends the connection. After that moment they only grow.
    /// </summary>
    internal static TimeSpan PauseAfterFailure(TimeSpan previous, TimeSpan left)
    {
        var next = Shorter(previous * 2, LongestPause);
        if (left <= TimeSpan.Zero) return next;
        return Shorter(next, left / 2 > ShortestPause ? left / 2 : ShortestPause);
    }

    private static TimeSpan Shorter(TimeSpan one, TimeSpan other) => one < other ? one : other;
}
