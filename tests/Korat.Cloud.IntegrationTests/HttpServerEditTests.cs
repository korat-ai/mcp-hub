using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Korat.Persistence;

namespace Korat.Cloud.IntegrationTests;

/// <summary>What the owner can change about an HTTP server, and what that costs the apps that use it.</summary>
public sealed class HttpServerEditTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    private const string Address = "https://old.test/mcp";
    private const string OldKey = "first-synthetic-key";

    /// <summary>What was approved is where the server is and how korat signs in there, not its name or its key.</summary>
    [Theory]
    [InlineData("""{"displayName":"renamed"}""", true)]
    [InlineData("""{"secret":"second-synthetic-key"}""", true)]
    [InlineData("""{"displayName":"renamed","secret":"second-synthetic-key"}""", true)]
    [InlineData("""{"remoteUrl":"https://old.test/v2/mcp"}""", false)]
    [InlineData("""{"authHeaderName":"X-Other-Key"}""", false)]
    [InlineData("""{"authMode":"bearer"}""", false)]
    [InlineData("""{"displayName":"renamed","remoteUrl":"https://new.test/mcp","secret":"second-synthetic-key"}""", false)]
    public async Task AnEdit_KeepsThePermissionAndTheSessions_UnlessTheConnectionChanges(string change, bool stays)
    {
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes");
        var opened = await OpenAsync(r, id);
        var before = await SavedAsync(id);

        using var response = await PatchAsync(r, id, change);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = JsonSerializer.Deserialize<Dictionary<string, string>>(change)!;
        var after = await SavedAsync(id);
        Assert.Equal(sent.GetValueOrDefault("displayName", "notes"), after.Server.DisplayName);
        Assert.Equal(sent.GetValueOrDefault("remoteUrl", Address), after.Server.RemoteUrl);
        Assert.Equal(sent.GetValueOrDefault("authMode", "header"), after.Server.AuthMode);
        Assert.Equal(sent.GetValueOrDefault("authHeaderName", "X-Notes-Key"), after.Server.AuthHeaderName);
        if (sent.ContainsKey("secret")) Assert.NotEqual(before.Key, after.Key);
        else Assert.Equal(before.Key, after.Key);

        Assert.Equal(stays ? GrantStatus.Active : GrantStatus.Revoked, Assert.Single(await r.Space.ListGrantsAsync()).Status);
        var session = Assert.Single(await r.Space.ListSessionsAsync(), s => s.Id == opened);
        Assert.Equal(stays ? SessionStatus.Active : SessionStatus.Closed, session.Status);
        if (stays) Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, id));
        else Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, id));

        using var scope = fixture.Factory.Services.CreateScope();
        var report = Assert.Single(scope.ServiceProvider.GetRequiredService<KoratDbContext>().AuditEvents.AsEnumerable(),
            e => e.Action == AuditActions.McpServerPatch && e.TargetId == id.Value).DetailsJson!;
        using var details = JsonDocument.Parse(report);
        Assert.Equal((sent.ContainsKey("displayName"), sent.ContainsKey("secret"), stays ? 0 : 1),
            (details.RootElement.GetProperty("nameChanged").GetBoolean(), details.RootElement.GetProperty("secretChanged").GetBoolean(),
                details.RootElement.GetProperty("terminatedSessions").GetInt32()));
        Assert.DoesNotContain("synthetic-key", report);
    }

    /// <summary>A name can only be refused after everything else has been checked, and still nothing may change.</summary>
    [Theory]
    [InlineData("""{"displayName":"taken"}""")]
    [InlineData("""{"displayName":"taken","secret":"second-synthetic-key"}""")]
    [InlineData("""{"displayName":"taken","secret":""}""")]
    [InlineData("""{"displayName":"taken","remoteUrl":"https://new.test/mcp","secret":"second-synthetic-key"}""")]
    [InlineData("""{"displayName":"taken","authMode":"none","clearAuthHeaderName":true,"secret":""}""")]
    [InlineData("""{"displayName":"taken","authMode":"oauth","clientId":"synthetic-client"}""")]
    public async Task ATakenName_ChangesNothing(string change)
    {
        var r = await SeedAsync();
        await r.Space.PublishMcpServerAsync(NodeId.New(), "taken", "echo", "x");
        var id = await CreateAsync(r, "notes");
        var opened = await OpenAsync(r, id);
        var before = await SavedAsync(id);

        using var response = await PatchAsync(r, id, change);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("already exists", await response.Content.ReadAsStringAsync());
        await AssertUntouchedAsync(r, id, before, opened);
    }

    [Theory]
    [InlineData("""{"displayName":""}""")]
    [InlineData("""{"displayName":"  ","remoteUrl":"https://old.test/v2/mcp"}""")]
    public async Task AnEmptyName_ChangesNothing(string change)
    {
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes");
        var opened = await OpenAsync(r, id);
        var before = await SavedAsync(id);

        using var response = await PatchAsync(r, id, change);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertUntouchedAsync(r, id, before, opened);
    }

    /// <summary>Another server gets the name after this one has looked whether it is free.</summary>
    [Fact]
    public async Task ANameThatIsTakenAtTheSameMoment_ChangesNothing()
    {
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes");
        var opened = await OpenAsync(r, id);
        var before = await SavedAsync(id);
        const string change = """{"displayName":"wanted","remoteUrl":"https://new.test/mcp","secret":"second-synthetic-key"}""";
        SaveFailureInjector.RefuseNextSave(id.Value, "IX_McpServers_SpaceId_DisplayName");

        using var response = await PatchAsync(r, id, change);

        Assert.False(SaveFailureInjector.IsArmed(id.Value));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertUntouchedAsync(r, id, before, opened);
        // Nothing of the refused edit is left behind that would stop the next one.
        using var again = await PatchAsync(r, id, change);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("wanted", (await SavedAsync(id)).Server.DisplayName);
    }

    /// <summary>An app that is connected all the time notices neither the new name nor the new key.</summary>
    [Fact]
    public async Task ANewNameAndANewKey_DoNotInterruptAConnectedApp()
    {
        await using var upstream = new Provider();
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes", $"{await upstream.StartAsync()}/mcp", "bearer");
        using var app = await ConnectAsync(r, id);
        var tool = Tool("notes", id);
        Assert.Equal($"Bearer {OldKey}", await upstream.SeenAsync(() => app.CallAsync(tool)));
        var (sessions, started) = (await OpenSessionsAsync(r), upstream.Started);

        using (var renamed = await PatchAsync(r, id, """{"displayName":"renamed"}""")) renamed.EnsureSuccessStatusCode();
        Assert.Equal($"Bearer {OldKey}", await upstream.SeenAsync(() => app.CallAsync(tool)));
        Assert.Equal(started, upstream.Started);
        using (var rekeyed = await PatchAsync(r, id, """{"secret":"second-synthetic-key"}""")) rekeyed.EnsureSuccessStatusCode();
        Assert.Equal("Bearer second-synthetic-key", await upstream.SeenAsync(() => app.CallAsync(tool)));
        Assert.Equal(sessions, await OpenSessionsAsync(r));

        // The names of the tools come from the name of the server. A new connection gets the new ones.
        using var later = await ConnectAsync(r, id, app);
        Assert.Equal("Bearer second-synthetic-key", await upstream.SeenAsync(() => later.CallAsync(Tool("renamed", id))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => later.CallAsync(tool));
    }

    /// <summary>
    /// The provider registers no clients, so the owner enters one. A server that already works goes on
    /// with its present sign-in until the new one is finished, and then uses the new one at once.
    /// </summary>
    [Fact]
    public async Task AnEnteredClient_StartsTheSignInAgain_AndTheServerWorksMeanwhile()
    {
        await using var provider = new Provider();
        var r = await SeedAsync();
        var url = await provider.StartAsync();
        using var created = await r.Owner.PostAsJsonAsync("/api/mcp-servers",
            new { displayName = "notes", remoteUrl = $"{url}/mcp", authMode = "oauth" });
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("clientId", body.GetProperty("connect").GetProperty("error").GetString());
        var id = new McpServerId(body.GetProperty("id").GetString()!);

        // The first client, at the address the server already has.
        await SignInAsync("first-client");
        Assert.Equal(McpServerStatus.Published, (await SavedAsync(id)).Server.Status);
        using var app = await ConnectAsync(r, id);
        Assert.Equal("Bearer token-of-first-client", await SeenWithACallAsync());
        var sessions = await OpenSessionsAsync(r);

        // An ordinary save does not start a sign-in, also when the form sends an empty client.
        foreach (var ordinary in new[] { """{"displayName":"renamed"}""", """{"displayName":"notes","clientId":""}""",
                     """{"clientId":"  ","clientSecret":""}""" })
            Assert.Equal(JsonValueKind.Null, (await SaveAsync(ordinary)).GetProperty("connect").ValueKind);

        var state = await StartSignInAsync("second-client");
        Assert.Equal(McpServerStatus.Published, (await SavedAsync(id)).Server.Status);
        Assert.Equal("Bearer token-of-first-client", await SeenWithACallAsync());
        await FinishAsync(state);
        Assert.Equal("Bearer token-of-second-client", await SeenWithACallAsync());
        Assert.Equal(sessions, await OpenSessionsAsync(r));

        Task<string> SeenWithACallAsync() => provider.SeenAsync(() => app.CallAsync(Tool("notes", id)));

        async Task SignInAsync(string client) => await FinishAsync(await StartSignInAsync(client));
        Task<string> StartSignInAsync(string client) => this.StartSignInAsync(r, id, client);
        Task FinishAsync(string state) => FinishSignInAsync(r, id, state);
        Task<JsonElement> SaveAsync(string change) => HttpServerEditTests.SaveAsync(r, id, change);
    }

    /// <summary>
    /// The hub renews a sign-in while the owner replaces it, and the provider answers for the old one last.
    /// What the owner has chosen stays, whether the provider renews the old sign-in or ends it.
    /// </summary>
    [Theory]
    [InlineData("another client", true)]
    [InlineData("another client", false)]
    [InlineData("no sign-in", true)]
    [InlineData("no sign-in", false)]
    public async Task ALateAnswerForTheOldSignIn_DoesNotUndoWhatTheOwnerChose(string choice, bool renewed)
    {
        await using var provider = new Provider();
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes", $"{await provider.StartAsync()}/mcp", "oauth");
        await FinishSignInAsync(r, id, await StartSignInAsync(r, id, "first-client"));
        using var app = await ConnectAsync(r, id);
        var tool = Tool("notes", id);
        await app.CallAsync(tool);

        var answer = provider.HoldRenewalOf("first-client");
        var waiting = app.CallAsync(tool);
        await provider.RenewalStarted.WaitAsync(TimeSpan.FromSeconds(20));

        if (choice == "another client") await FinishSignInAsync(r, id, await StartSignInAsync(r, id, "second-client"));
        else await SaveAsync(r, id, """{"authMode":"none"}""");
        var chosen = await StoredSignInAsync(id);
        Assert.Equal(choice == "another client", chosen is not null);

        // The proxy is done with the old renewal: it has compared the sign-ins and dealt with the result.
        // The call that waited for it could also end for another reason, so it is checked apart.
        var dropped = DroppedRenewals.NextOf(id.Value);
        answer.SetResult(renewed);
        await dropped.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(chosen, await StoredSignInAsync(id));
        Assert.Equal(McpServerStatus.Published, (await SavedAsync(id)).Server.Status);
        Assert.Equal(McpServerStatus.Published, (await fixture.ClusterClient.GetGrain<IMcpServerGrain>(id.Value).GetAsync()).Status);

        var error = await Record.ExceptionAsync(() => waiting).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.IsType<InvalidOperationException>(error);
        if (choice == "another client")
            Assert.Equal("Bearer token-of-second-client", await provider.SeenAsync(() => app.CallAsync(tool)));
    }

    /// <summary>
    /// The hub can stop after it has stored a new sign-in and before the proxy hears of it. The proxy finds
    /// out when it renews the one that it has, and the call after that uses the stored one.
    /// </summary>
    [Fact]
    public async Task AProxyWithAReplacedSignIn_GoesOnWithTheStoredOne()
    {
        await using var provider = new Provider();
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes", $"{await provider.StartAsync()}/mcp", "oauth");
        await FinishSignInAsync(r, id, await StartSignInAsync(r, id, "first-client"));
        var stored = await StoredSignInAsync(id);
        await FinishSignInAsync(r, id, await StartSignInAsync(r, id, "second-client"));
        using var app = await ConnectAsync(r, id);
        var tool = Tool("notes", id);
        Assert.Equal("Bearer token-of-second-client", await provider.SeenAsync(() => app.CallAsync(tool)));

        using (var scope = fixture.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>()
                .SetMcpServerOAuthTokenAsync(id, stored!);
        provider.HoldRenewalOf("second-client").SetResult(true);
        await Assert.ThrowsAnyAsync<Exception>(() => app.CallAsync(tool));
        Assert.Equal("Bearer token-of-first-client", await provider.SeenAsync(() => app.CallAsync(tool)));
        Assert.Equal(stored, await StoredSignInAsync(id));
    }

    [Fact]
    public async Task ARepeatedEdit_ResumesTheSwitchFromOAuth_ButRenamingDoesNot()
    {
        await using var provider = new Provider();
        var r = await SeedAsync();
        var id = await CreateAsync(r, "notes", $"{await provider.StartAsync()}/mcp", McpServerAuthModes.Oauth);

        // A previous edit stopped after persisting the new mode but before updating the status.
        var grain = fixture.ClusterClient.GetGrain<IMcpServerGrain>(id.Value);
        await grain.UpdateHttpCloudConfigAsync(null, McpServerAuthModes.None, null, null);
        var pending = (await SavedAsync(id)).Server;
        Assert.Equal(McpServerAuthModes.None, pending.AuthMode);
        Assert.Equal(McpServerStatus.NeedsReauth, pending.Status);

        var renamed = await SaveAsync(r, id, """{"displayName":"minutes"}""");
        Assert.Equal("NeedsReauth", renamed.GetProperty("status").GetString());
        Assert.Equal(McpServerStatus.NeedsReauth, (await SavedAsync(id)).Server.Status);

        var retried = await SaveAsync(r, id, """{"authMode":"none"}""");
        Assert.Equal("Published", retried.GetProperty("status").GetString());
        var saved = (await SavedAsync(id)).Server;
        Assert.Equal(McpServerStatus.Published, saved.Status);
        Assert.Equal("minutes", saved.DisplayName);
    }

    /// <summary>A new address needs a new sign-in. Finishing it must not switch a disabled server on.</summary>
    [Fact]
    public async Task ADisabledServer_StaysDisabled_WhenItsSignInHasToBeRepeated()
    {
        await using var provider = new Provider();
        var r = await SeedAsync();
        var url = await provider.StartAsync();
        var id = await CreateAsync(r, "notes");
        Assert.Equal(HttpStatusCode.NoContent, (await r.Owner.PostAsync($"/api/mcp-servers/{id.Value}/disable", null)).StatusCode);

        using var moved = await PatchAsync(r, id,
            $$"""{"remoteUrl":"{{url}}/mcp","authMode":"oauth","clearAuthHeaderName":true,"secret":"","clientId":"first-client"}""");
        var body = await moved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Disabled", body.GetProperty("status").GetString());

        // Without a finished sign-in, enabling only says that one is needed.
        Assert.True((await r.Owner.PostAsync($"/api/mcp-servers/{id.Value}/enable", null)).IsSuccessStatusCode);
        Assert.Equal(McpServerStatus.NeedsReauth, (await SavedAsync(id)).Server.Status);
        Assert.Equal(HttpStatusCode.NoContent, (await r.Owner.PostAsync($"/api/mcp-servers/{id.Value}/disable", null)).StatusCode);

        var state = System.Web.HttpUtility.ParseQueryString(
            new Uri(body.GetProperty("connect").GetProperty("authorizeUrl").GetString()!).Query)["state"];
        using (await r.Owner.GetAsync($"/api/mcp/oauth/callback/{id.Value}?code=synthetic&state={state}")) { }
        Assert.Equal(McpServerStatus.Disabled, (await SavedAsync(id)).Server.Status);
        Assert.True((await r.Owner.PostAsync($"/api/mcp-servers/{id.Value}/enable", null)).IsSuccessStatusCode);
        Assert.Equal(McpServerStatus.Published, (await SavedAsync(id)).Server.Status);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static async Task<JsonElement> SaveAsync(Rig r, McpServerId id, string change)
    {
        using var response = await PatchAsync(r, id, change);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> StartSignInAsync(Rig r, McpServerId id, string client)
    {
        var saved = await SaveAsync(r, id, $$"""{"clientId":"{{client}}","clientSecret":"synthetic-secret"}""");
        var query = System.Web.HttpUtility.ParseQueryString(
            new Uri(saved.GetProperty("connect").GetProperty("authorizeUrl").GetString()!).Query);
        Assert.Equal(client, query["client_id"]);
        return query["state"]!;
    }

    private static async Task FinishSignInAsync(Rig r, McpServerId id, string state)
    {
        using var response = await r.Owner.GetAsync($"/api/mcp/oauth/callback/{id.Value}?code=synthetic&state={state}");
        Assert.EndsWith("?connected=true", response.Headers.Location!.ToString());
    }

    private async Task<string?> StoredSignInAsync(McpServerId id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>()
            .GetMcpServerOAuthTokenCiphertextAsync(id);
    }

    private sealed record Rig(ISpaceGrain Space, SpaceId SpaceId, UserId User, NodeId App, ConsumerId Consumer, HttpClient Owner);
    private sealed record Saved(McpServer Server, string? Key);

    private async Task<Rig> SeedAsync()
    {
        var u = await fixture.SeedUserAsync($"edit-{Guid.NewGuid():N}@example.com", "Edit");
        var (app, consumer) = (NodeId.New(), ConsumerId.New());
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value).RegisterAsync(new SpaceId(u.SpaceId), app, "app");

        // Keys and sign-ins are stored encrypted, and the sign-in ends with a redirect.
        var factory = fixture.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(c =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Korat:Envelope:Keks:{ThreadGrainTestKek.KekId}"] = ThreadGrainTestKek.KekBase64,
                ["Korat:Envelope:ActiveKekId"] = ThreadGrainTestKek.KekId,
            })));
        using var scope = factory.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<ISessionService>()
            .CreateAsync(u.UserId, "edit-test", "127.0.0.1", default);
        var owner = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        owner.DefaultRequestHeaders.Add("Cookie", $"{CanonicalSigninHandler.SessionCookieName}={session.Id:N}");
        fixture.AttachAntiforgeryTokens(owner, factory);
        return new(fixture.ClusterClient.GetGrain<ISpaceGrain>(u.SpaceId), new SpaceId(u.SpaceId), u.UserId, app, consumer, owner);
    }

    private static async Task<McpServerId> CreateAsync(Rig r, string name, string address = Address, string authMode = "header")
    {
        using var response = await r.Owner.PostAsJsonAsync("/api/mcp-servers", new
        {
            displayName = name, remoteUrl = address, authMode, secret = authMode == "oauth" ? null : OldKey,
            authHeaderName = authMode == "header" ? "X-Notes-Key" : null
        });
        response.EnsureSuccessStatusCode();
        return new((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
    }

    private static Task<HttpResponseMessage> PatchAsync(Rig r, McpServerId id, string change) =>
        r.Owner.PatchAsync($"/api/mcp-servers/{id.Value}", new StringContent(change, Encoding.UTF8, "application/json"));

    private async Task<SessionId> OpenAsync(Rig r, McpServerId id)
    {
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, id, r.App);
        await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
        return Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, id)).SessionId;
    }

    private async Task<AdmissionResult> AdmitAsync(Rig r, McpServerId id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISessionAdmission>().AdmitAsync(id,
            new ConsumerPrincipal(r.Consumer, r.SpaceId, ConnectionId.New(), RequestingNodeId: r.App,
                AgentId: null, BindPolicy: ConsumerBindPolicy.NodeTofu), CancellationToken.None);
    }

    private static async Task<string[]> OpenSessionsAsync(Rig r) =>
        [.. (await r.Space.ListSessionsAsync(includeClosed: false)).Select(s => s.Id.Value).Order()];

    private static string Tool(string server, McpServerId id) =>
        ToolNamespacer.Namespaced(ToolNamespacer.Slug(server, id.Value), "echo");

    /// <summary>Connects a web app at <c>/mcp</c>, or the same one once more.</summary>
    private async Task<App> ConnectAsync(Rig r, McpServerId id, App? same = null)
    {
        var token = same?.Token;
        if (token is null)
        {
            (token, var consumer) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, r.User, r.SpaceId.Value);
            var request = await r.Space.CreateAccessRequestAsync(consumer, id, NodeId.New());
            await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
        }
        var app = new App(fixture.Factory.CreateClient(), token, $"/mcp/{r.SpaceId.Value}");
        await app.OpenAsync();
        return app;
    }

    private sealed class App(HttpClient http, string token, string url) : IDisposable
    {
        public string Token => token;

        public async Task OpenAsync()
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            using var opened = await SendAsync("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
                """);
            http.DefaultRequestHeaders.Add("Mcp-Session-Id", Assert.Single(opened.Headers.GetValues("Mcp-Session-Id")));
            using var listed = await SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        }

        public async Task CallAsync(string tool)
        {
            using var response = await SendAsync(
                $$$"""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{ } } }""");
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (answer.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetRawText());
        }

        private async Task<HttpResponseMessage> SendAsync(string body) =>
            (await http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();

        public void Dispose() => http.Dispose();
    }

    private async Task<Saved> SavedAsync(McpServerId id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>();
        return new((await repository.GetMcpServerAsync(id))!, await repository.GetMcpServerSecretCiphertextAsync(id));
    }

    private async Task AssertUntouchedAsync(Rig r, McpServerId id, Saved before, SessionId opened)
    {
        var after = await SavedAsync(id);
        Assert.Equal(JsonSerializer.Serialize(before.Server), JsonSerializer.Serialize(after.Server));
        Assert.Equal(before.Key, after.Key);
        // The grain answers the catalog and the next edit, not the database.
        var live = await fixture.ClusterClient.GetGrain<IMcpServerGrain>(id.Value).GetAsync();
        Assert.Equal((before.Server.DisplayName, before.Server.SecretHint), (live.DisplayName, live.SecretHint));
        Assert.Equal(GrantStatus.Active, Assert.Single(await r.Space.ListGrantsAsync(), g => g.McpServerId == id).Status);
        Assert.Equal(SessionStatus.Active, Assert.Single(await r.Space.ListSessionsAsync(), s => s.Id == opened).Status);
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, id));
    }

    /// <summary>
    /// An MCP server and its sign-in provider, which issues one token for each client and registers none.
    /// </summary>
    private sealed class Provider : IAsyncDisposable
    {
        private WebApplication? _host;
        private string? _name;
        private volatile string? _seen;
        private int _started;
        private readonly TaskCompletionSource _renewal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile string? _expired;
        private TaskCompletionSource<bool>? _renewalAnswer;

        /// <summary>Completes when the hub asks to renew the sign-in given to <see cref="HoldRenewalOf"/>.</summary>
        public Task RenewalStarted => _renewal.Task;

        /// <summary>
        /// Lets the sign-in of this client expire. Its renewal waits for the answer: renewed, or ended by the provider.
        /// </summary>
        public TaskCompletionSource<bool> HoldRenewalOf(string client)
        {
            _renewalAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _expired = $"Bearer token-of-{client}";
            return _renewalAnswer;
        }

        /// <summary>How many times the hub has begun to talk to this server.</summary>
        public int Started => Volatile.Read(ref _started);

        /// <summary>The sign-in that came with <paramref name="call"/>.</summary>
        public async Task<string> SeenAsync(Func<Task> call)
        {
            _seen = null;
            await call();
            return _seen ?? throw new InvalidOperationException("The call did not reach the server.");
        }

        public async Task<string> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Environment.EnvironmentName = "Testing";
            _host = builder.Build();
            var url = "";
            _host.MapPost("/mcp", async (HttpContext context) =>
            {
                if (context.Request.Headers.Authorization.ToString() is not { Length: > 0 } authorization || authorization == _expired)
                {
                    context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{url}/.well-known/oauth-protected-resource\"";
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                }
                var request = await context.Request.ReadFromJsonAsync<JsonElement>();
                if (!request.TryGetProperty("id", out var id)) return Results.Accepted();
                var method = request.GetProperty("method").GetString();
                if (method == "tools/call") _seen = authorization;
                if (method == "initialize") Interlocked.Increment(ref _started);
                var result = method switch
                {
                    "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"upstream","version":"1.0"}}""",
                    "tools/list" => """{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}""",
                    _ => """{"content":[{"type":"text","text":"pong"}]}"""
                };
                return Results.Text($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""", "application/json");
            });
            _host.MapGet("/.well-known/oauth-protected-resource", () => Results.Json(new
            {
                resource = $"{url}/mcp", authorization_servers = new[] { url }
            }));
            _host.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new
            {
                issuer = url, authorization_endpoint = $"{url}/authorize", token_endpoint = $"{url}/token"
            }));
            _host.MapPost("/token", async (HttpRequest request) =>
            {
                var form = await request.ReadFormAsync();
                var client = form["client_id"].ToString();
                if (form["grant_type"] == "refresh_token")
                {
                    _renewal.TrySetResult();
                    if (!await _renewalAnswer!.Task) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    client += "-renewed";
                }
                return Results.Json(new { access_token = $"token-of-{client}", refresh_token = $"renewal-of-{client}", expires_in = 3600 });
            });
            await _host.StartAsync();
            _name = OAuthFacadeHostRegistry.Register(new Uri(_host.Urls.First()));
            return url = $"https://{_name}";
        }

        public async ValueTask DisposeAsync()
        {
            if (_name is not null) OAuthFacadeHostRegistry.Unregister(_name);
            if (_host is not null) await _host.DisposeAsync();
        }
    }
}
