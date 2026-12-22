using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Runbooks.Example;

namespace Korat.Publisher.Tests;

public sealed partial class PublisherTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task TypedHandlerConformsToPortableRunbooksFixture()
    {
        using var fixture = LoadFixture();
        await using var link = new InMemoryMcp(RunbooksPublisher.Create());
        await using var client = await link.ConnectAsync();

        await AssertRunbooksAsync(client, fixture.RootElement);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingMcpConformsAndCannotReachUnselectedTool(bool reviewed)
    {
        using var fixture = LoadFixture();
        var root = fixture.RootElement;
        var selected = root.GetProperty("tool").Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
        var hidden = new Tool { Name = "hidden", InputSchema = selected.InputSchema, Meta = new JsonObject() };
        var upstreamCalls = new List<string>();
        var discoveries = new List<string?>();
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (context, _) =>
            {
                discoveries.Add(context.Params?.Cursor);
                return ValueTask.FromResult(context.Params?.Cursor is null
                    ? new ListToolsResult { Tools = [hidden], NextCursor = "selected" }
                    : new ListToolsResult { Tools = [selected] });
            },
            CallToolHandler = (context, _) =>
            {
                var request = context.Params!;
                Assert.True(JsonElement.DeepEquals(root.GetProperty("arguments"),
                    JsonSerializer.SerializeToElement(request.Arguments)));
                upstreamCalls.Add(request.Name);
                return ValueTask.FromResult(new CallToolResult
                {
                    Content = [new TextContentBlock { Text = root.GetProperty("result").GetRawText() }],
                    StructuredContent = root.GetProperty("result"),
                });
            },
        }));
        await using var upstreamClient = await original.ConnectAsync();
        var endpoint = reviewed
            ? await ExistingMcpPublisher.CreateReviewedAsync("adapter", upstreamClient,
                [root.GetProperty("tool").Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!])
            : await ExistingMcpPublisher.CreateAsync("adapter", upstreamClient, [selected.Name]);
        Assert.Equal([null, "selected"], discoveries);
        await using var published = new InMemoryMcp(endpoint);
        await using var client = await published.ConnectAsync();

        await AssertRunbooksAsync(client, root);
        var denied = await client.CallToolAsync(hidden.Name);
        Assert.True(denied.IsError);
        Assert.Equal([selected.Name], upstreamCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdapterRejectsMissingToolAndCursorCycles(bool cycle)
    {
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
                ValueTask.FromResult(new ListToolsResult { Tools = [], NextCursor = cycle ? "repeat" : null }),
        }));
        await using var client = await original.ConnectAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExistingMcpPublisher.CreateAsync("adapter", client, ["get_runbook"]));
    }

    [Fact]
    public async Task AdapterHidesUpstreamErrorText()
    {
        var tool = CreateTool();
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [tool] }),
            CallToolHandler = (_, _) => ValueTask.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = "synthetic receiver secret" }],
                IsError = true,
            }),
        }));
        await using var upstream = await original.ConnectAsync();
        var endpoint = await ExistingMcpPublisher.CreateAsync("adapter", upstream, [tool.Name]);
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();

        AssertToolError(await client.CallToolAsync(tool.Name), "Upstream tool call failed.");
    }

    [Fact]
    public async Task InvalidArgumentsNeverReachTheTypedHandler()
    {
        var invocations = 0;
        var endpoint = new PublisherBuilder()
            .AddHandler<EchoRequest, string>(CreateTool(), (request, _) =>
            {
                Interlocked.Increment(ref invocations);
                return ValueTask.FromResult(request.Input);
            })
            .Build("strict");
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();

        foreach (var args in new Dictionary<string, object?>[]
        {
            [],
            new() { ["input"] = null },
            new() { ["input"] = 123 },
            new() { ["input"] = "shown", ["unexpected"] = "unexpected" },
        })
        {
            AssertToolError(await client.CallToolAsync("test", args), "Invalid tool arguments.");
        }

        Assert.Equal(0, Volatile.Read(ref invocations));
    }

    [Fact]
    public async Task ArgumentAndResultSizeLimitsKeepSessionUsable()
    {
        var tool = CreateTool();
        var invocations = 0;
        var endpoint = new PublisherBuilder()
            .AddHandler<EchoRequest, string>(tool, (request, _) =>
            {
                Interlocked.Increment(ref invocations);
                return ValueTask.FromResult(request.Input == "large"
                    ? new string('x', PublisherEndpoint.MaxToolBodyBytes)
                    : request.Input);
            })
            .Build("bounded");
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();

        AssertToolError(await CallAsync(client, new string('x', PublisherEndpoint.MaxToolBodyBytes)),
            "Tool arguments exceed the size limit.");
        Assert.Equal(0, Volatile.Read(ref invocations));
        AssertToolError(await CallAsync(client, "large"), "Tool result exceeds the size limit.");
        Assert.Equal("small", Assert.IsType<TextContentBlock>(Assert.Single((await CallAsync(client, "small")).Content)).Text);
    }

    [Fact]
    public async Task DeadlineCancelsWorkAndHoldsCapacityUntilHandlerExits()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = CreateTool();
        var endpoint = new PublisherBuilder()
            .AddHandler<EchoRequest, string>(tool, async (_, ct) =>
            {
                using var registration = ct.Register(() =>
                {
                    observedCancellation.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                });
                entered.SetResult();
                await release.Task;
                return "late result";
            })
            .Build("deadline", maxConcurrentCalls: 1, callTimeout: TimeSpan.FromMilliseconds(200));
        await using var first = new InMemoryMcp(endpoint);
        await using var firstClient = await first.ConnectAsync();
        await using var second = new InMemoryMcp(endpoint);
        await using var secondClient = await second.ConnectAsync();

        try
        {
            var call = CallAsync(firstClient, "slow");
            await entered.Task.WaitAsync(Wait);
            AssertToolError(await call.WaitAsync(Wait), "Publisher tool call timed out.");
            await observedCancellation.Task.WaitAsync(Wait);
            AssertToolError(await CallAsync(secondClient, "busy"), "Publisher is at capacity.");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ClientCancellationReachesTheHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new PublisherBuilder()
            .AddHandler<EchoRequest, string>(CreateTool(), async (_, ct) =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return "";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    observedCancellation.TrySetResult();
                    throw;
                }
            })
            .Build("cancel");
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();
        var requestId = new RequestId("cancel-test");
        var call = client.SendRequestAsync<CallToolRequestParams, CallToolResult>(
            RequestMethods.ToolsCall, new CallToolRequestParams { Name = "test", Arguments = new Dictionary<string, JsonElement>()
            {
                ["input"] = JsonSerializer.SerializeToElement("cancel"),
            } }, requestId: requestId);
        await entered.Task.WaitAsync(Wait);
        await client.SendNotificationAsync(NotificationMethods.CancelledNotification,
            new CancelledNotificationParams { RequestId = requestId });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.AsTask().WaitAsync(Wait));
        await observedCancellation.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task AdapterDeadlineSendsMcpCancellationUpstream()
    {
        var tool = CreateTool();
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [tool] }),
            CallToolHandler = async (_, ct) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new CallToolResult();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    canceled.TrySetResult();
                    throw;
                }
            },
        }));
        await using var upstream = await original.ConnectAsync();
        var endpoint = await ExistingMcpPublisher.CreateAsync("adapter", upstream, [tool.Name],
            callTimeout: TimeSpan.FromMilliseconds(200));
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();

        AssertToolError(await CallAsync(client, "cancel").WaitAsync(Wait), "Publisher tool call timed out.");
        await canceled.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task DisconnectCancelsInFlightWork()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new PublisherBuilder()
            .AddHandler<EchoRequest, string>(CreateTool(), async (_, ct) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return "";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    canceled.TrySetResult();
                    throw;
                }
            })
            .Build("disconnect");
        await using var link = new InMemoryMcp(endpoint);
        await using var client = await link.ConnectAsync();
        using var lifetime = new CancellationTokenSource();
        var call = CallAsync(client, "disconnect", lifetime.Token);

        await entered.Task.WaitAsync(Wait);
        await link.DisconnectAsync();
        await canceled.Task.WaitAsync(Wait);

        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Wait));
    }

    [Fact]
    public async Task FrameAndQueueLimitsCloseTheTransport()
    {
        await using var oversized = new PublisherMessageTransport();
        Assert.False(oversized.TryReceive(new byte[PublisherMessageTransport.MaxMessageBytes + 1]));
        Assert.False(oversized.TryReceive("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""u8));

        await using var queued = new PublisherMessageTransport();
        for (var i = 0; i < PublisherMessageTransport.QueueCapacity; i++)
            Assert.True(queued.TryReceive("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""u8));
        Assert.False(queued.TryReceive("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""u8));

        await using var invalid = new PublisherMessageTransport();
        Assert.False(invalid.TryReceive("[]"u8));
        Assert.False(invalid.TryReceive("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""u8));
    }

    private static async Task ServeUpstreamAsync(
        PublisherMessageTransport transport, CancellationToken cancellationToken, McpServerHandlers handlers)
    {
        await using var server = McpServer.Create(transport, new()
        {
            ServerInfo = new Implementation { Name = "synthetic-upstream", Version = "1" },
            Handlers = handlers,
        });
        await server.RunAsync(cancellationToken);
    }

    private static async Task AssertRunbooksAsync(McpClient client, JsonElement fixture)
    {
        var expectedTool = fixture.GetProperty("tool");
        var name = expectedTool.GetProperty("name").GetString()!;
        var tool = Assert.Single(await client.ListToolsAsync());
        Assert.Equal(name, tool.Name);
        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(JsonElement.DeepEquals(expectedTool.GetProperty("inputSchema"), tool.ProtocolTool.InputSchema));

        var arguments = fixture.GetProperty("arguments").Deserialize<Dictionary<string, object?>>()!;
        var response = await client.CallToolAsync(name, arguments);
        Assert.NotEqual(true, response.IsError);
        var result = response.StructuredContent!.Value;
        Assert.True(JsonElement.DeepEquals(fixture.GetProperty("result"), result));
        Assert.Equal("Synthetic release rollback runbook", result.GetProperty("title").GetString());
        Assert.Equal("SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1", result.GetProperty("marker").GetString());
        var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
        using var textJson = JsonDocument.Parse(text.Text);
        Assert.True(JsonElement.DeepEquals(result, textJson.RootElement));
    }

    private static void AssertToolError(CallToolResult result, string message)
    {
        Assert.True(result.IsError);
        Assert.Equal(message, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static JsonDocument LoadFixture() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "runbooks-v1.json")));

    private static Task<CallToolResult> CallAsync(McpClient client, string input, CancellationToken ct = default) =>
        client.CallToolAsync("test", new Dictionary<string, object?> { ["input"] = input }, cancellationToken: ct).AsTask();

    private static Tool CreateTool() => new()
    {
        Name = "test",
        InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
    };

    public sealed record EchoRequest(string Input);
}
