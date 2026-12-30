using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Cloud.IntegrationTests.SpaceMcp;

/// <summary>
/// The owner disables one of two servers that an app at <c>/mcp</c> uses. The app must lose exactly
/// that server at once, and get it back with the permission it had.
/// </summary>
[Trait("Category", "SpaceMcp")]
public sealed class SpaceMcpDisableTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData("computer")]
    [InlineData("http")]
    [InlineData("http, and its proxy fails to restart each time at first")]
    public async Task DisabledServer_LeavesTheOpenApp_AndReturnsWithItsPermission(string kind)
    {
        // The periodic check brings the enabled server back.
        var reconcile = SpaceMcpAggregatorGrain.ReconcileInterval;
        SpaceMcpAggregatorGrain.ReconcileInterval = TimeSpan.FromSeconds(1);
        await using var upstream = new Upstream();
        var http = kind != "computer";
        var fails = kind.Contains("fails");
        try
        {
            var seeded = await fixture.SeedUserAsync($"space-mcp-disable-{Guid.NewGuid():N}@example.com", "Space MCP Disable");
            var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(seeded.SpaceId);
            var node = NodeId.New();
            var server = http
                ? await space.CreateHttpMcpServerAsync("switched", await upstream.StartAsync(), McpServerAuthModes.None, null, null)
                : (await space.PublishMcpServerAsync(node, "switched", "echo", "demo"))!;
            var neighbour = (await space.PublishMcpServerAsync(node, "neighbour", "echo", "demo"))!;
            var (token, app) = await SpaceMcpOAuthTestAccess.IssueAsync(fixture, seeded.UserId, seeded.SpaceId);
            using var owner = await fixture.CreateAuthenticatedClientAsync(seeded.UserId);
            foreach (var target in new[] { server, neighbour })
            {
                var request = await space.CreateAccessRequestAsync(app, target.Id, NodeId.New());
                await space.ApproveAccessRequestAsync(request.Id, seeded.UserId);
            }
            await using var publisher = await FakeMcpPublisher.ConnectAsync(fixture.Factory, node.Value,
                await fixture.IssueCliTokenAsync(seeded.UserId), tools: [("echo", "Echoes input back", null)]);

            using var client = fixture.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            var url = $"/mcp/{seeded.SpaceId}";
            using (var opened = await client.PostAsync(url, Json("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
                """)))
            {
                Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
                client.DefaultRequestHeaders.Add("Mcp-Session-Id", Assert.Single(opened.Headers.GetValues("Mcp-Session-Id")));
            }
            var tool = Tool(server);
            var other = Tool(neighbour);
            Assert.Equal(new[] { other, tool }.Order(), await ToolsAsync());
            Assert.Null((await CallAsync(tool))["error"]);
            if (http) await upstream.Listening.WaitAsync(Wait);
            Assert.False(upstream.Ended.IsCompleted);

            // The server is off and its sessions are closed, also when its proxy does not restart.
            if (fails) HttpMcpProxyFailure.FailNextRestart(server.Id);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/mcp-servers/{server.Id.Value}/disable", null)).StatusCode);

            Assert.False(HttpMcpProxyFailure.IsArmed(server.Id));
            Assert.Equal(1, Records("mcp_server.disable"));
            // The answer comes after the close, so nothing here waits for the periodic check.
            Assert.Equal(neighbour.Id, Assert.Single(await space.ListSessionsAsync(includeClosed: false)).McpServerId);
            await EventuallyAsync([other]);
            Assert.NotNull((await CallAsync(tool))["error"]);
            Assert.Null((await CallAsync(other))["error"]);
            if (http) await upstream.Ended.WaitAsync(Wait);

            // Without a new proxy the server would go on refusing, so it stays disabled until that works.
            if (fails)
            {
                HttpMcpProxyFailure.FailNextRestart(server.Id);
                Assert.False((await owner.PostAsync($"/api/mcp-servers/{server.Id.Value}/enable", null)).IsSuccessStatusCode);
                Assert.False(HttpMcpProxyFailure.IsArmed(server.Id));
                Assert.Equal(McpServerStatus.Disabled, (await space.GetMcpServerAsync(server.Id))!.Status);
                Assert.Equal(0, Records("mcp_server.enable"));
            }

            // The same app, connected all the time, finds the server again without a new approval.
            Assert.True((await owner.PostAsync($"/api/mcp-servers/{server.Id.Value}/enable", null)).IsSuccessStatusCode);
            await EventuallyAsync([other, tool]);
            Assert.Null((await CallAsync(tool))["error"]);
            Assert.DoesNotContain(await space.ListAccessRequestsAsync(), r => r.Status is AccessRequestStatus.Pending);

            // Enabling a server that works changes nothing: its session stays, and nothing is recorded.
            var sessions = await OpenSessionsAsync();
            Assert.True((await owner.PostAsync($"/api/mcp-servers/{server.Id.Value}/enable", null)).IsSuccessStatusCode);
            Assert.Null((await CallAsync(tool))["error"]);
            Assert.Equal(sessions, await OpenSessionsAsync());
            Assert.Equal(1, Records("mcp_server.enable"));

            int Records(string action)
            {
                using var scope = fixture.Factory.Services.CreateScope();
                return scope.ServiceProvider.GetRequiredService<KoratDbContext>().AuditEvents
                    .Count(e => e.TargetId == server.Id.Value && e.Action == action);
            }

            async Task<string[]> OpenSessionsAsync() =>
                [.. (await space.ListSessionsAsync(includeClosed: false)).Select(s => s.Id.Value).Order()];

            async Task<string[]> ToolsAsync()
            {
                using var response = await client.PostAsync(url, Json("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}"""));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return [.. JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray()
                    .Select(t => t!["name"]!.GetValue<string>()).Where(name => name.Contains("echo")).Order()];
            }

            async Task EventuallyAsync(string[] expected)
            {
                using var limit = new CancellationTokenSource(Wait);
                while (!(await ToolsAsync()).SequenceEqual(expected.Order())) await Task.Delay(250, limit.Token);
            }

            async Task<JsonNode> CallAsync(string name)
            {
                using var response = await client.PostAsync(url, Json(
                    $$$"""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{ } } }"""));
                return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            }
        }
        finally { SpaceMcpAggregatorGrain.ReconcileInterval = reconcile; }
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Tool(McpServer server) =>
        ToolNamespacer.Namespaced(ToolNamespacer.Slug(server.DisplayName, server.Id.Value), "echo");

    /// <summary>A remote MCP server that reports when the hub begins and stops listening to it.</summary>
    private sealed class Upstream : IAsyncDisposable
    {
        private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebApplication? _host;
        public Task Listening => _listening.Task;
        public Task Ended => _ended.Task;

        public async Task<string> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Environment.EnvironmentName = "Testing";
            _host = builder.Build();
            _host.MapGet("/", async (HttpContext context) =>
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.StartAsync();
                _listening.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
                catch (OperationCanceledException) { _ended.TrySetResult(); }
            });
            _host.MapPost("/", async (HttpContext context) =>
            {
                var request = (await JsonNode.ParseAsync(context.Request.Body))!;
                if (request["id"] is not { } id) return Results.Accepted();
                context.Response.Headers["Mcp-Session-Id"] = "synthetic-upstream";
                var result = request["method"]!.GetValue<string>() switch
                {
                    "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}},"serverInfo":{"name":"upstream","version":"1.0"}}""",
                    "tools/list" => """{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}""",
                    _ => """{"content":[{"type":"text","text":"pong"}]}"""
                };
                return Results.Text($$"""{"jsonrpc":"2.0","id":{{id.ToJsonString()}},"result":{{result}}}""", "application/json");
            });
            await _host.StartAsync();
            return _host.Urls.First();
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is not null) await _host.DisposeAsync();
        }
    }
}
