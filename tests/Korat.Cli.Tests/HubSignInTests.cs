using System.Collections.Concurrent;
using System.Net;
using Korat.Cli.Auth;
using Korat.Cli.Commands;
using static Korat.Cli.Tests.LoginCommandTests;

namespace Korat.Cli.Tests;

/// <summary>`korat login` and `korat logout` with a hub that has no sign-in provider.</summary>
public sealed class HubSignInTests : IDisposable
{
    private const string Hub = "http://hub.example.test:5191";
    private const string Token = "korat_cli_secret";
    private readonly string _home = Directory.CreateTempSubdirectory("korat-hub-login-").FullName;
    private readonly StringWriter _output = new();
    private readonly ConcurrentQueue<HttpRequestMessage> _requests = new();
    private readonly List<TimeSpan> _pauses = [];
    private readonly CredentialStore _store;

    public HubSignInTests() => _store = new CredentialStore(_home, (_, _) => throw new InvalidOperationException("Nothing to renew."));

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public async Task A_hub_without_a_provider_signs_the_person_in_itself()
    {
        var polls = new Queue<Func<HttpResponseMessage>>([
            () => BadRequest(new { error = "authorization_pending" }),
            () => new(HttpStatusCode.BadGateway),
            () => new(HttpStatusCode.TooManyRequests),
            () => throw new HttpRequestException("refused"),
            () => throw new TaskCanceledException("took the request and went silent"),
        ]);
        await LoginAsync(path => path == "/api/auth/cli/token" && polls.TryDequeue(out var answer) ? answer() : null);

        var saved = await _store.LoadAsync();
        Assert.Equal((Token, "full", Hub), (saved!.AccessToken, saved.Scope, saved.CloudUrl));
        Assert.Null(saved.Issuer);
        Assert.Null(saved.RefreshToken);
        // The hub moves the nearer end forward with each use. Only the last one is final.
        Assert.Equal(365, (saved.ExpiresAt - DateTimeOffset.UtcNow).TotalDays, tolerance: 0.1);
        Assert.Equal(new Uri(Hub), new Uri(new LocalIdentityStore(ConfigPath).LoadOrCreate().CloudUrl));

        var printed = _output.ToString();
        Assert.Contains($"{Hub}/app/cli/authorize", printed);
        Assert.Contains("ABCD1234", printed);
        Assert.Contains("me@example.test", printed);
        Assert.Contains($"ends on {saved.ExpiresAt:yyyy-MM-dd}", printed);
        Assert.Contains("90 days without use", printed);
        Assert.DoesNotContain(Token, printed);
        // Waiting and a hub that restarts are not the end of the sign-in.
        Assert.Equal([5, 5, 10, 15, 20, 25], _pauses.Select(p => (int)p.TotalSeconds));
        Assert.All(_requests, r => Assert.Equal("hub.example.test", r.RequestUri!.Host));
    }

    [Theory]
    [InlineData("""{"method":"provider"}""", 200)]
    [InlineData("""{"method":7}""", 200)]
    [InlineData("[]", 200)]
    [InlineData("<html>the console</html>", 200)] // an older hub, or a proxy in front of it
    [InlineData("""{"method":"hub"}""", 404)]
    [InlineData(null, 0)] // cannot be reached
    public async Task Any_other_answer_leads_to_the_provider_as_before(string? body, int status)
    {
        // The provider is not part of this test, so the sign-in ends there.
        await Assert.ThrowsAsync<InvalidOperationException>(() => LoginAsync(path =>
            path != "/api/auth/cli/sign-in" ? null
            : body is null ? throw new HttpRequestException("refused")
            : new((HttpStatusCode)status) { Content = new StringContent(body) }));

        Assert.StartsWith(SsoSettings.ResolveIssuer(), _requests.Last().RequestUri!.ToString());
        Assert.DoesNotContain(_requests, r => r.RequestUri!.AbsolutePath == "/api/auth/cli/device-code");
        Assert.False(_store.Exists);
    }

    [Fact]
    public async Task A_provider_that_the_person_named_is_used_without_asking_the_hub()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => LoginAsync(issuer: "https://id.example.test/"));

        Assert.All(_requests, r => Assert.Equal("id.example.test", r.RequestUri!.Host));
    }

    [Theory]
    [InlineData("access_denied", "denied")]
    [InlineData("expired_token", "expired")]
    public async Task A_sign_in_that_was_not_approved_saves_nothing(string error, string said)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => LoginAsync(path =>
            path == "/api/auth/cli/token" ? BadRequest(new { error }) : null));

        Assert.Contains(said, failure.Message);
        Assert.False(_store.Exists);
    }

    [Fact]
    public async Task A_token_that_the_hub_does_not_accept_is_not_saved()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => LoginAsync(path =>
            path == "/api/auth/me" ? new(HttpStatusCode.Unauthorized) : null));

        Assert.Contains("operator", failure.Message);
        Assert.DoesNotContain("Sso:Issuer", failure.Message);
        Assert.False(_store.Exists);
    }

    [Fact]
    public async Task Signing_out_revokes_the_token_at_its_hub()
    {
        await SaveAsync();
        Assert.True(await LogoutAsync(_ => new(HttpStatusCode.OK)));

        var request = Assert.Single(_requests);
        Assert.Equal((HttpMethod.Post, Hub + "/api/auth/cli/revoke", "Bearer " + Token),
            (request.Method, request.RequestUri!.ToString(), request.Headers.Authorization!.ToString()));
        Assert.Contains("revoked", _output.ToString());
        Assert.False(_store.Exists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_that_could_not_be_revoked_is_reported_with_the_place_to_do_it(bool reachable)
    {
        await SaveAsync();
        Assert.False(await LogoutAsync(_ => reachable ? new(HttpStatusCode.TooManyRequests) : throw new HttpRequestException("refused")));

        Assert.Contains("may still be valid", _output.ToString());
        Assert.Contains($"{Hub}/app/account/cli", _output.ToString());
        Assert.DoesNotContain(Token, _output.ToString());
        Assert.False(_store.Exists);
    }

    [Fact]
    public async Task Doctor_names_the_hub_as_the_issuer()
    {
        await SaveAsync();
        await DoctorCommand.RunAsync(json: false, _store, new LocalIdentityStore(ConfigPath),
            new CallbackHandler(_ => new(HttpStatusCode.NotFound)), (_, _, _) => Task.FromResult(false), _output);

        Assert.Contains("issued by the hub", _output.ToString());
        Assert.DoesNotContain(Token, _output.ToString());
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private string ConfigPath => Path.Combine(_home, "config.json");

    private Task SaveAsync() => _store.SaveAsync(new CliCredentials(Token, "full", DateTimeOffset.UtcNow.AddDays(300), Hub));

    private Task<bool> LogoutAsync(Func<string, HttpResponseMessage> answer) =>
        LogoutCommand.ExecuteAsync(_store, _output, new CallbackHandler(request =>
        {
            _requests.Enqueue(request);
            return answer(request.RequestUri!.AbsolutePath);
        }));

    /// <summary>Signs in at a hub that approves, except where <paramref name="answer"/> says otherwise.</summary>
    private Task LoginAsync(Func<string, HttpResponseMessage?>? answer = null, string? issuer = null) =>
        LoginCommand.ExecuteAsync(Hub + "/", noBrowser: true, _store,
            new CallbackHandler(request =>
            {
                _requests.Enqueue(request);
                var path = request.RequestUri!.AbsolutePath;
                return answer?.Invoke(path) ?? path switch
                {
                    "/api/auth/cli/sign-in" => Json(new { method = "hub" }),
                    "/api/auth/cli/device-code" => Json(new
                    {
                        device_code = "device", user_code = "ABCD1234", interval = 5, expires_in = 600,
                        verification_uri = Hub + "/app/cli/authorize",
                    }),
                    "/api/auth/cli/token" => Json(new { cli_token = Token, scope = "full", expires_in = 90 * 86400, max_expires_in = 365 * 86400 }),
                    "/api/auth/me" => Json(new { email = "me@example.test" }),
                    _ => new(HttpStatusCode.NotFound),
                };
            }),
            _output, default, identityStore: new LocalIdentityStore(ConfigPath), issuerUrl: issuer,
            delay: (pause, _) => { _pauses.Add(pause); return Task.CompletedTask; });
}
