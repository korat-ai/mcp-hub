using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cli.Auth;

namespace Korat.Cli.Connector;

/// <summary>
/// Signs one app in at the hub, the way any MCP client does: it registers itself, the owner
/// agrees in a browser and picks the Space, and the app gets a token of its own (OAuth 2.1 with
/// PKCE and dynamic registration, MCP Authorization).
/// </summary>
internal sealed class AppSignIn(HttpClient http, AppProfileStore profiles)
{
    private const string Scope = "korat:mcp";
    private static readonly TimeSpan ExpiryLeeway = TimeSpan.FromSeconds(60);

    /// <summary>Redirects would hide the hub's answer about an unknown client.</summary>
    public static HttpClient CreateHttpClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// The app's profile with a token that the hub should accept. <paramref name="rejected"/> is a
    /// token that it did not: a new one is fetched, unless another process has already done so.
    /// </summary>
    public async Task<AppProfile> GetAsync(string app, string? rejected, CancellationToken ct)
    {
        using var _ = await profiles.LockAsync(app, ct);
        var profile = profiles.Load(app)
            ?? throw new SignInEndedException($"'{app}' is not signed in on this computer.");
        if (profile.AccessToken != rejected && profile.ExpiresAt - ExpiryLeeway > DateTimeOffset.UtcNow)
            return profile;

        // Not cancelled by the caller: the hub replaces the refresh token with its answer, and an
        // app that misses the answer has to be signed in again.
        var response = await PostTokenAsync(profile.TokenEndpoint, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = profile.RefreshToken,
            ["client_id"] = profile.ClientId,
        }, () => new SignInEndedException($"The sign-in of '{app}' has ended or was revoked."), CancellationToken.None);
        profile = WithTokens(profile, response);
        profiles.Save(app, profile);
        return profile;
    }

    /// <param name="open">Shows the address of the consent page to the person.</param>
    public async Task<AppProfile> SignInAsync(
        string app, string hubUrl, string gatewayUrl, Action<string> open, CancellationToken ct)
    {
        var hub = await DiscoverAsync(hubUrl, ct);
        var previous = profiles.Load(app) is { } saved && CloudOrigin.Same(saved.HubUrl, hubUrl) ? saved : null;

        // The registration is the app's identity at the hub, and permissions belong to it. Its
        // address contains the port, so it can be used again only while that port is free.
        var callback = previous is null ? null : LoopbackCallback.TryListenAgain(previous.RedirectUri);
        var clientId = callback is null ? null : previous!.ClientId;
        if (clientId is not null && !await IsRegisteredAsync(hub, clientId, callback!.RedirectUri, ct))
            clientId = null;
        callback ??= LoopbackCallback.Listen();
        using (callback)
        {
            clientId ??= await RegisterAsync(hub, app, callback.RedirectUri, ct);
            var state = Random();
            var verifier = Random();
            open(AuthorizeUrl(hub, clientId, callback.RedirectUri, state, verifier));
            var code = await callback.WaitForCodeAsync(state, ct);
            var response = await PostTokenAsync(hub.TokenEndpoint, new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = callback.RedirectUri,
                ["client_id"] = clientId,
                ["resource"] = hub.Resource,
            }, () => new ConnectorException("The hub did not accept the sign-in.", final: true), ct);

            using var _ = await profiles.LockAsync(app, ct);
            var profile = WithTokens(new AppProfile
            {
                HubUrl = hubUrl,
                GatewayUrl = gatewayUrl,
                TokenEndpoint = hub.TokenEndpoint,
                ClientId = clientId,
                RedirectUri = callback.RedirectUri,
                AccessToken = "",
                RefreshToken = "",
                ExpiresAt = default,
                PublisherKeys = previous?.PublisherKeys ?? [],
            }, response);
            profiles.Save(app, profile);
            return profile;
        }
    }

    // ── The hub's side ────────────────────────────────────────────────────────

    private sealed record Hub(string Resource, string AuthorizationEndpoint, string TokenEndpoint, string RegistrationEndpoint);

    private async Task<Hub> DiscoverAsync(string hubUrl, CancellationToken ct)
    {
        var origin = new Uri(hubUrl);
        var resource = await GetJsonAsync(new Uri(origin, "/.well-known/oauth-protected-resource/mcp"), ct);
        var address = Text(resource, "resource");
        if (!CloudOrigin.Same(address, hubUrl))
            throw new ConnectorException(
                $"The hub at {hubUrl} says that its address is {ConnectorException.Quote(address)}. Use that one with --cloud.", final: true);

        var issuer = (resource["authorization_servers"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
        var server = await GetJsonAsync(Endpoint(issuer.TrimEnd('/') + "/.well-known/oauth-authorization-server"), ct);
        return new Hub(address,
            Endpoint(Text(server, "authorization_endpoint")).AbsoluteUri,
            Endpoint(Text(server, "token_endpoint")).AbsoluteUri,
            Endpoint(Text(server, "registration_endpoint")).AbsoluteUri);

        // One of these opens in the browser and the others get secrets, so nothing but the web is
        // accepted, and nothing weaker than the address the person chose.
        Uri Endpoint(string value) =>
            CloudOrigin.TryParse(value, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp)
                ? uri
                : throw new ConnectorException($"The hub at {hubUrl} names an unusable sign-in address.", final: true);
    }

    private async Task<string> RegisterAsync(Hub hub, string app, string redirectUri, CancellationToken ct)
    {
        var body = new JsonObject
        {
            // The owner reads this on the consent page and in the list of connected apps.
            ["client_name"] = $"{app} ({Environment.MachineName})",
            ["redirect_uris"] = new JsonArray(JsonValue.Create(redirectUri)),
            ["grant_types"] = new JsonArray(JsonValue.Create("authorization_code"), JsonValue.Create("refresh_token")),
            ["response_types"] = new JsonArray(JsonValue.Create("code")),
            ["token_endpoint_auth_method"] = "none",
            ["scope"] = Scope,
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var (status, answer) = await SendAsync(new(HttpMethod.Post, hub.RegistrationEndpoint) { Content = content }, ct);
        return status == HttpStatusCode.Created && answer is not null
            ? Text(answer, "client_id")
            : throw new ConnectorException($"The hub did not register the app{Reason(status, answer)}.", final: true);
    }

    /// <summary>
    /// Whether the hub still knows the app. It forgets one whose access was revoked, and its page
    /// would then show an error to the person and never return here.
    /// </summary>
    private async Task<bool> IsRegisteredAsync(Hub hub, string clientId, string redirectUri, CancellationToken ct)
    {
        var (status, _) = await SendAsync(
            new(HttpMethod.Get, AuthorizeUrl(hub, clientId, redirectUri, Random(), Random())), ct);
        return status != HttpStatusCode.BadRequest;
    }

    private static string AuthorizeUrl(Hub hub, string clientId, string redirectUri, string state, string verifier) =>
        hub.AuthorizationEndpoint + (hub.AuthorizationEndpoint.Contains('?') ? "&" : "?") + string.Join('&',
            new (string Name, string Value)[]
            {
                ("response_type", "code"),
                ("client_id", clientId),
                ("redirect_uri", redirectUri),
                ("scope", Scope),
                ("resource", hub.Resource),
                ("state", state),
                ("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
                ("code_challenge_method", "S256"),
            }.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));

    private async Task<JsonObject> PostTokenAsync(
        string endpoint, Dictionary<string, string> form, Func<ConnectorException> refused, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        var (status, answer) = await SendAsync(new(HttpMethod.Post, endpoint) { Content = content }, ct);
        if (status == HttpStatusCode.OK && answer is not null) return answer;
        // The hub answers 400 when the grant is gone, and anything else when it is in trouble itself.
        throw status == HttpStatusCode.BadRequest
            ? refused()
            : new ConnectorException($"The hub could not sign the app in{Reason(status, answer)}.");
    }

    private async Task<JsonObject> GetJsonAsync(Uri address, CancellationToken ct)
    {
        var (status, answer) = await SendAsync(new(HttpMethod.Get, address), ct);
        return status == HttpStatusCode.OK && answer is not null
            ? answer
            : throw new ConnectorException($"{address} is not a Korat hub that apps can sign in to{Reason(status, answer)}.", final: true);
    }

    private async Task<(HttpStatusCode Status, JsonObject? Answer)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        {
            try
            {
                using var response = await http.SendAsync(request, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                try { return (response.StatusCode, JsonNode.Parse(body) as JsonObject); }
                catch (System.Text.Json.JsonException) { return (response.StatusCode, null); }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new ConnectorException($"Cannot reach {request.RequestUri!.GetLeftPart(UriPartial.Authority)}: {ex.Message}");
            }
        }
    }

    // ── Values ────────────────────────────────────────────────────────────────

    private static AppProfile WithTokens(AppProfile profile, JsonObject response) => profile with
    {
        AccessToken = Text(response, "access_token"),
        RefreshToken = Text(response, "refresh_token"),
        ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(
            response["expires_in"] is JsonValue value && value.TryGetValue<double>(out var seconds) ? seconds : 0),
    };

    private static string Text(JsonObject from, string name) =>
        from[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0
            ? text
            : throw new ConnectorException($"The hub's answer has no '{name}'.", final: true);

    private static string Reason(HttpStatusCode status, JsonObject? answer) =>
        $" (HTTP {(int)status}{(answer?["error"] is { } error ? $", {ConnectorException.Quote(error.ToString())}" : "")})";

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
