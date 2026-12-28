using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Call = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;

namespace Korat.Cloud.IntegrationTests.Auth;

/// <summary>
/// Revoking a credential must end everything it opened, and a CLI token must not be able to turn
/// itself into a credential that survives its own revocation.
/// </summary>
public sealed class CredentialRevocationTests(KoratIntegrationFixture fixture)
    : IClassFixture<KoratIntegrationFixture>
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RevokingOneToken_EndsItsOpenStreams_AndNoOthers()
    {
        var user = await SeedAsync();
        var revoked = await fixture.IssueCliTokenAsync(user);
        var kept = await fixture.IssueCliTokenAsync(user);
        using var runtime = await ConnectAsync(fixture.Factory, revoked, "publisher");
        using var agent = await ConnectAsync(fixture.Factory, revoked, "agent");
        using var other = await ConnectAsync(fixture.Factory, kept, "publisher");
        using var http = await fixture.CreateAuthenticatedClientAsync(user);

        var id = await TokenIdAsync(revoked);
        Assert.Equal(HttpStatusCode.NoContent,
            (await http.PostAsync($"/api/cli/tokens/{id}/revoke", null)).StatusCode);

        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(runtime));
        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(agent));
        await AssertAliveAsync(other);
    }

    [Fact]
    public async Task RevokingAllTokens_EndsEveryStreamOfThatUserOnly()
    {
        var user = await SeedAsync();
        using var first = await ConnectAsync(fixture.Factory, await fixture.IssueCliTokenAsync(user), "publisher");
        using var second = await ConnectAsync(fixture.Factory, await fixture.IssueCliTokenAsync(user), "agent");
        using var stranger = await ConnectAsync(
            fixture.Factory, await fixture.IssueCliTokenAsync(await SeedAsync()), "publisher");
        using var http = await fixture.CreateAuthenticatedClientAsync(user);

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/api/auth/cli/revoke-all", null)).StatusCode);

        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(first));
        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(second));
        await AssertAliveAsync(stranger);
    }

    [Theory]
    [InlineData("token revoked on another instance")]
    [InlineData("token expired")]
    [InlineData("account suspended")]
    public async Task CredentialLostWithoutThisInstanceBeingTold_EndsTheStreamAtTheNextRecheck(string how)
    {
        await using var factory = fixture.Factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions
                .AddInMemoryCollection(c, new Dictionary<string, string?>
                {
                    ["Korat:Cloud:CredentialRecheckSeconds"] = "0.2",
                })));
        var user = await SeedAsync();
        var token = await fixture.IssueCliTokenAsync(user);
        using var runtime = await ConnectAsync(factory, token, "publisher");
        await Task.Delay(500);
        await AssertAliveAsync(runtime);

        var id = await TokenIdAsync(token);
        await WithDbAsync(async db =>
        {
            if (how == "account suspended")
            {
                var row = await db.Users.SingleAsync(u => u.Id == user);
                db.Entry(row).CurrentValues.SetValues(row with { Status = UserStatus.Suspended });
            }
            else
            {
                var row = await db.CliTokens.SingleAsync(t => t.Id == id);
                db.Entry(row).CurrentValues.SetValues(how == "token expired"
                    ? row with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
                    : row with { RevokedAt = DateTimeOffset.UtcNow });
            }
        });

        Assert.Equal(StatusCode.Unauthenticated, await EndAsync(runtime));
    }

    [Fact]
    public async Task FullScopeCliToken_CannotCreateACredentialThatOutlivesIt()
    {
        var user = await SeedAsync();
        using var cli = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, HandleCookies = false,
        });
        cli.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await fixture.IssueCliTokenAsync(user));
        fixture.AttachAntiforgeryTokens(cli);

        // Another token.
        var code = await (await cli.PostAsync("/api/auth/cli/device-code", null))
            .Content.ReadFromJsonAsync<JsonElement>();
        var body = new { user_code = code.GetProperty("user_code").GetString() };
        Assert.Equal(HttpStatusCode.Forbidden, (await cli.PostAsJsonAsync("/api/auth/cli/approve", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cli.PostAsJsonAsync("/api/auth/cli/deny", body)).StatusCode);
        var poll = await (await cli.PostAsJsonAsync("/api/auth/cli/token",
            new { device_code = code.GetProperty("device_code").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("authorization_pending", poll.GetProperty("error").GetString());

        // Another address for the account.
        Assert.Equal(HttpStatusCode.Forbidden, (await cli.PostAsJsonAsync("/api/auth/email/change",
            new { newEmail = $"thief-{Guid.NewGuid():N}@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cli.PostAsJsonAsync("/api/auth/email/change/confirm",
            new { token = "anything" })).StatusCode);

        // Another sign-in method.
        using var scope = fixture.Factory.Services.CreateScope();
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        ctx.Request.Headers.Authorization = cli.DefaultRequestHeaders.Authorization!.ToString();
        var subject = $"thief-{Guid.NewGuid():N}";
        await scope.ServiceProvider.GetRequiredService<CanonicalSigninHandler>().LinkAsync(ctx,
            new CanonicalSigninRequest(LoginProvider.GitHub, subject, "thief@example.com", true, "Thief", "/app/"),
            user.Value, default);
        await WithDbAsync(async db =>
            Assert.False(await db.ExternalLogins.AnyAsync(l => l.ProviderUserId == subject)));
    }

    [Fact]
    public async Task SessionList_NamesSessionsWithoutHandingThemOver()
    {
        var user = await SeedAsync();
        var victim = await CreateSessionAsync(user, "laptop");
        using var cli = fixture.Factory.CreateClient();
        cli.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await fixture.IssueCliTokenAsync(user));

        var listed = (await cli.GetFromJsonAsync<JsonElement>("/api/auth/sessions")).EnumerateArray()
            .Single(s => s.GetProperty("userAgent").GetString() == "laptop").GetProperty("id").GetGuid();

        Assert.NotEqual(victim, listed);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeWithSessionAsync(listed));
        Assert.Equal(HttpStatusCode.OK, await MeWithSessionAsync(victim));

        // The listed name is what the console sends back to revoke it. A stranger cannot use it.
        using var stranger = await fixture.CreateAuthenticatedClientAsync(await SeedAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await stranger.PostAsync($"/api/auth/sessions/{listed}/revoke", null)).StatusCode);
        using var owner = await fixture.CreateAuthenticatedClientAsync(user);
        Assert.Equal(HttpStatusCode.NoContent,
            (await owner.PostAsync($"/api/auth/sessions/{listed}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeWithSessionAsync(victim));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private async Task<UserId> SeedAsync() =>
        (await fixture.SeedUserAsync($"revocation-{Guid.NewGuid():N}@example.com", "Revocation")).UserId;

    private async Task<Guid> CreateSessionAsync(UserId user, string agent)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ISessionService>()
            .CreateAsync(user, agent, "127.0.0.1", default)).Id;
    }

    private async Task<HttpStatusCode> MeWithSessionAsync(Guid session)
    {
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{CanonicalSigninHandler.SessionCookieName}={session:N}");
        return (await client.GetAsync("/api/auth/me")).StatusCode;
    }

    private async Task<Guid> TokenIdAsync(string token)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ICliTokenService>().GetTokenIdAsync(token, default))!.Value;
    }

    private async Task WithDbAsync(Func<KoratDbContext, Task> act)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        await act(db);
        await db.SaveChangesAsync();
    }

    private static async Task<Call> ConnectAsync(WebApplicationFactory<Program> factory, string token, string kind)
    {
        var call = GrpcTestClient.Create(factory).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new NodeToGatewayMessage
        {
            Hello = new NodeHello { NodeId = NodeId.New().Value, DisplayName = kind, NodeKind = kind }
        });
        Assert.True(await call.ResponseStream.MoveNext(default).WaitAsync(Limit));
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.Hello, call.ResponseStream.Current.PayloadCase);
        return call;
    }

    private static async Task AssertAliveAsync(Call call)
    {
        await call.RequestStream.WriteAsync(new NodeToGatewayMessage { Heartbeat = new Heartbeat() });
        Assert.True(await call.ResponseStream.MoveNext(default).WaitAsync(Limit));
        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.HeartbeatAck, call.ResponseStream.Current.PayloadCase);
    }

    private static async Task<StatusCode> EndAsync(Call call)
    {
        var failure = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await call.ResponseStream.MoveNext(default).WaitAsync(Limit)) { }
        });
        return failure.StatusCode;
    }
}
