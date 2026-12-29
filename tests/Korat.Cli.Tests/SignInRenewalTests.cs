using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Grpc.Core;
using Korat.Cli.Auth;
using Korat.Cli.Gateway;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Http;
using Kind = Korat.Relay.V1.NodeToGatewayMessage.PayloadOneofCase;

namespace Korat.Cli.Tests;

/// <summary>
/// A token of the sign-in provider expires long before the connection that it opened. The runtime
/// renews it and hands the new one to the hub over that same connection.
/// </summary>
public sealed class SignInRenewalTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(20);
    private readonly string _directory = Directory.CreateTempSubdirectory("korat-renewal-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_runtime_hands_its_new_sign_in_to_the_hub_over_the_open_connection(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        var provider = new Provider(hub);
        AcceptRenewals(hub);
        // The command reads the sign-in twice until it is connected. The token that opens the
        // connection is about to expire, and the next one is not.
        provider.Lifetimes.Enqueue(TimeSpan.FromSeconds(30));
        provider.Lifetimes.Enqueue(TimeSpan.FromSeconds(30));
        await SignInAsync(hub, home);

        home.Start(command);

        var connection = await hub.NextConnectionAsync();
        Assert.Equal("Bearer access-2", connection.Authorization);
        Assert.Equal("access-3", (await connection.NextAsync(Kind.RenewSignIn)).RenewSignIn.AccessToken);
        Assert.True(connection.IsOpen);
        Assert.Single(hub.Authorizations);
        Assert.Equal("access-3", (await new CredentialStore(home.KoratDirectory).LoadAsync())!.AccessToken);
    }

    [Theory]
    [InlineData("service", "run")]
    [InlineData("up")]
    public async Task A_runtime_whose_sign_in_expired_comes_back_when_the_provider_does(params string[] command)
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        // Every token is about to expire, so every attempt to connect asks for the next one.
        var provider = new Provider(hub);
        for (var i = 0; i < 50; i++) provider.Lifetimes.Enqueue(TimeSpan.FromSeconds(30));
        await SignInAsync(hub, home);
        var korat = home.Start(command);
        var connection = await hub.NextConnectionAsync();

        provider.IsDown = true;
        hub.Answer = message => message.PayloadCase == Kind.Hello ? [FakeHub.Deny("Invalid node auth token")] : null;
        connection.Drop(StatusCode.Unauthenticated);
        await korat.SaysAsync("The gateway refused this runtime: Invalid node auth token. Run `korat login`");
        var refused = hub.Authorizations.Last();
        hub.Answer = _ => null;
        provider.IsDown = false;

        while ((connection = await hub.NextConnectionAsync()).Authorization == refused) { }
        Assert.False(korat.Process.HasExited);
    }

    [Fact]
    public async Task A_hub_that_cannot_check_a_token_for_a_moment_cuts_no_session()
    {
        // The token lives for four minutes. The hub ends the connection 30 seconds after that.
        var clock = new ManualTime();
        var start = clock.GetUtcNow();
        int Seconds() => (int)(clock.GetUtcNow() - start).TotalSeconds;
        await using var hub = await FakeHub.StartAsync();
        var attempts = new ConcurrentQueue<int>();
        AcceptRenewals(hub, _ =>
        {
            attempts.Enqueue(Seconds());
            return Seconds() >= 185;
        });
        var old = Expiring(hub) with { ExpiresAt = start.AddMinutes(4) };
        var store = new CredentialStore(_directory, (_, _) => Task.FromResult<CliCredentials?>(
            old with { AccessToken = "new", ExpiresAt = clock.GetUtcNow().AddMinutes(4) }), clock: clock);
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);
        var atHub = await hub.NextConnectionAsync();
        await CallAsync("before");
        var renewed = false;
        using var stop = new CancellationTokenSource();

        var renewal = SignInRenewal.RunAsync(connection, store, old,
            report => renewed |= report == "The sign-in is renewed.", stop.Token, clock: clock);
        for (var pause = await clock.NextPauseAsync(); !renewed; pause = await clock.NextPauseAsync())
        {
            clock.Pass(pause);
            if (Seconds() >= 270) atHub.Drop(StatusCode.Unauthenticated);
        }

        await CallAsync("after");
        Assert.Equal([120, 180, 210], attempts);
        Assert.Single(hub.Authorizations);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);

        async Task CallAsync(string text)
        {
            await atHub.SendFrameAsync("session", "notes", "call " + text);
            var call = await connection.IncomingMessages.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline);
            Assert.Equal("call " + text, call.Frame.Ciphertext.ToStringUtf8());
            await connection.SendFrameAsync("session", Encoding.UTF8.GetBytes("answer " + text), 1, "server_to_client");
            Assert.Equal("answer " + text, await atHub.ReadUntilAsync("session", text));
        }
    }

    [Fact]
    public async Task It_starts_long_before_the_token_expires_and_asks_a_provider_that_refuses_only_now_and_then()
    {
        var clock = new ManualTime();
        var start = clock.GetUtcNow();
        await using var hub = await FakeHub.StartAsync();
        AcceptRenewals(hub);
        var attempts = new List<TimeSpan>();
        var old = Expiring(hub) with { ExpiresAt = start.AddHours(1) };
        var store = new CredentialStore(_directory, (_, _) =>
        {
            attempts.Add(clock.GetUtcNow() - start);
            return Task.FromResult<CliCredentials?>(null);
        }, clock: clock);
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);
        using var stop = new CancellationTokenSource();

        var renewal = SignInRenewal.RunAsync(connection, store, old, _ => { }, stop.Token, clock: clock);
        while (clock.GetUtcNow() < start.AddHours(2)) clock.Pass(await clock.NextPauseAsync());
        await clock.NextPauseAsync();

        Assert.Equal(TimeSpan.FromMinutes(45), attempts[0]);
        Assert.InRange(attempts.Last(at => at < TimeSpan.FromHours(1)), TimeSpan.FromMinutes(59.9), TimeSpan.FromHours(1));
        Assert.All(attempts.Zip(attempts.Skip(1), (one, next) => next - one),
            pause => Assert.InRange(pause, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2)));
        // About every two minutes, and a few more right before the token expired.
        Assert.InRange(attempts.Count, 35, 50);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);
    }

    [Fact]
    public async Task Two_processes_that_find_the_same_expired_sign_in_renew_it_once()
    {
        await using var hub = await FakeHub.StartAsync();
        await using var home = new KoratHome();
        var provider = new Provider(hub) { Pause = TimeSpan.FromSeconds(2) };
        await SignInAsync(hub, home);

        home.Start("up");
        home.Start("service", "run");

        // The provider accepts a refresh token once. A second request would have failed.
        Assert.Equal("Bearer access-1", (await hub.NextConnectionAsync()).Authorization);
        Assert.Equal("Bearer access-1", (await hub.NextConnectionAsync()).Authorization);
        Assert.Equal(["refresh-0"], provider.Presented);
    }

    [Fact]
    public async Task It_tries_again_until_the_hub_has_the_new_sign_in_and_says_so_once()
    {
        await using var hub = await FakeHub.StartAsync();
        var renewals = 0;
        AcceptRenewals(hub, _ => ++renewals > 2);
        var asked = 0;
        var store = new CredentialStore(_directory, (old, _) => Task.FromResult<CliCredentials?>(++asked > 2
            ? old with { AccessToken = "new", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }
            : null));
        var old = Expiring(hub);
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);
        var reports = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();

        var renewal = SignInRenewal.RunAsync(connection, store, old, reports.Enqueue, stop.Token, Soon);

        for (var waited = 0; reports.Count < 2 && waited < 200; waited++) await Task.Delay(50);
        await Task.Delay(200);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);
        Assert.Collection(reports,
            report => Assert.Contains("gave no new token", report),
            report => Assert.Equal("The sign-in is renewed.", report));
        Assert.Equal((3, 3), (asked, renewals));
    }

    [Fact]
    public async Task Without_an_answer_it_tries_again_and_a_late_one_does_not_count()
    {
        await using var hub = await FakeHub.StartAsync();
        var asked = new ConcurrentQueue<RenewSignIn>();
        AcceptRenewals(hub);
        var accept = hub.Answer;
        hub.Answer = message =>
        {
            if (message.PayloadCase != Kind.RenewSignIn) return accept(message);
            asked.Enqueue(message.RenewSignIn);
            return asked.Count switch
            {
                1 => [], // too late for the runtime
                2 => [Answered(asked.First(), true), Answered(message.RenewSignIn, false)],
                _ => [Answered(message.RenewSignIn, true)],
            };
        };
        var old = Expiring(hub);
        var store = new CredentialStore(_directory, (_, _) => Task.FromResult<CliCredentials?>(
            old with { AccessToken = "new", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }));
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old,
            timeouts: GatewayTimeouts.Default with { Heartbeat = TimeSpan.FromSeconds(1) });
        var reports = Channel.CreateUnbounded<string>();
        using var stop = new CancellationTokenSource();

        var renewal = SignInRenewal.RunAsync(connection, store, old, text => reports.Writer.TryWrite(text), stop.Token, Soon);

        Assert.Contains("did not answer", await reports.Reader.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline));
        await connection.SendHeartbeatAsync(); // the connection itself is fine
        Assert.Equal("The sign-in is renewed.", await reports.Reader.ReadAsync().AsTask().WaitAsync(FakeHub.Deadline));
        await Task.Delay(200);
        Assert.Equal(["new", "new", "new"], asked.Select(renew => renew.AccessToken));
        Assert.Equal(3, asked.Select(renew => renew.RequestId).Distinct().Count());
        await connection.SendHeartbeatAsync();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);
    }

    [Fact]
    public async Task With_the_connection_it_ends_without_a_report()
    {
        await using var hub = await FakeHub.StartAsync();
        AcceptRenewals(hub);
        var old = Expiring(hub);
        var store = new CredentialStore(_directory, (_, _) => Task.FromResult<CliCredentials?>(
            old with { AccessToken = "new", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }));
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);
        (await hub.NextConnectionAsync()).Drop();
        await Task.Delay(Timeout.Infinite, connection.Disconnected).ContinueWith(_ => { }).WaitAsync(FakeHub.Deadline);

        await SignInRenewal.RunAsync(connection, store, old, Assert.Fail, default, Soon).WaitAsync(FakeHub.Deadline);
    }

    [Theory]
    [InlineData("an older hub")]
    [InlineData("a token of the hub itself")]
    public async Task Without_need_it_neither_asks_the_provider_nor_tells_the_hub(string why)
    {
        await using var hub = await FakeHub.StartAsync();
        if (why != "an older hub") AcceptRenewals(hub);
        var store = new CredentialStore(_directory,
            (_, _) => throw new InvalidOperationException("The provider was asked."));
        var old = Expiring(hub);
        if (why != "an older hub") old = old with { Issuer = null };
        await store.SaveAsync(old);
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);

        // Ends at once, because nothing will ever need to be renewed on this connection.
        await SignInRenewal.RunAsync(connection, store, old, Assert.Fail, default, Soon).WaitAsync(FakeHub.Deadline);
    }

    [Fact]
    public async Task A_sign_in_to_another_hub_is_not_sent_to_this_one()
    {
        await using var hub = await FakeHub.StartAsync();
        AcceptRenewals(hub, _ => throw new InvalidOperationException("The hub got a token of another hub."));
        var old = Expiring(hub);
        var store = new CredentialStore(_directory, (_, _) => Task.FromResult<CliCredentials?>(null));
        await store.SaveAsync(old with
        {
            AccessToken = "of another hub", CloudUrl = "https://another.example", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await using var connection = await NodeGatewayConnection.ConnectAsync(hub.Identity(), "node", default, old);
        var reported = new TaskCompletionSource<string>();
        using var stop = new CancellationTokenSource();

        var renewal = SignInRenewal.RunAsync(connection, store, old, text => reported.TrySetResult(text), stop.Token, Soon);

        Assert.Contains("no longer signed in to this hub", await reported.Task.WaitAsync(FakeHub.Deadline));
        await connection.SendHeartbeatAsync();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static void AcceptRenewals(FakeHub hub, Func<string, bool>? accept = null) =>
        hub.Answer = message => message.PayloadCase switch
        {
            Kind.Hello => [new() { Hello = new() { GatewayId = "gateway", ConnectionId = "connection", AcceptsSignInRenewal = true } }],
            Kind.RenewSignIn => [Answered(message.RenewSignIn, accept?.Invoke(message.RenewSignIn.AccessToken) ?? true)],
            _ => null,
        };

    private static GatewayToNodeMessage Answered(RenewSignIn renewal, bool accepted) =>
        new() { SignInRenewed = new() { Accepted = accepted, RequestId = renewal.RequestId } };

    private static CliCredentials Expiring(FakeHub hub) =>
        new("access-0", "openid", DateTimeOffset.UtcNow, hub.CloudUrl, "refresh-0", hub.CloudUrl + "/");

    private static async Task SignInAsync(FakeHub hub, KoratHome home)
    {
        await new CredentialStore(home.KoratDirectory).SaveAsync(Expiring(hub));
        home.Config.Save(hub.Identity());
    }

    /// <summary>A sign-in provider that accepts every refresh token once and gives the next one with the answer.</summary>
    private sealed class Provider
    {
        private int _issued;

        public Provider(FakeHub hub) => hub.Rest = async context =>
        {
            if (context.Request.Path == "/.well-known/openid-configuration")
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    token_endpoint = hub.CloudUrl + "/token",
                    device_authorization_endpoint = hub.CloudUrl + "/device",
                });
                return;
            }
            if (context.Request.Path != "/token")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (IsDown)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            var token = (await context.Request.ReadFormAsync())["refresh_token"].ToString();
            Presented.Enqueue(token);
            await Task.Delay(Pause);
            if (token != $"refresh-{_issued}")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = "invalid_grant" });
                return;
            }
            var number = ++_issued;
            await context.Response.WriteAsJsonAsync(new
            {
                access_token = $"access-{number}",
                refresh_token = $"refresh-{number}",
                expires_in = (int)(Lifetimes.TryDequeue(out var lifetime) ? lifetime : TimeSpan.FromHours(1)).TotalSeconds,
            });
        };

        public bool IsDown { get; set; }
        public TimeSpan Pause { get; init; }
        public ConcurrentQueue<TimeSpan> Lifetimes { get; } = new();
        public ConcurrentQueue<string> Presented { get; } = new();
    }
}
