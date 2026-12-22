using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cli.Mcp.Aggregation;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed class ToolMetadataTests
{
    [Fact]
    public async Task Listing_preserves_titles_and_explicit_booleans_without_copying_extensions()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """
            [
              {
                "name": "read_runbook", "description": "Read a runbook", "title": "Runbook",
                "inputSchema": {"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]},
                "annotations": {"title": "Read instructions", "readOnlyHint": true, "destructiveHint": false,
                  "idempotentHint": true, "openWorldHint": false, "extra": "ignored"},
                "_meta": {"note": "ignored"}
              },
              {
                "name": "simulate", "description": "Simulate a change", "title": "Simulation",
                "annotations": {"title": "Preview change", "readOnlyHint": false, "destructiveHint": true,
                  "idempotentHint": false, "openWorldHint": true}
              }
            ]
            """);

        await source.PublishAsync(catalog, "Runbooks");

        AssertJson("""
            {
              "name": "runbooks__read_runbook", "description": "[Runbooks] Read a runbook", "title": "Runbook",
              "inputSchema": {"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]},
              "annotations": {"title": "Read instructions", "readOnlyHint": true, "destructiveHint": false,
                "idempotentHint": true, "openWorldHint": false}
            }
            """, FindTool(catalog, "runbooks__read_runbook"));
        AssertJson("""
            {
              "name": "runbooks__simulate", "description": "[Runbooks] Simulate a change", "title": "Simulation",
              "inputSchema": {"type": "object"},
              "annotations": {"title": "Preview change", "readOnlyHint": false, "destructiveHint": true,
                "idempotentHint": false, "openWorldHint": true}
            }
            """, FindTool(catalog, "runbooks__simulate"));

        Assert.True(catalog.TryResolve("runbooks__read_runbook", out var readRoute));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "runbooks", "read_runbook", "s1"), readRoute);
        Assert.True(catalog.TryResolve("runbooks__simulate", out var simulateRoute));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "runbooks", "simulate", "s1"), simulateRoute);
        Assert.False(catalog.TryResolve("Read instructions", out _));
        Assert.False(catalog.TryResolve("Simulation", out _));
    }

    [Fact]
    public async Task Listing_omits_malformed_values_and_preserves_valid_siblings()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """
            [
              {
                "name": "invalid_hints", "title": ["invalid"],
                "annotations": {"title": "Valid annotation title", "readOnlyHint": "true", "destructiveHint": null,
                  "idempotentHint": 1, "openWorldHint": {}}
              },
              {
                "name": "mixed", "title": "Valid tool title",
                "annotations": {"title": 12, "readOnlyHint": false, "openWorldHint": "false"}
              },
              {"name": "invalid_annotations", "title": "Standalone title", "annotations": []},
              {"name": "absent"}
            ]
            """);

        await source.PublishAsync(catalog, "Runbooks");

        AssertJson("""{"title": "Valid annotation title"}""", FindTool(catalog, "runbooks__invalid_hints")["annotations"]!);
        Assert.False(FindTool(catalog, "runbooks__invalid_hints").ContainsKey("title"));
        var mixed = FindTool(catalog, "runbooks__mixed");
        Assert.Equal("Valid tool title", mixed["title"]!.GetValue<string>());
        AssertJson("""{"readOnlyHint": false}""", mixed["annotations"]!);
        var invalidAnnotations = FindTool(catalog, "runbooks__invalid_annotations");
        Assert.Equal("Standalone title", invalidAnnotations["title"]!.GetValue<string>());
        Assert.False(invalidAnnotations.ContainsKey("annotations"));
        var absent = FindTool(catalog, "runbooks__absent");
        Assert.False(absent.ContainsKey("title"));
        Assert.False(absent.ContainsKey("annotations"));
    }

    [Fact]
    public async Task Refresh_replaces_one_sources_metadata_and_preserves_other_sources_and_stubs()
    {
        var catalog = new AggregateCatalog();
        catalog.SetUngranted([new ServerDescriptor("s3", "Archive", true)]);
        var stubs = JsonNode.Parse(catalog.ToolsListJson())!["tools"]!.AsArray();
        var first = new ScriptedListing("s1", "first", """
            [{"name": "read_runbook", "title": "First title",
              "annotations": {"title": "First annotation", "readOnlyHint": true}}, {"name": "old"}]
            """, """
            [{"name": "read_runbook"}]
            """);
        var second = new ScriptedListing("s2", "second", """
            [{"name": "read_runbook", "title": "Second title",
              "annotations": {"title": "Second annotation", "readOnlyHint": false}}]
            """);

        await first.PublishAsync(catalog, "First");
        await second.PublishAsync(catalog, "Second");
        Assert.Equal("First title", FindTool(catalog, "first__read_runbook")["title"]!.GetValue<string>());
        AssertJson("""{"title": "First annotation", "readOnlyHint": true}""",
            FindTool(catalog, "first__read_runbook")["annotations"]!);
        var secondBefore = FindTool(catalog, "second__read_runbook");
        Assert.Equal("Second title", secondBefore["title"]!.GetValue<string>());
        AssertJson("""{"title": "Second annotation", "readOnlyHint": false}""", secondBefore["annotations"]!);

        await first.PublishAsync(catalog, "First");

        var refreshed = FindTool(catalog, "first__read_runbook");
        Assert.False(refreshed.ContainsKey("title"));
        Assert.False(refreshed.ContainsKey("annotations"));
        Assert.False(catalog.TryResolve("first__old", out _));
        Assert.DoesNotContain(JsonNode.Parse(catalog.ToolsListJson())!["tools"]!.AsArray(),
            tool => tool!["name"]!.GetValue<string>() == "first__old");
        Assert.True(JsonNode.DeepEquals(secondBefore, FindTool(catalog, "second__read_runbook")));
        Assert.True(catalog.TryResolve("first__read_runbook", out var firstRoute));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "first", "read_runbook", "s1"), firstRoute);
        Assert.True(catalog.TryResolve("second__read_runbook", out var secondRoute));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "second", "read_runbook", "s2"), secondRoute);
        foreach (var stub in stubs)
        {
            Assert.True(JsonNode.DeepEquals(stub, FindTool(catalog, stub!["name"]!.GetValue<string>())));
        }
        Assert.True(catalog.TryResolve("request-access__archive", out var requestRoute));
        Assert.Equal(new ToolRoute(RouteKind.RequestAccess, "archive", null, "s3"), requestRoute);
    }

    private static JsonObject FindTool(AggregateCatalog catalog, string name) =>
        JsonNode.Parse(catalog.ToolsListJson())!["tools"]!.AsArray()
            .Single(tool => tool!["name"]!.GetValue<string>() == name)!.AsObject();

    private static void AssertJson(string expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected}; actual {actual}");

    // Replies to each listing request in memory through the same response decoder used by BackendSession.
    private sealed class ScriptedListing : IGatewayConnection
    {
        private readonly Queue<string> _listings;
        private readonly BackendSession _session;

        public ScriptedListing(string serverId, string slug, params string[] listings)
        {
            _listings = new Queue<string>(listings);
            _session = new BackendSession(this, serverId, slug, $"session-{serverId}");
        }

        public async Task PublishAsync(AggregateCatalog catalog, string displayName)
        {
            var tools = await _session.ListToolsAsync(default, TimeSpan.FromSeconds(5));
            catalog.SetGranted(_session.ServerId, _session.Slug, displayName, tools);
        }

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default)
        {
            Assert.Equal(_session.SessionId, sessionId);
            var request = JsonNode.Parse(Encoding.UTF8.GetString(ciphertext.Span))!.AsObject();
            Assert.Equal("tools/list", request["method"]!.GetValue<string>());
            var reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["result"] = new JsonObject { ["tools"] = JsonNode.Parse(_listings.Dequeue()) }
            };
            _session.OnInboundBytes(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            return Task.CompletedTask;
        }

        public ChannelReader<GatewayToNodeMessage> IncomingMessages => throw new NotSupportedException();
        public Task SendRequestSessionAsync(string requestId, string agentClientId, string mcpServerId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendHeartbeatAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendE2eKeyOfferAsync(string sessionId, uint version, string curve, byte[] pubKey, byte[] salt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendE2eKeyConfirmAsync(string sessionId, byte[] confirmTag,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendCloseSessionAsync(string sessionId, string reason,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
}
