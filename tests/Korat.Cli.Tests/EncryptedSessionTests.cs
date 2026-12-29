using System.Net;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Korat.Cli.Connector;
using Korat.Protocol;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Http;
using Got = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;
using Sent = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// End-to-end encryption against a hub that is an opponent: it reads, changes, repeats, drops and
/// invents messages. The publisher on the other side is honest.
/// </summary>
public sealed class EncryptedSessionTests : IAsyncLifetime
{
    private const string App = "claude";

    /// <summary>What a hub says to an app when its token has expired, and an older hub to every app.</summary>
    private const string NotRecognised = "Missing NodeId";

    private readonly string _home = Directory.CreateTempSubdirectory("korat-apps-").FullName;
    private readonly EncryptedPublisher _publisher = new();
    private readonly HttpClient _http = AppSignIn.CreateHttpClient();
    private FakeHub _hub = null!;
    private AppProfileStore _profiles = null!;
    private AppSignIn _signIn = null!;

    public async Task InitializeAsync()
    {
        _hub = await FakeHub.StartAsync();
        _hub.Answer = _publisher.Answer;
        _profiles = new AppProfileStore(Path.Combine(_home, "apps"));
        _signIn = new AppSignIn(_http, _profiles);
        SaveProfile(DateTimeOffset.UtcNow.AddHours(1));
    }

    public async Task DisposeAsync()
    {
        await _hub.DisposeAsync();
        _http.Dispose();
        _publisher.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Fact]
    public async Task The_hub_sees_neither_arguments_nor_results()
    {
        // The input arrives in several pieces, and only the last one gets an answer.
        _publisher.Server = piece => piece == "." ? ["the result is ", "a second secret"] : [];
        await using var session = await OpenAsync();
        // Larger than one message of the relay.
        var input = "my first secret " + new string('x', 5 * 1024 * 1024);
        await session.SendAsync(Encoding.UTF8.GetBytes(input), default);
        await session.SendAsync("."u8.ToArray(), default);

        Assert.Equal("the result is a second secret", await ReadAsync(session) + await ReadAsync(session));
        Assert.Equal(input + ".", string.Concat(_publisher.Input));
        Assert.True(_publisher.Input.Count > 2);
        Assert.NotEmpty(_publisher.SeenByHub);
        foreach (var message in _publisher.SeenByHub)
        {
            Assert.True(message.AsSpan().IndexOf("secret"u8) < 0);
            Assert.True(message.AsSpan().IndexOf("xxxxxxxx"u8) < 0);
        }
    }

    [Fact]
    public async Task Another_key_is_refused_and_named()
    {
        using var stranger = E2ePublisherIdentity.Create();
        ChangeAnswer(answer => EncryptedPublisher.SignAs(answer, stranger, _publisher.TranscriptOf(answer.SessionId), "files"));

        var refused = await Assert.ThrowsAsync<ConnectorException>(() => OpenAsync());

        Assert.True(refused.Final); // trying again could one day meet the right key and hide the attack
        Assert.Contains(_publisher.Key.Fingerprint, refused.Message);
        Assert.Contains(stranger.Fingerprint, refused.Message);
        AssertNothingWasSent();
    }

    [Theory]
    [InlineData("its own key for the encryption")]
    [InlineData("a session with another server")]
    [InlineData("the name of another server")]
    [InlineData("no identity")]
    [InlineData("no signature")]
    [InlineData("another confirmation")]
    [InlineData("an unknown version")]
    [InlineData("no encryption")]
    [InlineData("the end of the session")]
    public async Task A_hub_that_interferes_with_the_key_exchange_gets_no_session(string how)
    {
        ChangeAnswer(answer =>
        {
            switch (how)
            {
                case "its own key for the encryption":
                    using (var own = E2eHandshake.CreateEphemeral())
                        answer.PubKey = ByteString.CopyFrom(own.ExportSpki());
                    break;
                case "a session with another server":
                    EncryptedPublisher.SignAs(answer, _publisher.Key, _publisher.TranscriptOf(answer.SessionId), "shell");
                    break;
                case "the name of another server": answer.ServerName = "shell"; break;
                case "no identity": answer.IdentityKey = ByteString.Empty; break;
                case "no signature": answer.IdentitySignature = ByteString.Empty; break;
                case "another confirmation": answer.ConfirmTag = ByteString.CopyFrom(new byte[32]); break;
                case "an unknown version": answer.Version = 2; break;
            }
        }, answer => how switch
        {
            "no encryption" => new() { E2ENotSupported = new() { SessionId = answer.SessionId, Reason = "old" } },
            "the end of the session" => new() { CloseSession = new() { SessionId = answer.SessionId, Reason = "over" } },
            _ => new() { E2EKeyAnswer = answer },
        });

        // Also at the first contact, when any key would do.
        await Assert.ThrowsAsync<ConnectorException>(() => OpenAsync());
        await Assert.ThrowsAsync<ConnectorException>(() => OpenAsync(trustedKey: null));
        AssertNothingWasSent();
    }

    [Theory]
    [InlineData("in the open")]
    [InlineData("changed")]
    [InlineData("with another description")]
    [InlineData("twice")]
    [InlineData("without the middle")]
    [InlineData("in another order")]
    public async Task A_message_that_the_hub_touched_never_reaches_the_app(string how)
    {
        _publisher.Server = _ => ["the file is ", "not ", "deleted"];
        await using var session = await OpenAsync();
        _publisher.Relay = messages =>
        {
            if (messages is not [{ PayloadCase: Got.Frame }, _, _]) return messages;
            var (first, middle, last) = (messages[0], messages[1], messages[2]);
            switch (how)
            {
                case "in the open":
                    middle.Frame.Enc = 0;
                    middle.Frame.Ciphertext = ByteString.CopyFromUtf8("now ");
                    return messages;
                case "changed":
                    var bytes = middle.Frame.Ciphertext.ToByteArray();
                    bytes[^1] ^= 1;
                    middle.Frame.Ciphertext = ByteString.CopyFrom(bytes);
                    return messages;
                case "with another description":
                    middle.Frame.Meta.Kind = "error";
                    return messages;
                case "twice": return [first, first];
                case "without the middle": return [first, last];
                default: return [first, last, middle];
            }
        };
        await session.SendAsync("?"u8.ToArray(), default);

        Assert.Equal("the file is ", await ReadAsync(session));
        var refused = await Assert.ThrowsAsync<ConnectorException>(() => ReadAsync(session));
        Assert.Contains("interferes", refused.Message);
    }

    [Fact]
    public async Task Messages_of_another_session_are_ignored()
    {
        await using var session = await OpenAsync();
        _publisher.Relay = messages => messages.SelectMany(message => new GatewayToNodeMessage[]
        {
            new() { Frame = new() { SessionId = "other", Ciphertext = ByteString.CopyFromUtf8("injected") } },
            new() { CloseSession = new() { SessionId = "other" } },
            message,
        });
        await session.SendAsync("hello"u8.ToArray(), default);
        Assert.Equal("hello", await ReadAsync(session));
    }

    // ── Permission and sign-in ────────────────────────────────────────────────

    [Fact]
    public async Task While_the_owner_decides_the_same_request_is_asked_about_again()
    {
        var pending = true;
        _publisher.Relay = messages => messages.Select(message => message.PayloadCase == Got.SessionOpened && pending
            ? new() { AccessPending = new() { RequestId = message.SessionOpened.RequestId, AccessRequestId = "request-1" } }
            : message);
        var opener = new SessionOpener(_profiles, _signIn, "files", App, _publisher.Key.Fingerprint);

        var waiting = await Assert.ThrowsAsync<ConnectorException>(() => opener.OpenAsync(default));
        Assert.False(waiting.Final);
        Assert.Contains($"{_hub.CloudUrl}/app/approve/request-1", waiting.Message);
        pending = false;
        await using var session = await opener.OpenAsync(default);

        Assert.Equal(["", "request-1"], _publisher.Requests.Select(r => r.AccessRequestId));
        Assert.All(_publisher.Requests, r => Assert.Equal("files", r.ServerName));
    }

    [Fact]
    public async Task Without_a_trusted_key_nothing_is_opened()
    {
        var refused = await Assert.ThrowsAsync<ConnectorException>(
            () => new SessionOpener(_profiles, _signIn, "my files", App, publisherKey: null).OpenAsync(default));

        Assert.True(refused.Final);
        Assert.Contains("korat connect \"my files\" --agent claude --setup", refused.Message);
        Assert.Empty(_hub.Authorizations);
    }

    [Fact]
    public async Task Connectors_that_start_together_renew_the_sign_in_once()
    {
        SaveProfile(DateTimeOffset.UtcNow.AddMinutes(-1));
        var renewed = 0;
        _hub.Rest = async context =>
        {
            var form = await context.Request.ReadFormAsync();
            // Like the hub: a refresh token that comes twice ends the sign-in.
            if (form["refresh_token"] != $"refresh-{renewed}" || Interlocked.Increment(ref renewed) > 1)
                context.Response.StatusCode = 400;
            await context.Response.WriteAsJsonAsync(Tokens(1));
        };

        // Each with its own store, like separate processes.
        var profiles = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            new AppSignIn(_http, new AppProfileStore(Path.Combine(_home, "apps"))).GetAsync(App, null, default))));

        Assert.Equal(1, renewed);
        Assert.All(profiles, p => Assert.Equal("access-1", p.AccessToken));
        Assert.Equal("refresh-1", _profiles.Load(App)!.RefreshToken);
        Assert.Equal(_publisher.Key.Fingerprint, _profiles.Load(App)!.PublisherKeys["files"]);
    }

    [Theory]
    [InlineData("Invalid node auth token")]
    [InlineData(NotRecognised)]
    public async Task A_token_that_the_hub_refuses_is_renewed_once(string reason)
    {
        _hub.Rest = context => context.Response.WriteAsJsonAsync(Tokens(1));
        _hub.Answer = message =>
            message.PayloadCase == NodeToGatewayMessage.PayloadOneofCase.Hello && _hub.Authorizations.Last() != "Bearer access-1"
                ? [FakeHub.Deny(reason)]
                : _publisher.Answer(message);

        await using var session = await OpenAsync();

        Assert.Equal(["Bearer access-0", "Bearer access-1"], _hub.Authorizations);
    }

    [Fact]
    public async Task A_hub_that_never_recognises_the_app_may_be_too_old()
    {
        _hub.Rest = context => context.Response.WriteAsJsonAsync(Tokens(1));
        _hub.Answer = _ => [FakeHub.Deny(NotRecognised)];

        var refused = await Assert.ThrowsAsync<ConnectorException>(() => OpenAsync());

        Assert.Contains("check its version", refused.Message);
        Assert.Contains("--setup", refused.Message);
        Assert.Equal(["Bearer access-0", "Bearer access-1"], _hub.Authorizations);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task Only_a_hub_that_ended_the_sign_in_makes_the_connector_give_up(HttpStatusCode answer, bool ended)
    {
        SaveProfile(DateTimeOffset.UtcNow.AddMinutes(-1));
        _hub.Rest = context =>
        {
            context.Response.StatusCode = (int)answer;
            return context.Response.WriteAsJsonAsync(new { error = "invalid_grant" });
        };
        var refused = await Assert.ThrowsAsync<ConnectorException>(
            () => new SessionOpener(_profiles, _signIn, "files", App, null).OpenAsync(default));

        Assert.Equal(ended, refused.Final);
        Assert.Equal(ended, refused.Message.Contains("--setup"));
        Assert.Equal("refresh-0", _profiles.Load(App)!.RefreshToken);
    }

    /// <summary>gRPC reports it as a failed call when the first message has not left yet.</summary>
    [Fact]
    public async Task A_stop_before_the_first_message_is_sent_is_not_a_failure()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EncryptedSession.ConnectAsync(App, _signIn, stop.Token));
    }

    [Theory]
    [InlineData(Sent.Hello)]
    [InlineData(Sent.RequestSession)]
    [InlineData(Sent.E2EKeyOffer)]
    public async Task A_stop_while_the_hub_is_silent_is_not_a_failure(Sent unanswered)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hub.Answer = message =>
        {
            if (message.PayloadCase != unanswered) return _publisher.Answer(message);
            reached.TrySetResult();
            return [];
        };
        using var stop = new CancellationTokenSource();
        var opening = OpenAsync(stop.Token);
        await reached.Task.WaitAsync(FakeHub.Deadline);

        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(FakeHub.Deadline));
    }

    /// <summary>What notices a stop first differs from one moment to the next, so this one tries many.</summary>
    [Fact]
    public async Task A_stop_at_any_moment_of_the_opening_is_not_a_failure()
    {
        for (var moment = 0; moment < 300; moment++)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMicroseconds(moment * 50));
            try
            {
                await using var session = await OpenAsync(stop.Token).WaitAsync(FakeHub.Deadline);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [SkippableFact]
    public void Only_the_owner_of_the_computer_can_read_a_profile()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no Unix file mode");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_profiles.FilePath(App)));
    }

    [Theory]
    [InlineData("claude", true)]
    [InlineData("claude-2_b", true)]
    [InlineData("Claude", false)] // another file on Linux, the same one on a Mac
    [InlineData("../claude", false)]
    [InlineData("-claude", false)]
    [InlineData("", false)]
    public void The_name_of_an_app_is_a_safe_file_name(string name, bool valid) =>
        Assert.Equal(valid, AppProfileStore.IsValidName(name));

    // ── helpers ───────────────────────────────────────────────────────────────

    private Task<EncryptedSession> OpenAsync() => OpenAsync(_publisher.Key.Fingerprint);

    private async Task<EncryptedSession> OpenAsync(string? trustedKey)
    {
        var hub = await EncryptedSession.ConnectAsync(App, _signIn, default);
        try
        {
            var admission = await EncryptedSession.RequestAsync(hub, "files", null, default);
            return await EncryptedSession.EncryptAsync(hub, admission.SessionId!, "files", trustedKey, default);
        }
        catch
        {
            await hub.DisposeAsync();
            throw;
        }
    }

    /// <summary>As the connector does it.</summary>
    private Task<IServerSession> OpenAsync(CancellationToken stop) =>
        new SessionOpener(_profiles, _signIn, "files", App, publisherKey: null).OpenAsync(stop);

    private static async Task<string> ReadAsync(EncryptedSession session) =>
        Encoding.UTF8.GetString(await session.ReceiveAsync(default).WaitAsync(FakeHub.Deadline));

    private void ChangeAnswer(Action<E2eKeyAnswer> change, Func<E2eKeyAnswer, GatewayToNodeMessage>? replace = null) =>
        _publisher.Relay = messages => messages.Select(message =>
        {
            if (message.PayloadCase != Got.E2EKeyAnswer) return message;
            change(message.E2EKeyAnswer);
            return replace?.Invoke(message.E2EKeyAnswer) ?? message;
        });

    private void AssertNothingWasSent()
    {
        Assert.Empty(_publisher.Input);
        Assert.Equal(0, _publisher.FramesFromApp);
    }

    private static Dictionary<string, object> Tokens(int number) => new()
    {
        ["access_token"] = $"access-{number}", ["refresh_token"] = $"refresh-{number}", ["expires_in"] = 3600,
    };

    private void SaveProfile(DateTimeOffset expiresAt) => _profiles.Save(App, new AppProfile
    {
        HubUrl = _hub.CloudUrl, GatewayUrl = _hub.GrpcUrl, TokenEndpoint = _hub.CloudUrl + "/connect/token",
        ClientId = "client", RedirectUri = "http://127.0.0.1:1/callback",
        AccessToken = "access-0", RefreshToken = "refresh-0", ExpiresAt = expiresAt,
        PublisherKeys = { ["files"] = _publisher.Key.Fingerprint },
    });
}
