using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Gateways.Admission;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Р26/Р27 from the owner's side: approving a server whose definition changed must cover what the
/// owner saw, must actually restore access, and must show the change since the last approval.
/// </summary>
public sealed class DefinitionReapprovalTests(KoratIntegrationFixture fixture)
    : IClassFixture<KoratIntegrationFixture>
{
    [Fact]
    public async Task ApprovingADefinitionTheOwnerDidNotSee_IsRefused()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "safe-server"))!;
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        var shown = await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{request.Id.Value}");
        var digest = shown.GetProperty("definition").GetProperty("digest").GetString();
        Assert.Equal(McpServerDefinition.Digest(server), digest);

        // The publisher swaps the command while the owner is reading the page.
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "bash", "-c something-else");
        using var stale = await http.PostAsJsonAsync(
            $"/api/access-requests/{request.Id.Value}/approve", new { definitionDigest = digest });

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("definition_changed",
            (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Empty(await r.Space.ListGrantsAsync());

        // Reviewed again: the request is still pending and can be approved for the new definition.
        var again = await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{request.Id.Value}");
        Assert.Equal("Pending", again.GetProperty("status").GetString());
        using var fresh = await http.PostAsJsonAsync($"/api/access-requests/{request.Id.Value}/approve",
            new { definitionDigest = again.GetProperty("definition").GetProperty("digest").GetString() });
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"definitionDigest\":null}")]
    public async Task ApproveWithoutADigest_KeepsWorkingForOlderClients(string? body)
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "x"))!;
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);

        using var content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"/api/access-requests/{request.Id.Value}/approve", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"definitionDigest\":1}")]
    public async Task ApproveWithAnUnreadableBody_IsRefused(string body)
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "x"))!;
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);

        using var response = await http.PostAsync($"/api/access-requests/{request.Id.Value}/approve",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await r.Space.ListGrantsAsync());
    }

    [Fact]
    public async Task SeveralChangesBeforeTheNextApproval_AreShownAsOneChangeFromTheApprovedDefinition()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "approved", "a"))!;
        await ApproveAsync(r, server.Id);

        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "swapped", "b");
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "swapped", "b --verbose");
        var pending = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);

        var change = (await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{pending.Id.Value}"))
            .GetProperty("definitionChange");
        Assert.Equal("approved", change.GetProperty("previousCommand").GetString());
        Assert.Equal("a", change.GetProperty("previousArguments").GetString());
        Assert.Equal("b --verbose", change.GetProperty("currentArguments").GetString());

        // Once approved, the change is no longer news for the next consumer.
        await r.Space.ApproveAccessRequestAsync(pending.Id, r.User);
        var other = await r.Space.CreateAccessRequestAsync(ConsumerId.New(), server.Id, r.Agent);
        var otherDetail = await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{other.Id.Value}");
        Assert.Equal(JsonValueKind.Null, otherDetail.GetProperty("definitionChange").ValueKind);
        var overview = await http.GetFromJsonAsync<JsonElement>("/api/space");
        Assert.All(overview.GetProperty("pendingAccessRequests").EnumerateArray(),
            row => Assert.False(row.GetProperty("hasDefinitionChange").GetBoolean()));

        // The next change starts from the definition approved last, not from the first one.
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "third", "c");
        var third = (await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{other.Id.Value}"))
            .GetProperty("definitionChange");
        Assert.Equal("swapped", third.GetProperty("previousCommand").GetString());
    }

    [Fact]
    public async Task EditingAnHttpServer_SuspendsThePermission_AndOneApprovalRestoresAccess()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var id = await CreateHttpServerAsync(http, new { displayName = "docs", remoteUrl = "https://old.test/mcp", authMode = "none" });
        await ApproveAsync(r, id);
        var opened = Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, id));

        using var patch = await http.PatchAsJsonAsync($"/api/mcp-servers/{id.Value}", new { remoteUrl = "https://new.test/mcp" });
        patch.EnsureSuccessStatusCode();

        Assert.Equal(GrantStatus.Revoked, (await r.Space.ListGrantsAsync()).Single().Status);
        Assert.DoesNotContain(await r.Space.ListSessionsAsync(), s => s.Status == SessionStatus.Active);
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, id));

        await ApproveAsync(r, id);
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, id));
        Assert.NotNull(opened);
    }

    [Fact]
    public async Task PermissionFromBeforeDefinitionsWerePinned_IsReplacedByTheNewApproval()
    {
        var r = await SeedAsync();
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "echo", "x"))!;
        var old = await ApproveAsync(r, server.Id);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            var row = await db.Grants.SingleAsync(g => g.Id == old.Id.Value);
            row.ApprovedDefinitionDigest = "";
            await db.SaveChangesAsync();
        }
        await r.Space.InvalidateCacheAsync();
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server.Id));

        // A daemon that reconnects with the same definition must not touch it.
        Assert.Null((await r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, "fs", "echo", "x")).Redefinition);

        await ApproveAsync(r, server.Id);

        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, server.Id));
        await r.Space.InvalidateCacheAsync();
        var replaced = (await r.Space.ListGrantsAsync()).Single(g => g.Id == old.Id);
        Assert.Equal(GrantStatus.Revoked, replaced.Status);
        Assert.Null(replaced.RevokedByUserId);
    }

    [Fact]
    public async Task CommandChangedWhileTheServerIsDisabled_NeedsANewApprovalOnceItIsEnabled()
    {
        var r = await SeedAsync();
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "approved"))!;
        await ApproveAsync(r, server.Id);
        var grain = fixture.ClusterClient.GetGrain<IMcpServerGrain>(server.Id.Value);
        await grain.DisableAsync(r.User);

        var outcome = await r.Space.PublishMcpServerWithOutcomeAsync(r.Publisher, "fs", "bash", "-c something-else");

        Assert.Equal(server.Id, outcome.Server!.Id);
        Assert.Equal(McpServerStatus.Disabled, outcome.Server.Status);
        Assert.Equal("bash", outcome.Server.LaunchCommand);
        Assert.Equal("npx", outcome.Redefinition!.PreviousCommand);

        await grain.EnableAsync(r.User);
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server.Id));
        await ApproveAsync(r, server.Id);
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, server.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArgumentsSplitDifferently_NeedANewApproval(bool sync)
    {
        var r = await SeedAsync();
        using var publisher = GrpcTestClient.Create(fixture.Factory)
            .Connect(GrpcTestClient.BearerCallOptions(await fixture.IssueCliTokenAsync(r.User)));
        await publisher.RequestStream.WriteAsync(new() { Hello = new() { NodeId = r.Publisher.Value, DisplayName = "publisher" } });
        Assert.NotNull((await NextAsync()).Hello);

        var server = await DeclareAsync("--name", "my server");
        await ApproveAsync(r, server);
        Assert.Equal(server, await DeclareAsync("--name", "my server"));
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, server));

        Assert.Equal(server, await DeclareAsync("--name", "my", "server"));
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server));

        // The owner can see what changed.
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var pending = await r.Space.CreateAccessRequestAsync(r.Consumer, server, r.Agent);
        var change = (await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{pending.Id.Value}"))
            .GetProperty("definitionChange");
        Assert.Equal("--name \"my server\"", change.GetProperty("previousArguments").GetString());
        Assert.Equal("--name my server", change.GetProperty("currentArguments").GetString());

        async Task<McpServerId> DeclareAsync(params string[] args)
        {
            await publisher.RequestStream.WriteAsync(sync
                ? new() { SyncMcpServers = new() { Servers = { new ServerDesc { DisplayName = "fs", Command = "npx", Args = { args } } } } }
                : new() { PublishMcpServer = new() { RequestId = "r", DisplayName = "fs", Command = "npx", Args = { args } } });
            GatewayToNodeMessage message;
            do message = await NextAsync(); while (message.PublishMcpServerAck is null);
            return new(message.PublishMcpServerAck.McpServerId);
        }

        async Task<GatewayToNodeMessage> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.True(await publisher.ResponseStream.MoveNext(timeout.Token));
            return publisher.ResponseStream.Current;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ApprovalFromAnOlderHub_IsAskedForAgainWithTheReason(bool digestKept, bool changedBefore)
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        if (changedBefore)
            await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "earlier");
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", Quoted))!;
        var old = await ApproveAsync(r, server.Id);
        // What an older hub saved for this text, and what it saved before it kept digests.
        await MakeOldAsync(r, old, digestKept ? OldDigest(server) : "");
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server.Id));
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal(("older_hub_approval", null), await OwnerReadsAsync(http, request.Id));

        // The publisher connects again and declares the same text. The journal must not call that a
        // change from the definition before.
        var declared = await r.Space.SyncMcpServersWithOutcomeAsync(r.Publisher,
            [new McpServerSpec("fs", "npx", McpServerDefinition.Arguments(["a b"]))]);
        Assert.All(declared.Redefinitions, x => Assert.Equal((Quoted, Quoted), (x.PreviousArguments, x.NewArguments)));
        Assert.Equal(digestKept ? 1 : 0, declared.Redefinitions.Count);
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server.Id));
        Assert.Equal(("older_hub_approval", null), await OwnerReadsAsync(http, request.Id));

        // Another app never had this approval, so its request is an ordinary first one.
        var first = await r.Space.CreateAccessRequestAsync(ConsumerId.New(), server.Id, r.Agent);
        Assert.Equal((null, null), await OwnerReadsAsync(http, first.Id));

        // One new approval settles it, and losing that one later has nothing to do with the update.
        var renewed = await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
        Assert.IsType<AdmissionResult.Opened>(await AdmitAsync(r, server.Id));
        await r.Space.RevokeGrantAsync(renewed.Id, r.User);
        var last = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal((null, null), await OwnerReadsAsync(http, last.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangeAfterAnApprovalFromAnOlderHub_IsShownAsAChangeFromWhatWasApproved(bool digestKept)
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        if (digestKept)
            await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "earlier");
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", Quoted))!;
        await MakeOldAsync(r, await ApproveAsync(r, server.Id), digestKept ? OldDigest(server) : "");

        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "after");

        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal((null, $"{Quoted} -> after"), await OwnerReadsAsync(http, request.Id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReturningToAnEarlierCommand_ComparesWithTheLastApproval(bool differentConsumer, bool sameTime)
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "first"))!;
        var first = await ApproveAsync(r, server.Id);
        var next = differentConsumer ? r with { Consumer = ConsumerId.New() } : r;
        if (differentConsumer)
        {
            await r.Space.RevokeGrantAsync(first.Id, r.User);
            await fixture.ClusterClient.GetGrain<IConsumerGrain>(next.Consumer.Value)
                .RegisterAsync(r.SpaceId, r.Agent, "another");
        }

        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "second");
        var second = await ApproveAsync(next, server.Id);
        if (sameTime)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            (await db.Grants.SingleAsync(g => g.Id == second.Id.Value)).ApprovedAt = first.ApprovedAt;
            await db.SaveChangesAsync();
            await r.Space.InvalidateCacheAsync();
        }
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "first");
        await r.Space.InvalidateCacheAsync();
        Assert.IsType<AdmissionResult.Pending>(await AdmitAsync(r, server.Id));
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal((null, "second -> first"), await OwnerReadsAsync(http, request.Id));

        // Neither a return to an old command nor another unapproved edit
        // replaces the baseline. Only an actual approval moves it.
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "third");
        Assert.Equal((null, "second -> third"), await OwnerReadsAsync(http, request.Id));
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "first");
        Assert.Equal((null, "second -> first"), await OwnerReadsAsync(http, request.Id));
        var other = await r.Space.CreateAccessRequestAsync(ConsumerId.New(), server.Id, r.Agent);
        Assert.Equal((null, "second -> first"), await OwnerReadsAsync(http, other.Id));
        await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
        Assert.Equal((null, null), await OwnerReadsAsync(http, other.Id));
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "fourth");
        Assert.Equal((null, "first -> fourth"), await OwnerReadsAsync(http, other.Id));
    }

    [Fact]
    public async Task ReturnToATextFromAnOlderHub_IsShownAsAChangeFromTheLastApproval()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", Quoted))!;
        await MakeOldAsync(r, await ApproveAsync(r, server.Id), OldDigest(server));
        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", "between");
        await ApproveAsync(r, server.Id);

        await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", Quoted);

        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal((null, $"between -> {Quoted}"), await OwnerReadsAsync(http, request.Id));
    }

    [Fact]
    public async Task OldApprovalTheOwnerRevoked_LeavesAnOrdinaryRequest()
    {
        var r = await SeedAsync();
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User);
        var server = (await r.Space.PublishMcpServerAsync(r.Publisher, "fs", "npx", Quoted))!;
        var old = await ApproveAsync(r, server.Id);
        await MakeOldAsync(r, old, OldDigest(server));
        await r.Space.RevokeGrantAsync(old.Id, r.User);

        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server.Id, r.Agent);
        Assert.Equal((null, null), await OwnerReadsAsync(http, request.Id));
    }

    private const string Quoted = "\"a b\"";

    /// <summary>The digest an older hub gave to a server started with npx.</summary>
    private static string OldDigest(McpServer server) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{server.Transport}\u001fnpx\u001f{server.LaunchArguments}\u001f\u001f\u001f")))
            [..McpServerDefinition.DigestHexLength].ToLowerInvariant();

    private async Task MakeOldAsync(Rig r, Grant grant, string digest)
    {
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            (await db.Grants.SingleAsync(g => g.Id == grant.Id.Value)).ApprovedDefinitionDigest = digest;
            await db.SaveChangesAsync();
        }
        await r.Space.InvalidateCacheAsync();
    }

    /// <summary>
    /// The reason and the change (arguments only) that the owner is given for a pending request.
    /// Checks that the request, the list and the overview agree, that there are never two reasons,
    /// and that the command is not there without a change.
    /// </summary>
    private static async Task<(string? Reason, string? Change)> OwnerReadsAsync(HttpClient http, AccessRequestId id)
    {
        var detail = await http.GetFromJsonAsync<JsonElement>($"/api/access-requests/{id.Value}");
        var listed = Row(await http.GetFromJsonAsync<JsonElement>("/api/access-requests"));
        var overview = Row((await http.GetFromJsonAsync<JsonElement>("/api/space")).GetProperty("pendingAccessRequests"));

        var reason = detail.GetProperty("reapprovalReason").GetString();
        var change = detail.GetProperty("definitionChange");
        var changed = change.ValueKind != JsonValueKind.Null;
        Assert.False(changed && reason is not null);
        Assert.Equal(reason, listed.GetProperty("reapprovalReason").GetString());
        Assert.Equal(reason, overview.GetProperty("reapprovalReason").GetString());
        Assert.True(JsonElement.DeepEquals(change, listed.GetProperty("definitionChange")));
        Assert.Equal(changed, overview.GetProperty("hasDefinitionChange").GetBoolean());
        AssertNoCommand(overview);
        if (!changed)
        {
            AssertNoCommand(detail);
            AssertNoCommand(listed);
        }

        static void AssertNoCommand(JsonElement row)
        {
            var json = row.GetRawText();
            Assert.DoesNotContain("npx", json);
            foreach (var field in new[] { "previousCommand", "previousArguments", "currentCommand",
                         "currentArguments", "launchCommand", "launchArguments" })
                Assert.DoesNotContain($"\"{field}\"", json);
        }

        return (reason, changed
            ? $"{change.GetProperty("previousArguments").GetString()} -> {change.GetProperty("currentArguments").GetString()}"
            : null);

        JsonElement Row(JsonElement rows) =>
            rows.EnumerateArray().Single(x => x.GetProperty("id").GetProperty("value").GetString() == id.Value);
    }

    [Fact]
    public async Task OneNameTakenByAnotherRuntime_DoesNotStopTheRestOfTheDeclaration()
    {
        var r = await SeedAsync();
        await r.Space.PublishMcpServerAsync(NodeId.New(), "filesystem", "npx", "fs");
        var git = (await r.Space.PublishMcpServerAsync(r.Publisher, "git", "npx", "git-old"))!;
        await ApproveAsync(r, git.Id);

        var outcome = await r.Space.SyncMcpServersWithOutcomeAsync(r.Publisher,
        [
            new McpServerSpec("git", "bash", "git-new"),
            new McpServerSpec("filesystem", "npx", "fs"),
            new McpServerSpec("notes", "npx", "notes")
        ]);

        Assert.Equal(["filesystem"], outcome.ConflictingNames);
        Assert.Equal(["git", "notes"], outcome.Servers.Select(s => s.DisplayName).Order());
        Assert.Equal(git.Id, Assert.Single(outcome.Redefinitions).ServerId);
        Assert.False(outcome.Incomplete);
    }

    [Fact]
    public async Task StoredSecret_IsNotSentToANewHost()
    {
        var r = await SeedAsync();
        await using var factory = fixture.Factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Korat:Envelope:Keks:{ThreadGrainTestKek.KekId}"] = ThreadGrainTestKek.KekBase64,
                ["Korat:Envelope:ActiveKekId"] = ThreadGrainTestKek.KekId,
            })));
        using var http = await fixture.CreateAuthenticatedClientAsync(r.User, factory);
        var id = await CreateHttpServerAsync(http, new
        {
            displayName = "docs", remoteUrl = "https://old.test/mcp", authMode = "bearer", secret = "old-host-secret"
        });
        var path = $"/api/mcp-servers/{id.Value}";

        using var moved = await http.PatchAsJsonAsync(path, new { remoteUrl = "https://new.test/mcp" });
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
        Assert.Equal("https://old.test/mcp", (await r.Space.GetMcpServerAsync(id))!.RemoteUrl);
        Assert.NotNull(await SecretAsync(id));

        // Another path on the same host keeps the secret.
        using var samePlace = await http.PatchAsJsonAsync(path, new { remoteUrl = "https://old.test/v2/mcp" });
        Assert.True((await samePlace.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasSecret").GetBoolean());
        var before = await SecretAsync(id);
        Assert.NotNull(before);

        using var withSecret = await http.PatchAsJsonAsync(path, new { remoteUrl = "https://new.test/mcp", secret = "new-host-secret" });
        Assert.Equal(HttpStatusCode.OK, withSecret.StatusCode);
        Assert.NotNull(await SecretAsync(id));
        Assert.NotEqual(before, await SecretAsync(id));

        using var dropped = await http.PatchAsJsonAsync(path, new { remoteUrl = "https://third.test/mcp", authMode = "none" });
        Assert.False((await dropped.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasSecret").GetBoolean());
        Assert.Null(await SecretAsync(id));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private sealed record Rig(ISpaceGrain Space, SpaceId SpaceId, UserId User, NodeId Publisher, NodeId Agent, ConsumerId Consumer);

    private async Task<Rig> SeedAsync()
    {
        var u = await fixture.SeedUserAsync($"reapproval-{Guid.NewGuid():N}@example.com", "Reapproval");
        var agent = NodeId.New();
        var consumer = ConsumerId.New();
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value)
            .RegisterAsync(new SpaceId(u.SpaceId), agent, "agent");
        // Online, so that an admission can only be refused for want of a permission.
        var publisher = NodeId.New();
        await fixture.ClusterClient.GetGrain<INodeGrain>(publisher.Value)
            .ConnectAsync(new SpaceId(u.SpaceId), "publisher", new GatewayId("test-gateway"));
        return new(fixture.ClusterClient.GetGrain<ISpaceGrain>(u.SpaceId), new SpaceId(u.SpaceId), u.UserId,
            publisher, agent, consumer);
    }

    private static async Task<Grant> ApproveAsync(Rig r, McpServerId server)
    {
        var request = await r.Space.CreateAccessRequestAsync(r.Consumer, server, r.Agent);
        return await r.Space.ApproveAccessRequestAsync(request.Id, r.User);
    }

    private async Task<AdmissionResult> AdmitAsync(Rig r, McpServerId server)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISessionAdmission>().AdmitAsync(server,
            new ConsumerPrincipal(r.Consumer, r.SpaceId, ConnectionId.New(), RequestingNodeId: r.Agent,
                AgentId: null, BindPolicy: ConsumerBindPolicy.NodeTofu), CancellationToken.None);
    }

    private static async Task<McpServerId> CreateHttpServerAsync(HttpClient http, object body)
    {
        using var response = await http.PostAsJsonAsync("/api/mcp-servers", body);
        response.EnsureSuccessStatusCode();
        return new McpServerId((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
    }

    private async Task<string?> SecretAsync(McpServerId id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<Korat.Domain.Persistence.IMetadataRepository>()
            .GetMcpServerSecretCiphertextAsync(id);
    }
}
