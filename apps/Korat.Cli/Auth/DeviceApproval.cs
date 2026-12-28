using System.Text.Json.Nodes;
using Korat.Cli.Util;

namespace Korat.Cli.Auth;

/// <summary>What a device endpoint answered. The payload is null when it was not a JSON object.</summary>
internal sealed record DeviceAnswer(bool Success, JsonObject? Payload)
{
    public static async Task<DeviceAnswer> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            // Protocol errors arrive in the body of a 4xx, so the body is always read.
            return new(response.IsSuccessStatusCode, await JsonNode.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct) as JsonObject);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(response.IsSuccessStatusCode, null); // a gateway's error page, or nothing at all
        }
    }
}

/// <summary>
/// The part of a device sign-in (RFC 8628) that is the same at a provider and at a hub: show the
/// code, open the browser and ask until the person has decided.
/// </summary>
internal sealed class DeviceApproval(
    TextWriter output,
    TimeProvider time,
    bool noBrowser,
    Func<TimeSpan, CancellationToken, Task> delay)
{
    /// <summary>
    /// RFC 8628 §3.2: <c>interval</c> is optional and the Korat provider leaves it out. Five seconds
    /// is the default of the same paragraph. Without it the loop would run with no pause at all.
    /// </summary>
    internal const int DefaultPollIntervalSeconds = 5;

    /// <summary>RFC 8628 §3.5: <c>slow_down</c> adds exactly this much to the pause.</summary>
    internal const int SlowDownIncrementSeconds = 5;

    /// <summary>For an answer without <c>expires_in</c>: the ten minutes that both sides use.</summary>
    private const int FallbackExpiresInSeconds = 600;

    /// <summary>Returns the token answer after the person has approved.</summary>
    /// <param name="device">The answer of the device endpoint.</param>
    /// <param name="ask">Asks the token endpoint about one device code.</param>
    /// <param name="refusedBy">Who is named when the code is refused, such as "The hub".</param>
    /// <exception cref="InvalidOperationException">The person declined, or the answer breaks the protocol.</exception>
    /// <exception cref="TimeoutException">The code expired before a decision.</exception>
    public async Task<JsonObject> WaitAsync(
        JsonObject device,
        Func<string, CancellationToken, Task<DeviceAnswer>> ask,
        string refusedBy,
        CancellationToken ct)
    {
        var deviceCode = Required(device, "device_code");
        var userCode = Required(device, "user_code");
        var verificationUri = Required(device, "verification_uri");
        var interval = TimeSpan.FromSeconds(device["interval"]?.GetValue<int>() ?? DefaultPollIntervalSeconds);
        var expiresIn = device["expires_in"]?.GetValue<int>() ?? FallbackExpiresInSeconds;

        await output.WriteLineAsync();
        await output.WriteLineAsync("  To authorize the CLI, open the following URL in your browser:");
        await output.WriteLineAsync($"    {verificationUri}");
        await output.WriteLineAsync();
        await output.WriteLineAsync($"  Then enter the code: {userCode}");
        await output.WriteLineAsync();

        // The system opens whatever it is given, a program too. Only web pages belong here.
        var page = device["verification_uri_complete"]?.GetValue<string>() ?? verificationUri;
        if (!noBrowser && CloudOrigin.TryParse(page, out var address))
            BrowserLauncher.TryOpen(address.AbsoluteUri);

        // One line before the loop: in CI and over ssh nothing else tells waiting from hanging.
        await output.WriteLineAsync("  Waiting for approval in your browser...");
        await output.WriteLineAsync();

        var deadline = time.GetUtcNow().AddSeconds(expiresIn);
        while (time.GetUtcNow() < deadline)
        {
            if (interval > TimeSpan.Zero)
                await delay(interval, ct);

            var answer = await ask(deviceCode, ct);
            if (answer.Success)
                return answer.Payload
                    ?? throw new InvalidOperationException($"{refusedBy} returned an empty token response.");

            // RFC 8628 §3.5. A person needs to hear something different for each: wait, wait
            // longer, you declined, start again.
            var error = answer.Payload?["error"]?.GetValue<string>() ?? "expired_token";
            switch (error)
            {
                case "authorization_pending":
                    break;

                case "slow_down":
                    interval += TimeSpan.FromSeconds(SlowDownIncrementSeconds);
                    break;

                case "access_denied":
                    throw new InvalidOperationException(
                        "Authorization denied. Run 'korat login' again if you change your mind.");

                case "expired_token":
                    throw new TimeoutException(
                        "The device code expired before it was approved. Run 'korat login' again.");

                default:
                    // The live provider answers 'invalid_grant' to a code it does not know. That is
                    // not "expired" and must not be reported as such.
                    var description = answer.Payload?["error_description"]?.GetValue<string>();
                    throw new InvalidOperationException(
                        $"{refusedBy} refused the device code ({error}"
                        + (description is null ? ")" : $": {description})")
                        + " Run 'korat login' again.");
            }
        }

        throw new TimeoutException(
            "The device code expired before the request was approved. Run 'korat login' again.");
    }

    private static string Required(JsonObject device, string field) =>
        device[field]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Device-code response missing '{field}'.");
}
