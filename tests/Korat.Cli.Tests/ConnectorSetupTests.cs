using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Http;
using Got = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// `korat connect --setup` and what an app then starts, with the built executable. The test plays
/// the browser, the hub's sign-in and the owner.
/// </summary>
public sealed class ConnectorSetupTests : IAsyncLifetime
{
    private readonly KoratHome _home = new();
    private readonly EncryptedPublisher _publisher = new();
    private readonly HttpClient _browser = new();
    private readonly Dictionary<string, string> _registered = []; // redirect address by client id
    private FakeHub _hub = null!;
    private bool _allowed;
    private string? _codeChallenge;

    public async Task InitializeAsync()
    {
        _hub = await FakeHub.StartAsync();
        _hub.Answer = _publisher.Answer;
        _hub.Rest = SignInAsync;
        _publisher.Relay = messages => messages.Select(message => message.PayloadCase == Got.SessionOpened && !_allowed
            ? new() { AccessPending = new() { RequestId = message.SessionOpened.RequestId, AccessRequestId = "request-1" } }
            : message);
    }

    public async Task DisposeAsync()
    {
        await _home.DisposeAsync();
        await _hub.DisposeAsync();
        _browser.Dispose();
        _publisher.Dispose();
    }

    [Fact]
    public async Task After_the_setup_the_app_starts_the_connection_without_a_person()
    {
        var setup = Setup();
        var query = await ConsentPageAsync(setup);
        Assert.Equal(("korat:mcp", _hub.CloudUrl + "/mcp", "S256"),
            (query["scope"], query["resource"], query["code_challenge_method"]));

        // A page that only knows the port cannot end the sign-in.
        var stranger = await _browser.GetAsync(query["redirect_uri"] + "?code=stolen&state=guessed");
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
        await ReturnAsync(query);

        await setup.SaysAsync($"{_hub.CloudUrl}/app/approve/request-1");
        Assert.DoesNotContain("can now use", setup.Output);
        _allowed = true;
        Assert.True(await ExitAsync(setup) == 0, setup.Error);
        Assert.Contains(_publisher.Key.Fingerprint, setup.Output);
        Assert.Contains("compare the keys", setup.Output);

        // The printed entry is what the app starts.
        var entry = JsonDocument.Parse(setup.Output[setup.Output.IndexOf('{')..]).RootElement
            .GetProperty("mcpServers").GetProperty("files");
        Assert.Equal(KoratHome.BuiltExecutable("Korat.Cli"), entry.GetProperty("command").GetString());
        var app = _home.Start([.. entry.GetProperty("args").EnumerateArray().Select(a => a.GetString()!)]);
        await app.Process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping","params":"a secret"}""");
        await app.SaysAsync("a secret");
        app.Process.StandardInput.Close();
        Assert.Equal(0, await ExitAsync(app));

        Assert.Equal(["Bearer access", "Bearer access"], _hub.Authorizations);
        Assert.DoesNotContain(_publisher.SeenByHub, message => message.AsSpan().IndexOf("a secret"u8) >= 0);
    }

    [Fact]
    public async Task An_app_whose_access_was_revoked_registers_again_and_keeps_the_known_key()
    {
        _allowed = true;
        var first = Setup();
        await ReturnAsync(await ConsentPageAsync(first));
        Assert.True(await ExitAsync(first) == 0, first.Error);
        var clientId = Assert.Single(_registered).Key;

        // The hub forgets the app, and somebody else answers for the server.
        _registered.Clear();
        _hub.Answer = message => message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Hello
                && _registered.Count == 0 ? [FakeHub.Deny("revoked")] : _publisher.Answer(message);
        var known = _publisher.Key.Fingerprint;
        _publisher.Key = Korat.Protocol.E2ePublisherIdentity.Create();
        var second = Setup();
        await ReturnAsync(await ConsentPageAsync(second));

        Assert.Equal(1, await ExitAsync(second));
        Assert.NotEqual(clientId, Assert.Single(_registered).Key);
        Assert.Contains(known, second.Error);
        Assert.Contains(_publisher.Key.Fingerprint, second.Error);
    }

    [Fact]
    public async Task A_person_who_declines_ends_the_setup()
    {
        var setup = Setup();
        var query = await ConsentPageAsync(setup);
        await _browser.GetAsync($"{query["redirect_uri"]}?error=access_denied&state={query["state"]}");

        Assert.Equal(1, await ExitAsync(setup));
        Assert.Contains("declined", setup.Error);
        Assert.Empty(_hub.Authorizations);
    }

    public static TheoryData<string> WaysToUpdate => [.. MadeUpRelease.Ways];

    [SkippableTheory]
    [MemberData(nameof(WaysToUpdate))]
    public async Task An_app_and_a_setup_go_on_while_korat_is_updated(string way)
    {
        await using var release = await MadeUpRelease.StartAsync(_home);
        _allowed = true;
        var setup = Setup();
        await ReturnAsync(await ConsentPageAsync(setup));
        Assert.True(await ExitAsync(setup) == 0, setup.Error);
        var app = _home.Start("connect", "files", "--agent", "claude");
        await PingAsync("before");
        await _hub.NextConnectionAsync(); // the one of the setup
        var connection = await _hub.NextConnectionAsync();
        var waiting = Setup("cursor");
        var query = await ConsentPageAsync(waiting);

        var update = await release.UpdateAsync(way);

        Assert.True(update.ExitCode == 0, update.ToString());
        Assert.StartsWith($"korat {MadeUpRelease.NewVersion}+", (await _home.RunAsync("version")).Output);
        await PingAsync("after");
        connection.Drop();
        await _hub.NextConnectionAsync();
        await PingAsync("connected again");
        await ReturnAsync(query);
        Assert.True(await ExitAsync(waiting) == 0, waiting.Error);
        Assert.Contains(JsonEncodedText.Encode(_home.Program).ToString(), waiting.Output); // what the app is to start
        app.Process.StandardInput.Close();
        Assert.Equal(0, await ExitAsync(app));

        async Task PingAsync(string text)
        {
            await app.Process.StandardInput.WriteLineAsync($$"""{"jsonrpc":"2.0","id":"{{text}}","method":"ping"}""");
            await app.SaysAsync(text);
        }
    }

    // ── The person ────────────────────────────────────────────────────────────

    private RunningKorat Setup(string app = "claude") => _home.Start("connect", "files", "--agent", app, "--setup", "--no-browser",
        "--cloud", _hub.CloudUrl, "--grpc", _hub.GrpcUrl);

    /// <summary>Opens the address that the command printed, and returns what it asks for.</summary>
    private async Task<Dictionary<string, string>> ConsentPageAsync(RunningKorat setup)
    {
        await setup.SaysAsync("&code_challenge_method=S256");
        var query = HttpUtility.ParseQueryString(new Uri(Regex.Match(setup.Output, @"http\S+/authorize\?\S+").Value).Query);
        var asked = query.AllKeys.ToDictionary(name => name!, name => query[name]!);
        Assert.Equal(_registered[asked["client_id"]], asked["redirect_uri"]);
        _codeChallenge = asked["code_challenge"];
        return asked;
    }

    private async Task ReturnAsync(Dictionary<string, string> query) =>
        (await _browser.GetAsync($"{query["redirect_uri"]}?code=the-code&state={query["state"]}")).EnsureSuccessStatusCode();

    private static async Task<int> ExitAsync(RunningKorat korat)
    {
        await korat.Process.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        korat.Process.WaitForExit(); // drains the redirected output
        return korat.Process.ExitCode;
    }

    // ── The hub's sign-in ─────────────────────────────────────────────────────

    private async Task SignInAsync(HttpContext context)
    {
        var hub = _hub.CloudUrl;
        switch (context.Request.Path.Value)
        {
            case "/.well-known/oauth-protected-resource/mcp":
                await context.Response.WriteAsJsonAsync(new { resource = hub + "/mcp", authorization_servers = new[] { hub } });
                break;
            case "/.well-known/oauth-authorization-server":
                await context.Response.WriteAsJsonAsync(new
                {
                    authorization_endpoint = hub + "/authorize", token_endpoint = hub + "/token", registration_endpoint = hub + "/register",
                });
                break;
            case "/register":
                var app = (await JsonDocument.ParseAsync(context.Request.Body)).RootElement;
                Assert.Matches(@"^(claude|cursor) \(", app.GetProperty("client_name").GetString());
                var id = Guid.NewGuid().ToString("N");
                _registered[id] = app.GetProperty("redirect_uris")[0].GetString()!;
                context.Response.StatusCode = 201;
                await context.Response.WriteAsJsonAsync(new { client_id = id });
                break;
            case "/authorize":
                context.Response.StatusCode = _registered.ContainsKey(context.Request.Query["client_id"].ToString()) ? 200 : 400;
                break;
            case "/token":
                var form = await context.Request.ReadFormAsync();
                var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (form["code"] != "the-code" || challenge != _codeChallenge || !_registered.ContainsKey(form["client_id"].ToString()))
                    context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { access_token = "access", refresh_token = "refresh", expires_in = 3600 });
                break;
            default:
                context.Response.StatusCode = 404;
                break;
        }
    }
}
