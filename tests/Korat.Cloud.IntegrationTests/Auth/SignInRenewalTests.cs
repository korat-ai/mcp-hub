using System.Collections.Concurrent;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;
using Payload = Korat.Relay.V1.GatewayToNodeMessage.PayloadOneofCase;

namespace Korat.Cloud.IntegrationTests.Auth;

/// <summary>
/// A runtime presents a new token of the sign-in provider on a stream that is already open. The
/// sessions on it go on, and nobody else can take the stream over that way.
/// </summary>
public sealed class SignInRenewalTests : IClassFixture<KoratIntegrationFixture>, IDisposable
{
    private readonly KoratIntegrationFixture _fixture;
    private readonly Provider _provider = new();
    private readonly WebApplicationFactory<Program> _hub;

    public SignInRenewalTests(KoratIntegrationFixture fixture)
    {
        _fixture = fixture;
        _hub = fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddSingleton<ISsoTokenValidator>(_provider)));
    }

    public void Dispose() => _hub.Dispose();

    [Fact]
    public async Task ASessionGoesOn_WhileItsRuntimeRenewsTheSignIn()
    {
        var user = await SeedAsync("me");
        _provider.Issue("first", "me");
        var (publisherNode, agentNode) = (NodeId.New(), NodeId.New());
        using var publisher = await ConnectAsync("first", "publisher", publisherNode);
        Assert.True(publisher.ResponseStream.Current.Hello.AcceptsSignInRenewal);
        using var agent = await ConnectAsync(await _fixture.IssueCliTokenAsync(user.UserId), "agent", agentNode);
        var session = await OpenSessionAsync(user, publisherNode, agentNode, agent);
        await CallAsync("before");

        // The first token expires, and the second one arrives on the same stream.
        _provider.Withdraw("first");
        _provider.Issue("second", "me");
        Assert.True(await RenewAsync(publisher, "second"));

        await CallAsync("after");

        async Task CallAsync(string text)
        {
            await agent.RequestStream.WriteAsync(new() { Frame = Frame("call " + text) });
            Assert.Equal("call " + text, (await NextAsync(publisher)).Frame.Ciphertext.ToStringUtf8());
            await publisher.RequestStream.WriteAsync(new() { Frame = Frame("answer " + text) });
            Assert.Equal("answer " + text, (await NextAsync(agent)).Frame.Ciphertext.ToStringUtf8());
        }

        RelayFrame Frame(string text) =>
            new() { SessionId = session, SequenceNumber = 1, Ciphertext = ByteString.CopyFromUtf8(text) };
    }

    [Theory]
    [InlineData("not a token")]
    [InlineData("the provider cannot be asked")]
    public async Task ATokenThatCannotBeVerified_ChangesNothing(string token)
    {
        await SeedAsync("me");
        _provider.Issue("first", "me");
        using var call = await ConnectAsync("first", "publisher", NodeId.New());

        Assert.False(await RenewAsync(call, token));

        await AssertAliveAsync(call);
        _provider.Issue("second", "me");
        Assert.True(await RenewAsync(call, "second"));
    }

    [Theory]
    [InlineData("somebody else")]
    [InlineData("somebody without an account here")]
    [InlineData("an account that was suspended")]
    public async Task AValidTokenThatIsNotForTheAccountOfTheStream_EndsIt(string whose)
    {
        var user = await SeedAsync("me");
        await SeedAsync("another");
        _provider.Issue("first", "me");
        using var call = await ConnectAsync("first", "publisher", NodeId.New());
        _provider.Issue("second", whose switch
        {
            "somebody else" => "another",
            "somebody without an account here" => "nobody",
            _ => "me",
        });
        if (whose == "an account that was suspended")
            await WithDbAsync(async db =>
            {
                var row = await db.Users.SingleAsync(u => u.Id == user.UserId);
                db.Entry(row).CurrentValues.SetValues(row with { Status = UserStatus.Suspended });
            });

        await SendAsync(call, "second");

        // Well before the hub would have checked the credential of the stream again.
        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(call));
    }

    [Theory]
    [InlineData("no renewal")]
    [InlineData("a renewal that cannot be verified")]
    [InlineData("a renewal that is still being checked")]
    public async Task WithoutANewSignIn_TheStreamEndsWhenTheOldOneExpires(string why)
    {
        await SeedAsync("me");
        var expires = DateTimeOffset.UtcNow.AddSeconds(4);
        _provider.Issue("first", "me", expires);
        using var call = await ConnectAsync("first", "publisher", NodeId.New());
        if (why == "a renewal that cannot be verified")
            Assert.False(await RenewAsync(call, "not a token"));
        if (why == "a renewal that is still being checked")
            await SendAsync(call, "the provider does not answer");
        else
            await AssertAliveAsync(call);

        // Well before the hub would have looked at the credential of the stream again.
        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(call));
        AssertNear(expires);
    }

    /// <summary>
    /// A node that reads nothing leaves a reply of the hub stuck on its way. The hub waits 20 seconds
    /// for such a node, but its access ends in time all the same.
    /// </summary>
    [Theory]
    [InlineData("its sign-in expires")]
    [InlineData("its CLI token is revoked")]
    public async Task WhileAReplyIsStuck_TheStreamStillEndsWithItsAccess(string how)
    {
        var user = await SeedAsync("me");
        using var hub = new SocketHub(_hub);
        var expires = DateTimeOffset.UtcNow.AddSeconds(12);
        _provider.Issue("first", "me", expires);
        var token = how == "its sign-in expires" ? "first" : await _fixture.IssueCliTokenAsync(user.UserId);
        var node = NodeId.New();
        using var call = await ConnectAsync(token, "publisher", node, hub.Client);

        // The hub handles one message after the other. So it stops reading once a reply is stuck,
        // and then the node's own messages get stuck as well.
        Task heartbeat;
        while (true)
        {
            heartbeat = call.RequestStream.WriteAsync(new() { Heartbeat = new() { NodeId = node.Value } });
            if (await Task.WhenAny(heartbeat, Task.Delay(TimeSpan.FromSeconds(2))) != heartbeat) break;
            await heartbeat;
        }
        Assert.InRange(DateTimeOffset.UtcNow, DateTimeOffset.MinValue, expires);

        if (how == "its CLI token is revoked")
        {
            expires = DateTimeOffset.UtcNow;
            using var scope = hub.Services.CreateScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<ICliTokenService>().RevokeAsync(token, default));
        }
        // The client learns of it because its own message fails. It has read nothing until here.
        var error = await Record.ExceptionAsync(() => heartbeat.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(error is RpcException or IOException, $"The stuck message ended with {error?.GetType().Name ?? "success"}.");
        AssertNear(expires);
        await SocketHub.EndedByTheHubAsync(call);
    }

    [Fact]
    public async Task ARenewedSignIn_CountsUntilItsOwnExpiry()
    {
        await SeedAsync("me");
        var expires = DateTimeOffset.UtcNow.AddSeconds(3);
        _provider.Issue("first", "me", expires);
        using var call = await ConnectAsync("first", "publisher", NodeId.New());
        _provider.Issue("second", "me", expires.AddSeconds(4));

        Assert.True(await RenewAsync(call, "second"));

        await Task.Delay(expires.AddSeconds(1) - DateTimeOffset.UtcNow);
        await AssertAliveAsync(call);
        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(call));
        AssertNear(expires.AddSeconds(4));
    }

    [Fact]
    public async Task AStreamOfACliToken_HasNothingToRenew()
    {
        var user = await SeedAsync("me");
        using var call = await ConnectAsync(await _fixture.IssueCliTokenAsync(user.UserId), "publisher", NodeId.New());
        Assert.False(call.ResponseStream.Current.Hello.AcceptsSignInRenewal);

        _provider.Issue("second", "me");
        Assert.False(await RenewAsync(call, "second"));

        await AssertAliveAsync(call);
    }

    [Fact]
    public async Task ANewSignIn_IsNoReplacementForTheHandshake()
    {
        await SeedAsync("me");
        _provider.Issue("first", "me");
        using var call = GrpcTestClient.Create(_hub).Connect(GrpcTestClient.BearerCallOptions("first"));

        await SendAsync(call, "first");

        Assert.Equal("Handshake required", (await NextAsync(call)).AccessDenied.Reason);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>An account that is linked to the person at the sign-in provider.</summary>
    private async Task<KoratIntegrationFixture.SeededUser> SeedAsync(string person)
    {
        var subject = _provider.Subject(person);
        var email = $"{subject}@example.com";
        var user = await _fixture.SeedUserAsync(email, "Renewal");
        await WithDbAsync(db =>
        {
            db.ExternalLogins.Add(new ExternalLogin
            {
                Id = Guid.NewGuid(), UserId = user.UserId, Provider = LoginProvider.KoratSso,
                ProviderUserId = subject, EmailAtLink = email, EmailVerified = true, LinkedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return user;
    }

    private async Task<string> OpenSessionAsync(KoratIntegrationFixture.SeededUser user, NodeId publisherNode, NodeId agentNode, Call agent)
    {
        var consumer = ConsumerId.New();
        var space = _fixture.ClusterClient.GetGrain<ISpaceGrain>(user.SpaceId);
        var server = (await space.PublishMcpServerAsync(publisherNode, "files", "echo", "x"))!;
        await _fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value)
            .RegisterAsync(new SpaceId(user.SpaceId), agentNode, "agent");
        var request = await space.CreateAccessRequestAsync(consumer, server.Id, agentNode);
        await space.ApproveAccessRequestAsync(request.Id, user.UserId);
        await agent.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "r", AgentClientId = consumer.Value, McpServerId = server.Id.Value }
        });
        return (await NextAsync(agent)).SessionOpened.SessionId;
    }

    private async Task<Call> ConnectAsync(string token, string kind, NodeId node,
        NodeGatewayService.NodeGatewayServiceClient? hub = null)
    {
        var call = (hub ?? GrpcTestClient.Create(_hub)).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new() { Hello = new() { NodeId = node.Value, DisplayName = kind, NodeKind = kind } });
        Assert.Equal(Payload.Hello, (await NextAsync(call)).PayloadCase);
        return call;
    }

    private static Task SendAsync(Call call, string token, string request = "") =>
        call.RequestStream.WriteAsync(new() { RenewSignIn = new() { AccessToken = token, RequestId = request } });

    private static async Task<bool> RenewAsync(Call call, string token)
    {
        var request = Guid.NewGuid().ToString("N");
        await SendAsync(call, token, request);
        var answer = await NextAsync(call);
        Assert.Equal(Payload.SignInRenewed, answer.PayloadCase);
        Assert.Equal(request, answer.SignInRenewed.RequestId);
        return answer.SignInRenewed.Accepted;
    }

    private static async Task AssertAliveAsync(Call call)
    {
        await call.RequestStream.WriteAsync(new() { Heartbeat = new() });
        Assert.Equal(Payload.HeartbeatAck, (await NextAsync(call)).PayloadCase);
    }

    private static async Task<GatewayToNodeMessage> NextAsync(Call call)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(await call.ResponseStream.MoveNext(timeout.Token), "the hub ended the stream");
        return call.ResponseStream.Current;
    }

    /// <summary>A timer counts whole milliseconds of another clock, so it may ring a little before the time.</summary>
    private static void AssertNear(DateTimeOffset time) =>
        Assert.InRange(DateTimeOffset.UtcNow, time.AddMilliseconds(-100), time.AddSeconds(5));

    private static async Task<StatusCode> EndAsync(Call call) =>
        (await Assert.ThrowsAsync<RpcException>(() =>
            call.ResponseStream.MoveNext(default).WaitAsync(TimeSpan.FromSeconds(10)))).StatusCode;

    private async Task WithDbAsync(Func<KoratDbContext, Task> act)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        await act(db);
        await db.SaveChangesAsync();
    }

    /// <summary>The sign-in provider: which tokens are valid now, and whose they are.</summary>
    internal sealed class Provider : ISsoTokenValidator
    {
        private readonly ConcurrentDictionary<string, SsoPrincipal> _tokens = new();

        // The tests of this class share a database.
        private readonly string _test = Guid.NewGuid().ToString("N");

        public bool Enabled => true;

        public string Subject(string person) => $"{person}-{_test}";

        public void Issue(string token, string person, DateTimeOffset? until = null) =>
            _tokens[token] = new(Subject(person), null, null, [], until ?? DateTimeOffset.UtcNow.AddHours(1));

        public void Withdraw(string token) => _tokens.TryRemove(token, out _);

        public async Task<SsoPrincipal?> ValidateAsync(string token, CancellationToken ct)
        {
            if (token == "the provider cannot be asked") throw new HttpRequestException("no answer");
            if (token == "the provider does not answer") await Task.Delay(Timeout.Infinite, ct);
            return _tokens.TryGetValue(token, out var person) && person.AcceptedUntil > DateTimeOffset.UtcNow
                ? person : null;
        }
    }
}
