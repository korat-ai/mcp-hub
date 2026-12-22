using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Google.Protobuf;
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

        Assert.False(Assert.Single(source.Requests).ContainsKey("params"));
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

    [Fact]
    public async Task Listing_follows_opaque_cursors_and_preserves_later_tool_metadata_and_routes()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """
            {"result":{"tools":[{"name":"inspect"}],"nextCursor":" token+/=?\"\\雪 "}}
            """, """
            {"result":{"tools":[{"name":"rollback","title":"Synthetic release rollback runbook",
              "annotations":{"title":"Read rollback instructions","readOnlyHint":true}}],"nextCursor":" next "}}
            """, """
            {"result":{"tools":[],"nextCursor":" "}}
            """, """
            {"result":{"tools":[],"nextCursor":null}}
            """);

        await source.PublishAsync(catalog, "Runbooks");

        Assert.Equal(4, source.Requests.Count);
        Assert.False(source.Requests[0].ContainsKey("params"));
        Assert.Equal(new[] { " token+/=?\"\\雪 ", " next ", " " }, source.Requests.Skip(1)
            .Select(request => request["params"]!["cursor"]!.GetValue<string>()));
        Assert.All(source.Requests.Skip(1), request => Assert.Single(request["params"]!.AsObject()));
        Assert.Equal(new[] { "inspect", "rollback" }, source.Tools.Select(tool => tool.OriginalName));
        AssertJson("""
            {"name":"runbooks__inspect","description":"[Runbooks] ","inputSchema":{"type":"object"}}
            """, FindTool(catalog, "runbooks__inspect"));
        AssertJson("""
            {"name":"runbooks__rollback","title":"Synthetic release rollback runbook",
              "description":"[Runbooks] ","inputSchema":{"type":"object"},
              "annotations":{"title":"Read rollback instructions","readOnlyHint":true}}
            """, FindTool(catalog, "runbooks__rollback"));
        Assert.True(catalog.TryResolve("runbooks__rollback", out var route));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "runbooks", "rollback", "s1"), route);
    }

    [Fact]
    public async Task Completed_empty_listing_removes_the_previous_snapshot()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """[{"name":"old"}]""",
            """{"result":{"tools":[],"nextCursor":"more"}}""", "[]");
        await source.PublishAsync(catalog, "Runbooks");
        Assert.True(catalog.TryResolve("runbooks__old", out _));

        await source.PublishAsync(catalog, "Runbooks");

        Assert.Equal(3, source.Requests.Count);
        Assert.Equal("more", source.Requests[^1]["params"]!["cursor"]!.GetValue<string>());
        Assert.Empty(source.Tools);
        Assert.False(catalog.TryResolve("runbooks__old", out _));
        Assert.Equal(new AggregateCatalog().ToolsListJson(), catalog.ToolsListJson());
    }

    [Theory]
    [InlineData("""{"error":{"code":-32603,"message":"fixture-error"}}""")]
    [InlineData("""{"result":{"tools":[]},"error":{"code":-32603,"message":"fixture-error"}}""")]
    [InlineData("""{"result":null}""")]
    [InlineData("""{"result":[]}""")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"tools":null}}""")]
    [InlineData("""{"result":{"tools":{}}}""")]
    [InlineData("""[null]""")]
    [InlineData("""["not a tool"]""")]
    [InlineData("""[{}]""")]
    [InlineData("""[{"name":null}]""")]
    [InlineData("""[{"name":4}]""")]
    [InlineData("""[{"name":""}]""")]
    [InlineData("""[{"name":"   "}]""")]
    [InlineData("""[{"name":"fixture-tool","description":3}]""")]
    [InlineData("""[{"name":"fixture-tool","inputSchema":[]}]""")]
    [InlineData("""[{"name":"one"},{"name":"one"}]""")]
    [InlineData("""[{"name":"fixture-new"}]""")]
    [InlineData("""{"result":{"tools":[],"nextCursor":""}}""")]
    [InlineData("""{"result":{"tools":[],"nextCursor":1}}""")]
    [InlineData("""{"result":{"tools":[],"nextCursor":{}}}""")]
    [InlineData("""{"result":{"tools":[],"nextCursor":"fixture-cursor"}}""")]
    public async Task Invalid_later_page_preserves_the_complete_snapshot(string invalidPage)
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """[{"name":"old","title":"Old"}]""",
            """{"result":{"tools":[{"name":"fixture-new"}],"nextCursor":"fixture-cursor"}}""", invalidPage);
        await source.PublishAsync(catalog, "Runbooks");
        var previous = catalog.ToolsListJson();
        var previousTools = source.Tools;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => source.PublishAsync(catalog, "Runbooks"));

        Assert.Equal(3, source.Requests.Count);
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());
        Assert.True(catalog.TryResolve("runbooks__old", out _));
        Assert.False(catalog.TryResolve("runbooks__fixture-new", out _));
        Assert.DoesNotContain("fixture-", failure.ToString());
    }

    [Fact]
    public async Task Cursor_cycle_is_rejected_even_if_the_repeat_is_not_the_previous_cursor()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks",
            """{"result":{"tools":[],"nextCursor":"one"}}""",
            """{"result":{"tools":[],"nextCursor":"two"}}""",
            """{"result":{"tools":[],"nextCursor":"one"}}""");
        var previous = catalog.ToolsListJson();

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.PublishAsync(catalog, "Runbooks"));

        Assert.Equal(3, source.Requests.Count);
        Assert.Empty(source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Listing_is_bounded_to_one_hundred_pages(bool moreAfterLimit)
    {
        var catalog = new AggregateCatalog();
        var pages = Enumerable.Range(1, 99).Select(page => Page("[]", $"page-{page}"))
            .Append(Page("""[{"name":"last"}]""", moreAfterLimit ? "page-100" : null)).ToArray();
        var source = new ScriptedListing("s1", "runbooks", pages);
        var previous = catalog.ToolsListJson();

        if (moreAfterLimit)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.PublishAsync(catalog, "Runbooks"));
            Assert.Equal(previous, catalog.ToolsListJson());
            Assert.Empty(source.Tools);
        }
        else
        {
            await source.PublishAsync(catalog, "Runbooks");
            Assert.Equal("last", Assert.Single(source.Tools).OriginalName);
            Assert.True(catalog.TryResolve("runbooks__last", out _));
        }
        Assert.Equal(100, source.Requests.Count);
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(10_001)]
    public async Task Listing_is_bounded_to_ten_thousand_total_items(int itemCount)
    {
        var catalog = new AggregateCatalog();
        var first = ToolArray(0, 5_000);
        var second = ToolArray(5_000, itemCount - 5_000);
        var source = new ScriptedListing("s1", "runbooks", Page(first, "more"), second);
        var previous = catalog.ToolsListJson();

        if (itemCount > 10_000)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.PublishAsync(catalog, "Runbooks"));
            Assert.Empty(source.Tools);
            Assert.Equal(previous, catalog.ToolsListJson());
        }
        else
        {
            await source.PublishAsync(catalog, "Runbooks");
            Assert.Equal(itemCount, source.Tools.Count);
            Assert.True(catalog.TryResolve("runbooks__tool-0", out _));
            Assert.True(catalog.TryResolve("runbooks__tool-9999", out _));
        }
        Assert.Equal(2, source.Requests.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Listing_is_bounded_to_eight_mebibytes_of_total_response_data(int bytesOverLimit)
    {
        const int limit = 8 * 1024 * 1024;
        var catalog = new AggregateCatalog();
        var first = Page("[]", "more", new string('x', limit / 2));
        var second = Page("""[{"name":"last"}]""", padding: "雪");
        int overhead = ScriptedListing.ResponseByteCount(first, 1) + ScriptedListing.ResponseByteCount(second, 2);
        second = Page("""[{"name":"last"}]""", padding: "雪" + new string('x', limit - overhead + bytesOverLimit));
        var source = new ScriptedListing("s1", "runbooks", first, second);
        var previous = catalog.ToolsListJson();

        if (bytesOverLimit > 0)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.PublishAsync(catalog, "Runbooks"));
            Assert.Empty(source.Tools);
            Assert.Equal(previous, catalog.ToolsListJson());
        }
        else
        {
            await source.PublishAsync(catalog, "Runbooks");
            Assert.Equal("last", Assert.Single(source.Tools).OriginalName);
            Assert.True(catalog.TryResolve("runbooks__last", out _));
        }
        Assert.Equal(2, source.Requests.Count);
        Assert.Equal(limit + bytesOverLimit, source.ResponseBytes);
        Assert.True(source.WireResponseBytes > source.ResponseBytes);
    }

    [Fact]
    public async Task Cancellation_at_the_second_request_does_not_publish_partial_changes()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """[{"name":"old"}]""",
            Page("""[{"name":"new"}]""", "more"), """[{"name":"last"}]""");
        await source.PublishAsync(catalog, "Runbooks");
        var previous = catalog.ToolsListJson();
        var previousTools = source.Tools;
        using var cancellation = new CancellationTokenSource();
        source.OnRequest = count => { if (count == 3) cancellation.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.PublishAsync(catalog, "Runbooks", cancellation.Token));

        Assert.Equal(3, source.Requests.Count);
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());
    }

    [Fact]
    public async Task Expired_discovery_and_timeout_on_a_later_page_preserve_the_previous_snapshot()
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """[{"name":"old"}]""",
            Page("""[{"name":"new"}]""", "more"));
        await source.PublishAsync(catalog, "Runbooks");
        var previous = catalog.ToolsListJson();
        var previousTools = source.Tools;

        await Assert.ThrowsAsync<TimeoutException>(() =>
            source.PublishAsync(catalog, "Runbooks", timeout: TimeSpan.Zero));
        Assert.Single(source.Requests);
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());

        source.OnRequest = count => { if (count == 3) throw new TimeoutException(); };
        await Assert.ThrowsAsync<TimeoutException>(() => source.PublishAsync(catalog, "Runbooks"));

        Assert.Equal(3, source.Requests.Count);
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());
    }

    [Fact]
    public async Task Discovery_deadline_is_shared_by_all_pages()
    {
        var clock = new ManualClock(TimeSpan.FromSeconds(5));
        var source = new ScriptedListing("s1", "runbooks", Page("[]", "more"),
            """[{"name":"late"}]""");
        source.OnRequest = _ =>
        {
            // Each page fits into a 10-second budget on its own.
            clock.Elapse(TimeSpan.FromSeconds(6));
            clock.FireDueTimers();
        };
        await Assert.ThrowsAsync<TimeoutException>(() =>
            source.PublishAsync(new AggregateCatalog(), "Runbooks",
                timeout: TimeSpan.FromSeconds(10), discoveryClock: clock));
        Assert.Equal(2, source.Requests.Count);
        Assert.Empty(source.Tools);
        Assert.False(source.LastTransportToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocked_send_stops_on_deadline_or_cancellation_and_cannot_publish_a_late_reply(bool cancel)
    {
        var catalog = new AggregateCatalog();
        var source = new ScriptedListing("s1", "runbooks", """[{"name":"old"}]""",
            Page("""[{"name":"partial"}]""", "more"), """[{"name":"late"}]""",
            """[{"name":"recovered"}]""");
        await source.PublishAsync(catalog, "Runbooks");
        var previous = catalog.ToolsListJson();
        var previousTools = source.Tools;
        using var cancellation = new CancellationTokenSource();
        var blockedSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? lateReply = null;
        source.SendReplyAsync = (requestNumber, deliverReply) =>
        {
            if (requestNumber == 3)
            {
                lateReply = deliverReply;
                return blockedSend.Task;
            }
            deliverReply();
            return Task.CompletedTask;
        };

        var clock = new ManualClock(TimeSpan.FromSeconds(5));
        var discovery = source.PublishAsync(catalog, "Runbooks", cancellation.Token,
            BackendSession.HandshakeTimeout, clock);
        Assert.NotNull(lateReply);
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery).WaitAsync(TimeSpan.FromSeconds(5));
        }
        else
        {
            clock.Elapse(BackendSession.HandshakeTimeout);
            clock.FireDueTimers();
            await Assert.ThrowsAsync<TimeoutException>(() => discovery).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(3, source.Requests.Count);
        Assert.Equal(cancel, source.LastTransportToken.IsCancellationRequested);
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());

        // The transport ignored cancellation. Its late response and send completion/fault can
        // arrive after the discovery has already failed and must not mutate that snapshot.
        lateReply();
        if (cancel) blockedSend.SetResult();
        else blockedSend.SetException(new InvalidOperationException("Synthetic late send fault"));
        Assert.Same(previousTools, source.Tools);
        Assert.Equal(previous, catalog.ToolsListJson());

        source.SendReplyAsync = null;
        await source.PublishAsync(catalog, "Runbooks");
        Assert.Equal("recovered", Assert.Single(source.Tools).OriginalName);
        Assert.True(catalog.TryResolve("runbooks__recovered", out _));
        Assert.False(catalog.TryResolve("runbooks__old", out _));
        Assert.False(catalog.TryResolve("runbooks__partial", out _));
        Assert.False(catalog.TryResolve("runbooks__late", out _));
        Assert.False(source.Requests[^1].ContainsKey("params"));
    }

    [Fact]
    public async Task Failed_discovery_does_not_cancel_the_shared_writer_or_wait_for_its_close()
    {
        var connection = new SharedWriterGateway();
        var guard = TimeSpan.FromSeconds(10);
        var clock = new ManualClock(guard);
        await using var manager = new BackendSessionManager(connection, "agent", discoveryClock: clock);
        var catalog = new AggregateCatalog();
        var existing = await manager.OpenAsync(new ServerDescriptor("existing", "Existing", true),
            "existing", default).WaitAsync(guard);
        catalog.SetGranted("existing", "existing", "Existing", existing);
        Assert.Equal(1, manager.SessionCount);
        var originalCatalog = catalog.ToolsListJson();

        var failed = manager.OpenAsync(new ServerDescriptor("stalled", "Stalled", true), "stalled", default);
        try
        {
            var transportToken = await connection.StalledWriteEntered.Task.WaitAsync(guard);
            // Expire only the stalled discovery. Healthy handshakes retain their normal budget.
            clock.Elapse(BackendSession.HandshakeTimeout);
            clock.FireDueTimers();
            await connection.CloseAttempted.Task.WaitAsync(guard);
            Assert.Same(failed, await Task.WhenAny(failed, Task.Delay(guard)));
            await Assert.ThrowsAsync<TimeoutException>(() => failed);
            Assert.False(transportToken.IsCancellationRequested);
            Assert.False(connection.CloseCompleted.Task.IsCompleted);
            Assert.Equal(1, manager.SessionCount);
        }
        finally
        {
            connection.ReleaseWriter.TrySetResult();
        }

        // The queued close and the successful peer both pass through the same released writer.
        await connection.CloseCompleted.Task.WaitAsync(guard);
        var peer = await manager.OpenAsync(new ServerDescriptor("peer", "Peer", true),
            "peer", default).WaitAsync(guard);
        Assert.Equal(2, manager.SessionCount);
        Assert.Equal(originalCatalog, catalog.ToolsListJson());
        catalog.SetGranted("peer", "peer", "Peer", peer);
        Assert.Equal("peer__read_runbook", Assert.Single(peer).NamespacedName);
        Assert.True(catalog.TryResolve("peer__read_runbook", out var route));
        Assert.Equal(new ToolRoute(RouteKind.Tool, "peer", "read_runbook", "peer"), route);
        Assert.True(catalog.TryResolve("existing__read_runbook", out _));
        Assert.False(catalog.TryResolve("stalled__partial", out _));
    }

    private static string Page(string tools, string? cursor = null, string? padding = null)
    {
        var result = new JsonObject { ["tools"] = JsonNode.Parse(tools) };
        if (cursor is not null) result["nextCursor"] = cursor;
        if (padding is not null) result["padding"] = padding;
        return new JsonObject { ["result"] = result }.ToJsonString();
    }

    private static string ToolArray(int start, int count) => "[" + string.Join(',',
        Enumerable.Range(start, count).Select(index => $$"""{"name":"tool-{{index}}"}""")) + "]";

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
        public List<JsonObject> Requests { get; } = [];
        public IReadOnlyList<ToolInfo> Tools => _session.Tools;
        public Action<int>? OnRequest { get; set; }
        public Func<int, Action, Task>? SendReplyAsync { get; set; }
        public CancellationToken LastTransportToken { get; private set; }
        public int ResponseBytes { get; private set; }
        public int WireResponseBytes { get; private set; }

        public ScriptedListing(string serverId, string slug, params string[] listings)
        {
            _listings = new Queue<string>(listings);
            _session = new BackendSession(this, serverId, slug, $"session-{serverId}");
        }

        public async Task PublishAsync(AggregateCatalog catalog, string displayName,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            TimeProvider? discoveryClock = null)
        {
            var tools = await _session.ListToolsAsync(cancellationToken, timeout ?? TimeSpan.FromSeconds(5),
                discoveryClock);
            catalog.SetGranted(_session.ServerId, _session.Slug, displayName, tools);
        }

        private static string Response(string listing, JsonNode id)
        {
            var payload = JsonNode.Parse(listing);
            var reply = payload is JsonArray
                ? new JsonObject { ["result"] = new JsonObject { ["tools"] = payload } }
                : payload!.AsObject();
            reply["jsonrpc"] = "2.0";
            reply["id"] = id.DeepClone();
            return reply.ToJsonString();
        }

        public static int ResponseByteCount(string listing, int id) =>
            Encoding.UTF8.GetByteCount(JsonRpcMessage.Parse(Response(listing, JsonValue.Create(id)!)).Raw());

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken cancellationToken = default)
        {
            Assert.Equal(_session.SessionId, sessionId);
            LastTransportToken = cancellationToken;
            var request = JsonNode.Parse(Encoding.UTF8.GetString(ciphertext.Span))!.AsObject();
            Assert.Equal("tools/list", request["method"]!.GetValue<string>());
            Requests.Add(request);
            OnRequest?.Invoke(Requests.Count);
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotEmpty(_listings);
            var reply = Response(_listings.Dequeue(), request["id"]!);
            // Exercise the same compact JSON-RPC envelope accounting even when the service
            // sends insignificant whitespace; newline framing is not part of response.Raw().
            reply = reply.Insert(1, "  ");
            var bytes = Encoding.UTF8.GetBytes(reply + "\n");
            ResponseBytes += Encoding.UTF8.GetByteCount(JsonRpcMessage.Parse(reply).Raw());
            WireResponseBytes += bytes.Length - 1;
            void DeliverReply() => _session.OnInboundBytes(bytes);
            if (SendReplyAsync is not null) return SendReplyAsync(Requests.Count, DeliverReply);
            DeliverReply();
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

    // Models a single transport writer shared by all sessions and best-effort close messages.
    // The stalled send deliberately ignores cancellation while holding the writer.
    private sealed class SharedWriterGateway : IGatewayConnection
    {
        private readonly Channel<GatewayToNodeMessage> _incoming = Channel.CreateUnbounded<GatewayToNodeMessage>();
        private readonly SemaphoreSlim _writer = new(1);
        public TaskCompletionSource<CancellationToken> StalledWriteEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWriter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CloseAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CloseCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChannelReader<GatewayToNodeMessage> IncomingMessages => _incoming.Reader;

        private async Task WriteAsync(Func<Task> write, CancellationToken ct)
        {
            await _writer.WaitAsync(ct);
            try { await write(); }
            finally { _writer.Release(); }
        }

        public Task SendRequestSessionAsync(string requestId, string agentClientId, string mcpServerId,
            CancellationToken ct = default) => WriteAsync(() =>
        {
            Assert.True(_incoming.Writer.TryWrite(new GatewayToNodeMessage
            {
                SessionOpened = new SessionOpened
                {
                    RequestId = requestId, SessionId = mcpServerId, PeerSupportsE2E = false
                }
            }));
            return Task.CompletedTask;
        }, ct);

        public Task SendFrameAsync(string sessionId, ReadOnlyMemory<byte> ciphertext, ulong sequenceNumber,
            string direction, CancellationToken ct = default) => WriteAsync(async () =>
        {
            var request = JsonRpcMessage.Parse(Encoding.UTF8.GetString(ciphertext.Span));
            if (request.Id is not { } id) return;
            var result = "{}";
            if (request.Method == "tools/list")
            {
                if (sessionId == "stalled" && request.Params is null)
                {
                    result = """{"tools":[{"name":"partial"}],"nextCursor":"more"}""";
                }
                else if (sessionId == "stalled")
                {
                    Assert.Equal("more", request.Params!["cursor"]!.GetValue<string>());
                    StalledWriteEntered.TrySetResult(ct);
                    await ReleaseWriter.Task;
                    result = """{"tools":[{"name":"late"}]}""";
                }
                else
                {
                    result = """{"tools":[{"name":"read_runbook"}]}""";
                }
            }
            Assert.True(_incoming.Writer.TryWrite(new GatewayToNodeMessage
            {
                Frame = new RelayFrame
                {
                    SessionId = sessionId,
                    Ciphertext = ByteString.CopyFrom(Encoding.UTF8.GetBytes(JsonRpcMessage.Result(id, result) + "\n"))
                }
            }));
        }, ct);

        public Task SendCloseSessionAsync(string sessionId, string reason, CancellationToken ct = default)
        {
            Assert.Equal("stalled", sessionId);
            CloseAttempted.TrySetResult();
            return WriteAsync(() =>
            {
                CloseCompleted.TrySetResult();
                return Task.CompletedTask;
            }, ct);
        }

        public Task SendHeartbeatAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendE2eFrameAsync(string sessionId, ReadOnlyMemory<byte> wirePayload, ulong sequenceNumber,
            string direction, FrameMetadata meta, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendE2eKeyOfferAsync(string sessionId, uint version, string curve, byte[] pubKey, byte[] salt,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendE2eKeyConfirmAsync(string sessionId, byte[] confirmTag,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
}
