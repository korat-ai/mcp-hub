using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class ToolMetadataTests
{
    [Fact]
    public async Task PaginatedListing_PreservesTitlesHintsAndExistingRoutes()
    {
        var cursors = new List<string?>();
        var backend = await CreateBackendAsync("srv-runbooks", "runbooks", request =>
        {
            var cursor = request.Params?["cursor"]?.GetValue<string>();
            cursors.Add(cursor);
            return cursor switch
            {
                null => """
                    {"tools":[{
                      "name":"inspect",
                      "title":"Inspect runbook",
                      "description":"Read a synthetic runbook",
                      "inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
                      "annotations":{"title":"Lookup instructions","readOnlyHint":true,
                        "destructiveHint":false,"idempotentHint":true,"openWorldHint":false,"futureHint":true},
                      "_meta":{"source":"extra"},"outputSchema":{"type":"object"}
                    }],"nextCursor":"more"}
                    """,
                "more" => """
                    {"tools":[{
                      "name":"describe",
                      "title":"Describe runbook",
                      "annotations":{"title":"Read description","readOnlyHint":false,
                        "destructiveHint":true,"idempotentHint":false,"openWorldHint":true}
                    }]}
                    """,
                _ => throw new InvalidOperationException("Unexpected page cursor.")
            };
        });

        var tools = await backend.ListToolsAsync(default);
        Assert.Equal([null, "more"], cursors);
        Assert.Equal(["inspect", "describe"], tools.Select(tool => tool.OriginalName));
        Assert.Equal(["runbooks__inspect", "runbooks__describe"], tools.Select(tool => tool.NamespacedName));

        var catalog = new AggregateCatalog();
        catalog.SetGranted(backend.ServerId, backend.Slug, "Runbooks", tools);
        catalog.SetUngranted([new("srv-pending", "Pending")]);
        Assert.Equal(3, JsonNode.Parse(catalog.ToolsListJson())!["tools"]!.AsArray().Count);

        AssertTool(catalog, "runbooks__inspect", """
            {
              "name":"runbooks__inspect",
              "title":"Inspect runbook",
              "description":"[Runbooks] Read a synthetic runbook",
              "inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
              "annotations":{"title":"Lookup instructions","readOnlyHint":true,
                "destructiveHint":false,"idempotentHint":true,"openWorldHint":false}
            }
            """);
        AssertTool(catalog, "runbooks__describe", """
            {
              "name":"runbooks__describe",
              "title":"Describe runbook",
              "description":"[Runbooks] ",
              "inputSchema":{"type":"object"},
              "annotations":{"title":"Read description","readOnlyHint":false,
                "destructiveHint":true,"idempotentHint":false,"openWorldHint":true}
            }
            """);
        AssertRoute(catalog, "runbooks__inspect", new(RouteKind.Tool, "runbooks", "inspect", "srv-runbooks"));
        AssertRoute(catalog, "runbooks__describe", new(RouteKind.Tool, "runbooks", "describe", "srv-runbooks"));
        Assert.True(catalog.HasGrantedServer(backend.ServerId));
        Assert.False(catalog.TryResolve("Inspect runbook", out _));
        Assert.False(catalog.TryResolve("Lookup instructions", out _));
        Assert.False(catalog.TryResolve("inspect", out _));

        AssertTool(catalog, "request-access__pending", """
            {
              "name":"request-access__pending",
              "description":"Request access to the 'Pending' MCP server (creates an access request for the owner to approve).",
              "inputSchema":{"type":"object"}
            }
            """);
        AssertRoute(catalog, "request-access__pending", new(RouteKind.RequestAccess, "pending", null, "srv-pending"));
        Assert.False(catalog.HasGrantedServer("srv-pending"));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(",\"title\":null,\"annotations\":null", "")]
    [InlineData(",\"annotations\":{}", "")]
    [InlineData(",\"annotations\":{\"unexpected\":true}", "")]
    [InlineData(",\"annotations\":{\"title\":null,\"readOnlyHint\":null,\"destructiveHint\":null,\"idempotentHint\":null,\"openWorldHint\":null}", "")]
    [InlineData(",\"title\":17,\"annotations\":{\"title\":true,\"readOnlyHint\":\"false\",\"destructiveHint\":0,\"idempotentHint\":[],\"openWorldHint\":{}}", "")]
    [InlineData(",\"title\":\"Own title\",\"annotations\":[{\"readOnlyHint\":true}]", ",\"title\":\"Own title\"")]
    [InlineData(",\"title\":{},\"annotations\":{\"title\":\"Annotation only\"}", ",\"annotations\":{\"title\":\"Annotation only\"}")]
    [InlineData(",\"title\":null,\"annotations\":{\"title\":17,\"readOnlyHint\":true,\"idempotentHint\":false}",
        ",\"annotations\":{\"readOnlyHint\":true,\"idempotentHint\":false}")]
    [InlineData(",\"annotations\":{\"readOnlyHint\":\"true\",\"destructiveHint\":false,\"idempotentHint\":true,\"openWorldHint\":null}",
        ",\"annotations\":{\"destructiveHint\":false,\"idempotentHint\":true}")]
    [InlineData(",\"title\":\"Own title\",\"annotations\":{\"title\":\"Annotation title\",\"readOnlyHint\":false,\"destructiveHint\":null,\"idempotentHint\":\"true\",\"openWorldHint\":true,\"extra\":42}",
        ",\"title\":\"Own title\",\"annotations\":{\"title\":\"Annotation title\",\"readOnlyHint\":false,\"openWorldHint\":true}")]
    public async Task OptionalMetadata_OnlyEmitsValidKnownFields(string upstreamMetadata, string expectedMetadata)
    {
        var backend = await CreateBackendAsync("srv-runbooks", "runbooks", _ =>
            "{\"tools\":[{\"name\":\"inspect\"" + upstreamMetadata + "}]}");
        var catalog = new AggregateCatalog();
        catalog.SetGranted(backend.ServerId, backend.Slug, "Runbooks", await backend.ListToolsAsync(default));

        AssertTool(catalog, "runbooks__inspect",
            """{"name":"runbooks__inspect","description":"[Runbooks] ","inputSchema":{"type":"object"}"""
            + expectedMetadata + "}");
    }

    [Fact]
    public async Task Replacement_ClearsPriorMetadataAndKeepsSameNameSourcesIndependent()
    {
        var firstPage = """
            {"tools":[{"name":"inspect","title":"First title","annotations":{"title":"First annotation",
              "readOnlyHint":true,"destructiveHint":false,"idempotentHint":true,"openWorldHint":false},
              "inputSchema":{"type":"object","properties":{"id":{"type":"string"}}}}]}
            """;
        var first = await CreateBackendAsync("srv-first", "first", _ => firstPage);
        var second = await CreateBackendAsync("srv-second", "second", _ => """
            {"tools":[{"name":"inspect","title":"Second title","annotations":{"title":"Second annotation",
              "readOnlyHint":false,"destructiveHint":true,"idempotentHint":false,"openWorldHint":true}}]}
            """);
        var catalog = new AggregateCatalog();
        var firstTools = await first.ListToolsAsync(default);
        catalog.SetGranted(first.ServerId, first.Slug, "First", firstTools);

        // Registering is a snapshot. Mutating the backend's schema must not mutate
        // the cached catalog when another source is registered and the JSON is rebuilt.
        Assert.Single(firstTools).Schema!["properties"]!["id"]!["type"] = "number";
        catalog.SetGranted(second.ServerId, second.Slug, "Second", await second.ListToolsAsync(default));

        AssertTool(catalog, "first__inspect", """
            {"name":"first__inspect","description":"[First] ","title":"First title",
              "inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
              "annotations":{"title":"First annotation","readOnlyHint":true,"destructiveHint":false,
                "idempotentHint":true,"openWorldHint":false}}
            """);
        var expectedSecond = """
            {"name":"second__inspect","description":"[Second] ","title":"Second title",
              "inputSchema":{"type":"object"},"annotations":{"title":"Second annotation",
                "readOnlyHint":false,"destructiveHint":true,"idempotentHint":false,"openWorldHint":true}}
            """;
        AssertTool(catalog, "second__inspect", expectedSecond);

        firstPage = """{"tools":[{"name":"inspect","description":"Replacement"}]}""";
        catalog.SetGranted(first.ServerId, first.Slug, "First", await first.ListToolsAsync(default));

        AssertTool(catalog, "first__inspect", """
            {"name":"first__inspect","description":"[First] Replacement","inputSchema":{"type":"object"}}
            """);
        AssertTool(catalog, "second__inspect", expectedSecond);
        AssertRoute(catalog, "first__inspect", new(RouteKind.Tool, "first", "inspect", "srv-first"));
        AssertRoute(catalog, "second__inspect", new(RouteKind.Tool, "second", "inspect", "srv-second"));
    }

    private static void AssertTool(AggregateCatalog catalog, string name, string expectedJson)
    {
        var tools = JsonNode.Parse(catalog.ToolsListJson())!["tools"]!.AsArray();
        var tool = Assert.Single(tools, node => node?["name"]?.GetValue<string>() == name);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), tool),
            $"Expected {expectedJson}, actual {tool!.ToJsonString()}");
    }

    private static void AssertRoute(AggregateCatalog catalog, string name, ToolRoute expected)
    {
        Assert.True(catalog.TryResolve(name, out var route));
        Assert.Equal(expected, route);
    }

    private static async Task<SpaceBackendSession> CreateBackendAsync(string serverId, string slug,
        Func<JsonRpcMessage, string> listReply)
    {
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            serverId, slug, $"synthetic-{slug}");
        Forward(backend) = async (_, frame, ct) =>
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            if (request.Method == "notifications/initialized")
            {
                Assert.True(request.IsNotification);
                return FrameForwardOutcome.Delivered;
            }

            var result = request.Method switch
            {
                "initialize" => """{"capabilities":{"tools":{}}}""",
                "tools/list" => listReply(request),
                _ => throw new InvalidOperationException("Unexpected synthetic backend operation.")
            };
            var reply = JsonRpcMessage.Result(request.Id, result) + "\n";
            await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(reply), 0, ct);
            return FrameForwardOutcome.Delivered;
        };
        await backend.InitializeAsync(default);
        return backend;
    }

    // Replace only the transport delegate, as in MemberCatalogTests. The
    // session still sends requests and parses upstream JSON-RPC responses.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_forwardFrame")]
    private static extern ref Func<NodeId, RelayFrame, CancellationToken, Task<FrameForwardOutcome>>
        Forward(SpaceBackendSession backend);
}
