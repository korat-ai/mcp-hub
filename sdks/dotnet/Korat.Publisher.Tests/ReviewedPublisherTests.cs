using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Korat.Publisher.Tests;

public sealed partial class PublisherTests
{
    [Fact]
    public async Task ReviewedAdapterPreservesTheCompleteDefinitionAndIgnoresSchemaPropertyOrder()
    {
        var reviewed = ReviewedTool();
        var source = ReviewedTool();
        source.InputSchema = Schema("""{"properties":{"input":{"description":"Synthetic input","type":"string"}},"type":"object"}""");
        source.OutputSchema = Schema("""{"properties":{"title":{"type":"string"}},"type":"object"}""");
        await using var original = ReviewedSource(source);
        await using var upstream = await original.ConnectAsync();
        var endpoint = await ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, [reviewed]);
        await using var published = new InMemoryMcp(endpoint);
        await using var client = await published.ConnectAsync();

        AssertDefinition(reviewed, Assert.Single(await client.ListToolsAsync()).ProtocolTool);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("input-schema")]
    [InlineData("output-schema")]
    [InlineData("missing-output-schema")]
    [InlineData("added-output-schema")]
    [InlineData("annotation-title")]
    [InlineData("read-only-hint")]
    [InlineData("destructive-hint")]
    [InlineData("idempotent-hint")]
    [InlineData("open-world-hint")]
    [InlineData("missing-annotations")]
    public async Task ReviewedAdapterRejectsEachIndependentChange(string field)
    {
        var reviewed = ReviewedTool();
        var source = ReviewedTool();
        switch (field)
        {
            case "name": source.Name = source.Name.ToUpperInvariant(); break;
            case "title": source.Title = "Updated tool title"; break;
            case "description": source.Description = "Updated synthetic description"; break;
            case "input-schema": source.InputSchema = Schema("""{"type":"object","properties":{"input":{"type":"number","description":"Synthetic input"}}}"""); break;
            case "output-schema": source.OutputSchema = Schema("""{"type":"object","properties":{"title":{"type":"number"}}}"""); break;
            case "missing-output-schema": source.OutputSchema = null; break;
            case "added-output-schema": reviewed.OutputSchema = null; break;
            case "annotation-title": source.Annotations!.Title = "Updated annotation title"; break;
            case "read-only-hint": source.Annotations!.ReadOnlyHint = false; break;
            case "destructive-hint": source.Annotations!.DestructiveHint = true; break;
            case "idempotent-hint": source.Annotations!.IdempotentHint = false; break;
            case "open-world-hint": source.Annotations!.OpenWorldHint = true; break;
            case "missing-annotations": source.Annotations = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }

        await using var original = ReviewedSource(source);
        await using var upstream = await original.ConnectAsync();
        await AssertReviewedSourceFailure(upstream, [reviewed]);
    }

    [Fact]
    public async Task ReviewedAdapterDistinguishesMissingFromEmptyAnnotations()
    {
        var reviewed = ReviewedTool();
        reviewed.Annotations = null;
        var source = ReviewedTool();
        source.Annotations = new ToolAnnotations();
        await using var original = ReviewedSource(source);
        await using var upstream = await original.ConnectAsync();
        await AssertReviewedSourceFailure(upstream, [reviewed]);
    }

    [Theory]
    [InlineData("readOnlyHint")]
    [InlineData("destructiveHint")]
    [InlineData("idempotentHint")]
    [InlineData("openWorldHint")]
    public async Task ReviewedAdapterDistinguishesAnAbsentHintFromFalse(string hint)
    {
        var reviewed = ReviewedTool();
        reviewed.Annotations = new ToolAnnotations();
        var source = ReviewedTool();
        source.Annotations = new JsonObject { [hint] = false }
            .Deserialize<ToolAnnotations>(McpJsonUtilities.DefaultOptions);

        await using var original = ReviewedSource(source);
        await using var upstream = await original.ConnectAsync();
        await AssertReviewedSourceFailure(upstream, [reviewed]);
    }

    [Theory]
    [InlineData("_meta", "{}")]
    [InlineData("icons", "[]")]
    [InlineData("execution", "{}")]
    [InlineData("execution", "{\"taskSupport\":\"optional\"}")]
    public async Task ReviewedAdapterRejectsUnsupportedFieldsOnEitherSide(string property, string value)
    {
        var reviewed = ReviewedTool();
        var unsupportedJson = JsonSerializer.SerializeToNode(reviewed, McpJsonUtilities.DefaultOptions)!.AsObject();
        unsupportedJson[property] = JsonNode.Parse(value);
        var unsupported = unsupportedJson.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
        // Verify the typed SDK retains the unsupported value before using the fixture.
        Assert.True(JsonSerializer.SerializeToElement(unsupported, McpJsonUtilities.DefaultOptions)
            .TryGetProperty(property, out _));

        var discoveries = 0;
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
            {
                Interlocked.Increment(ref discoveries);
                return ValueTask.FromResult(new ListToolsResult { Tools = [unsupported] });
            },
        }));
        await using var upstream = await original.ConnectAsync();
        var invalidSelection = await Assert.ThrowsAsync<ArgumentException>(() =>
            ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, [unsupported]));
        Assert.Equal("reviewedTools", invalidSelection.ParamName);
        Assert.Equal(0, Volatile.Read(ref discoveries));
        await AssertReviewedSourceFailure(upstream, [reviewed]);
        Assert.Equal(1, Volatile.Read(ref discoveries));
    }

    [Fact]
    public async Task ReviewedAdapterValidatesLocalSelectionsBeforeDiscovery()
    {
        var discoveries = 0;
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
            {
                Interlocked.Increment(ref discoveries);
                return ValueTask.FromResult(new ListToolsResult { Tools = [ReviewedTool()] });
            },
        }));
        await using var upstream = await original.ConnectAsync();

        var invalidName = new Tool { Name = "Synthetic invalid name" };
        var oversized = ReviewedTool();
        oversized.Description = new string('x', PublisherEndpoint.MaxToolBodyBytes);
        var halfSized = new string('x', PublisherEndpoint.MaxToolBodyBytes / 2);
        Tool[][] invalidSelections =
        [
            [],
            [null!],
            [ReviewedTool(), ReviewedTool()],
            [invalidName],
            [oversized],
            [new Tool { Name = "large_a", Description = halfSized }, new Tool { Name = "large_b", Description = halfSized }],
            Enumerable.Range(0, PublisherEndpoint.MaxTools + 1)
                .Select(i => new Tool { Name = $"synthetic_{i}" }).ToArray(),
        ];
        var nullSelection = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, null!));
        Assert.Equal("reviewedTools", nullSelection.ParamName);
        foreach (var selection in invalidSelections)
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, selection));
            Assert.Equal("reviewedTools", error.ParamName);
        }

        Assert.Equal(0, Volatile.Read(ref discoveries));
    }

    [Theory]
    [InlineData("missing", 2)]
    [InlineData("changed", 2)]
    [InlineData("duplicate", 2)]
    [InlineData("cycle", 2)]
    [InlineData("empty-cursor", 1)]
    [InlineData("page-limit", ExistingMcpPublisher.MaxDiscoveryPages)]
    [InlineData("tool-count-limit", 3)]
    [InlineData("body-limit", 2)]
    [InlineData("upstream-error", 2)]
    public async Task ReviewedAdapterDoesNotPublishAnIncompleteOrUnboundedCatalog(string condition, int expectedPages)
    {
        var selected = ReviewedTool();
        var second = new Tool { Name = "another_synthetic" };
        Tool[] selection = condition is "missing" or "changed" ? [selected, second] : [selected];
        var pages = 0;
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
            {
                var page = Interlocked.Increment(ref pages);
                if (page == 1)
                    return ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [selected], NextCursor = condition == "empty-cursor" ? "" : "next",
                    });

                return condition switch
                {
                    "missing" => ValueTask.FromResult(new ListToolsResult { Tools = [] }),
                    "changed" => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [new Tool { Name = second.Name, Description = "Changed second definition" }],
                    }),
                    "duplicate" => ValueTask.FromResult(new ListToolsResult { Tools = [selected] }),
                    "cycle" => ValueTask.FromResult(new ListToolsResult { Tools = [], NextCursor = "next" }),
                    "page-limit" => ValueTask.FromResult(new ListToolsResult { Tools = [], NextCursor = $"page-{page}" }),
                    "tool-count-limit" => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = Enumerable.Range(0, 128)
                            .Select(i => new Tool { Name = $"synthetic_{page}_{i}" }).ToArray(),
                        NextCursor = page == 2 ? "third" : null,
                    }),
                    "body-limit" => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [new Tool { Name = "large", Description = new string('x', PublisherEndpoint.MaxToolBodyBytes) }],
                    }),
                    "upstream-error" => throw new InvalidOperationException("Synthetic implementation diagnostic"),
                    _ => throw new ArgumentOutOfRangeException(nameof(condition)),
                };
            },
        }));
        await using var upstream = await original.ConnectAsync();

        await AssertReviewedSourceFailure(upstream, selection);
        Assert.Equal(expectedPages, Volatile.Read(ref pages));
    }

    [Fact]
    public async Task ReviewedAdapterAcceptsMaximumCatalogAndDiscoveryCounts()
    {
        const int toolsPerPage = 32;
        static Tool[] Page(int index) => Enumerable.Range(0, toolsPerPage)
            .Select(i => new Tool { Name = $"synthetic_{index}_{i}" }).ToArray();

        var reviewed = Page(0);
        var pages = 0;
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
            {
                var page = Interlocked.Increment(ref pages);
                return ValueTask.FromResult(new ListToolsResult
                {
                    Tools = Page(page - 1),
                    NextCursor = page < ExistingMcpPublisher.MaxDiscoveryPages ? $"page-{page}" : null,
                });
            },
        }));
        await using var upstream = await original.ConnectAsync();
        var endpoint = await ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, reviewed);
        await using var published = new InMemoryMcp(endpoint);
        await using var client = await published.ConnectAsync();

        Assert.Equal(PublisherEndpoint.MaxTools, reviewed.Length);
        Assert.Equal(reviewed.Select(tool => tool.Name).Order(), (await client.ListToolsAsync()).Select(tool => tool.Name).Order());
        Assert.Equal(ExistingMcpPublisher.MaxDiscoveryPages, Volatile.Read(ref pages));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedAdapterCapturesMutableReviewBeforeAwaitingDiscovery(bool sourceMatchesLateReview)
    {
        var originalDefinition = ReviewedTool();
        var reviewed = ReviewedTool();
        using var originalSchemaDocument = JsonDocument.Parse(reviewed.InputSchema.GetRawText());
        reviewed.InputSchema = originalSchemaDocument.RootElement;
        var mutableSelection = new List<Tool> { reviewed };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new ListToolsResult { Tools = [sourceMatchesLateReview ? reviewed : originalDefinition] };
            },
        }));
        await using var upstream = await original.ConnectAsync();
        var creation = ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, mutableSelection);
        try
        {
            await entered.Task.WaitAsync(Wait);
            reviewed.Annotations!.ReadOnlyHint = false;
            reviewed.Description = "Changed after review";
            reviewed.InputSchema = Schema("""{"type":"object","properties":{"other":{"type":"number"}}}""");
            originalSchemaDocument.Dispose();
            mutableSelection.Clear();
        }
        finally
        {
            release.TrySetResult();
        }

        if (sourceMatchesLateReview)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => creation);
            Assert.Equal("Publisher could not load the selected upstream tools.", error.Message);
        }
        else
        {
            var endpoint = await creation.WaitAsync(Wait);
            await using var published = new InMemoryMcp(endpoint);
            await using var client = await published.ConnectAsync();
            AssertDefinition(originalDefinition, Assert.Single(await client.ListToolsAsync()).ProtocolTool);
        }
    }

    [Fact]
    public async Task ReviewedAdapterDiscoversAgainOnCreationAndKeepsUpstreamHostOwned()
    {
        var reviewed = ReviewedTool();
        var source = ReviewedTool();
        var discoveries = 0;
        InMemoryMcp ConnectSource() => new((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = (_, _) =>
            {
                Interlocked.Increment(ref discoveries);
                return ValueTask.FromResult(new ListToolsResult { Tools = [source] });
            },
        }));
        await using (var first = ConnectSource())
        await using (var upstream = await first.ConnectAsync())
        {
            var endpoint = await ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, [reviewed]);
            await using (var published = new InMemoryMcp(endpoint))
            await using (var client = await published.ConnectAsync())
                AssertDefinition(reviewed, Assert.Single(await client.ListToolsAsync()).ProtocolTool);

            AssertDefinition(reviewed, Assert.Single(await upstream.ListToolsAsync()).ProtocolTool);
            source.Description = "Changed during connection";
            await using (var reconnected = new InMemoryMcp(endpoint))
            await using (var client = await reconnected.ConnectAsync())
                AssertDefinition(reviewed, Assert.Single(await client.ListToolsAsync()).ProtocolTool);
            Assert.Equal(2, Volatile.Read(ref discoveries));
            await AssertReviewedSourceFailure(upstream, [reviewed]);
        }

        await using var second = ConnectSource();
        await using var connectedAgain = await second.ConnectAsync();
        await AssertReviewedSourceFailure(connectedAgain, [reviewed]);
        Assert.Equal(4, Volatile.Read(ref discoveries));
    }

    [Fact]
    public async Task ReviewedAdapterPropagatesCallerCancellationDuringDiscovery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var original = new InMemoryMcp((transport, ct) => ServeUpstreamAsync(transport, ct, new()
        {
            ListToolsHandler = async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new ListToolsResult { Tools = [ReviewedTool()] };
            },
        }));
        await using var upstream = await original.ConnectAsync();
        using var caller = new CancellationTokenSource();
        var creation = ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, [ReviewedTool()],
            cancellationToken: caller.Token);
        try
        {
            await entered.Task.WaitAsync(Wait);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation.WaitAsync(Wait));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ReviewedAdapterComparesTypedDefinitionsAfterSdkDecoding()
    {
        var reviewed = ReviewedTool();
        var raw = JsonSerializer.SerializeToNode(reviewed, McpJsonUtilities.DefaultOptions)!.AsObject();
        raw["syntheticDisplayCategory"] = "manual";
        var source = raw.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
        Assert.False(JsonSerializer.SerializeToElement(source, McpJsonUtilities.DefaultOptions)
            .TryGetProperty("syntheticDisplayCategory", out _));

        await using var original = ReviewedSource(source);
        await using var upstream = await original.ConnectAsync();
        var endpoint = await ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, [reviewed]);
        await using var published = new InMemoryMcp(endpoint);
        await using var client = await published.ConnectAsync();
        AssertDefinition(reviewed, Assert.Single(await client.ListToolsAsync()).ProtocolTool);
    }

    private static Tool ReviewedTool() => new()
    {
        Name = "synthetic_reviewed_tool",
        Title = "Synthetic title",
        Description = "Read a synthetic document",
        InputSchema = Schema("""{"type":"object","properties":{"input":{"type":"string","description":"Synthetic input"}}}"""),
        OutputSchema = Schema("""{"type":"object","properties":{"title":{"type":"string"}}}"""),
        Annotations = new ToolAnnotations
        {
            Title = "Synthetic annotation title",
            ReadOnlyHint = true,
            IdempotentHint = true,
            DestructiveHint = false,
            OpenWorldHint = false,
        },
    };

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static InMemoryMcp ReviewedSource(Tool source) => new((transport, ct) => ServeUpstreamAsync(transport, ct, new()
    {
        ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [source] }),
    }));

    private static async Task AssertReviewedSourceFailure(McpClient upstream, IEnumerable<Tool> selection)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExistingMcpPublisher.CreateReviewedAsync("adapter", upstream, selection));
        Assert.Equal("Publisher could not load the selected upstream tools.", error.Message);
        Assert.Null(error.InnerException);
    }

    private static void AssertDefinition(Tool expected, Tool actual) =>
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, McpJsonUtilities.DefaultOptions),
            JsonSerializer.SerializeToElement(actual, McpJsonUtilities.DefaultOptions)));
}
