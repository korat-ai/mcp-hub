using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Korat.Cli.Auth;

/// <summary>
/// Sign-in at the hub itself, for a hub that has no sign-in provider. The hub issues the token, so
/// it can also revoke it. There is nothing to renew: the hub extends the token while it is used.
/// </summary>
/// <param name="http">Its base address is the hub.</param>
internal sealed class HubSignIn(HttpClient http)
{
    /// <summary>What every token of a hub starts with. A provider's token is a JWT.</summary>
    private const string TokenPrefix = "korat_cli_";

    /// <summary>An answer here only chooses the way in, so a silent hub must not cost a minute.</summary>
    private static readonly TimeSpan QuestionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A hub that took a request and went silent must not use up the time to approve.</summary>
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Whether the hub issued this token, and not a sign-in provider.</summary>
    public static bool Issued(CliCredentials credentials) =>
        credentials.AccessToken.StartsWith(TokenPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether the hub says that people sign in at the hub. False for one that names a provider, is
    /// too old to know the question or does not answer: that is how it worked before the question.
    /// </summary>
    public async Task<bool> AppliesAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(QuestionTimeout);
        try
        {
            using var response = await http.GetAsync("/api/auth/cli/sign-in", timeout.Token);
            var answer = await DeviceAnswer.ReadAsync(response, timeout.Token);
            return answer.Success && answer.Payload?["method"] is JsonValue method
                && method.TryGetValue<string>(out var name) && name == "hub";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <returns>
    /// The credentials, which end at the latest possible moment, and how long they may stay unused.
    /// </returns>
    public async Task<(CliCredentials Credentials, TimeSpan Unused)> LoginAsync(
        string cloudUrl, DeviceApproval approval, TimeProvider time, CancellationToken ct)
    {
        using var response = await http.PostAsync("/api/auth/cli/device-code", content: null, ct);
        if (await DeviceAnswer.ReadAsync(response, ct) is not { Success: true, Payload: { } device })
            throw new InvalidOperationException(
                $"The hub at {cloudUrl} did not start a sign-in (HTTP {(int)response.StatusCode}).");

        var token = await approval.WaitAsync(device, AskAsync, "The hub", ct);
        var value = token["cli_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Token response missing 'cli_token'.");
        var unused = TimeSpan.FromSeconds(token["expires_in"]?.GetValue<int>() ?? 0);
        var longest = token["max_expires_in"]?.GetValue<int>() is { } seconds ? TimeSpan.FromSeconds(seconds) : unused;

        return (new CliCredentials(
            AccessToken: value,
            Scope: token["scope"]?.GetValue<string>() ?? "full",
            ExpiresAt: time.GetUtcNow() + longest,
            CloudUrl: cloudUrl), unused);
    }

    /// <summary>
    /// Ends the token at the hub and closes what it opened. False when the hub did not confirm it.
    /// </summary>
    public async Task<bool> RevokeAsync(CliCredentials credentials, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/cli/revoke");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
            using var response = await http.SendAsync(request, ct);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<DeviceAnswer> AskAsync(string deviceCode, CancellationToken ct)
    {
        using var body = new StringContent(
            new JsonObject { ["device_code"] = deviceCode }.ToJsonString(), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PollTimeout);
        try
        {
            using var response = await http.PostAsync("/api/auth/cli/token", body, timeout.Token);
            if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                return await DeviceAnswer.ReadAsync(response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Handled like the other answers of a hub that is busy or restarting.
        }

        // The person may be deciding right now. Ask again until the code expires.
        return new(false, new JsonObject { ["error"] = "slow_down" });
    }
}
