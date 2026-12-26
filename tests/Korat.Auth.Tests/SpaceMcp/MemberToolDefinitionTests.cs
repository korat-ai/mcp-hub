using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberToolDefinitionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task MemberListingReadsAllPagesAndComparesFieldsOmittedByProjection()
    {
        string first = """
            {"tools":[{"name":"read","outputSchema":{"type":"string"},
              "annotations":{"futureHint":{"visible":false}},
              "extension":{"flags":[true,null,1]}}],"nextCursor":"next"}
            """;
        var cursors = new List<string?>();
        var backend = await CreateBackendAsync(request =>
        {
            var cursor = request.Params?["cursor"]?.GetValue<string>();
            cursors.Add(cursor);
            return cursor is null
                ? ResultEnvelope(request, first.Replace("\n", "", StringComparison.Ordinal))
                : ResultEnvelope(request, """{"tools":[{"name":"describe","title":"Description"}]}""");
        });

        var (tools, definitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        Assert.Equal([null, "next"], cursors);
        Assert.Equal(["read", "describe"], tools.Select(t => t.OriginalName));
        Assert.Empty(backend.Tools);
        var initial = definitions!;
        Assert.NotNull(initial.VersionOf("read"));
        Assert.NotNull(initial.VersionOf("describe"));

        first = """
            {"nextCursor":"next","tools":[{"extension":{"flags":[true,null,1.0]},
              "annotations":{"futureHint":{"visible":false}},"outputSchema":{"type":"string"},
              "name":"read"}]}
            """;
        var (sameTools, sameDefinitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        var same = sameDefinitions!.Reconcile(initial);
        Assert.Same(initial.VersionOf("read"), same.VersionOf("read"));
        Assert.Same(initial.VersionOf("describe"), same.VersionOf("describe"));
        Assert.Equal(tools, sameTools);

        first = first.Replace("\"type\":\"string\"", "\"type\":\"number\"", StringComparison.Ordinal);
        var (changedTools, changedDefinitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        var changed = changedDefinitions!.Reconcile(same);
        Assert.NotSame(same.VersionOf("read"), changed.VersionOf("read"));
        Assert.Same(same.VersionOf("describe"), changed.VersionOf("describe"));
        Assert.Equal(sameTools, changedTools);

        first = first.Replace("[true,null,1.0]", "[true,1.0,null]", StringComparison.Ordinal);
        var (_, extensionDefinitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        var extensionChanged = extensionDefinitions!.Reconcile(changed);
        Assert.NotSame(changed.VersionOf("read"), extensionChanged.VersionOf("read"));

        first = first.Replace("\"visible\":false", "\"visible\":true", StringComparison.Ordinal);
        var (_, hintDefinitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        Assert.NotSame(extensionChanged.VersionOf("read"),
            hintDefinitions!.Reconcile(extensionChanged).VersionOf("read"));
    }

    [Fact]
    public void SnapshotsOwnTheirJsonAndTokensAreScopedToContinuousExistence()
    {
        var nodes = JsonNode.Parse("""
            [{"name":"read","inputSchema":{"type":"object"}},{"name":"sibling"}]
            """)!.AsArray();
        var initial = MemberToolDefinitions.Capture(nodes);
        nodes[0]!["inputSchema"]!["type"] = "string";
        var changed = MemberToolDefinitions.Capture(nodes).Reconcile(initial);
        Assert.NotSame(initial.VersionOf("read"), changed.VersionOf("read"));
        Assert.Same(initial.VersionOf("sibling"), changed.VersionOf("sibling"));
        nodes[0]!["inputSchema"]!["type"] = "object";
        var restored = MemberToolDefinitions.Capture(nodes).Reconcile(changed);
        Assert.NotSame(initial.VersionOf("read"), restored.VersionOf("read"));
        Assert.NotSame(changed.VersionOf("read"), restored.VersionOf("read"));
        Assert.Same(initial.VersionOf("sibling"), restored.VersionOf("sibling"));

        var empty = MemberToolDefinitions.Capture(new JsonArray()).Reconcile(restored);
        Assert.Null(empty.VersionOf("read"));
        Assert.Null(empty.VersionOf("sibling"));
        var readded = initial.Reconcile(empty);
        Assert.NotSame(initial.VersionOf("read"), readded.VersionOf("read"));
        Assert.NotSame(restored.VersionOf("read"), readded.VersionOf("read"));
        Assert.NotSame(initial.VersionOf("sibling"), readded.VersionOf("sibling"));
        var independent = MemberToolDefinitions.Capture(nodes).Reconcile(null);
        Assert.NotSame(initial.VersionOf("read"), independent.VersionOf("read"));
    }

    [Fact]
    public void MissingFieldAndExplicitNullDifferEvenWhenNeitherIsProjected()
    {
        var initial = MemberToolDefinitions.Capture(JsonNode.Parse("""[{"name":"read"}]""")!.AsArray());
        var changed = MemberToolDefinitions.Capture(
            JsonNode.Parse("""[{"name":"read","extension":null}]""")!.AsArray()).Reconcile(initial);
        Assert.NotSame(initial.VersionOf("read"), changed.VersionOf("read"));
    }

    [Fact]
    public void CaptureAlsoRejectsDuplicateKeysInAnUnprojectedObject()
    {
        var tools = JsonNode.Parse("""
            [{"name":"read","extension":{"private-key-marker":true,"private-key-marker":false}}]
            """)!.AsArray();
        var failure = Assert.Throws<InvalidOperationException>(() => MemberToolDefinitions.Capture(tools));
        Assert.Equal("Backend tool catalog is invalid.", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData("""{"tools":[{"name":"read"}]}""")]
    [InlineData("""{"tools":[null]}""")]
    [InlineData("""{"tools":[17]}""")]
    [InlineData("""{"tools":[{}]}""")]
    [InlineData("""{"tools":[{"name":""}]}""")]
    [InlineData("""{"tools":[{"name":"   "}]}""")]
    [InlineData("""{"tools":[{"name":42}]}""")]
    [InlineData("""{"tools":[{"name":"other","description":17}]}""")]
    [InlineData("""{"tools":[{"name":"other","extension":{"private-key-marker":1,"private-key-marker":2}}]}""")]
    [InlineData("""{"tools":[{"name":"other","extension":[{"private-key-marker":1,"private-\u006bey-marker":2}]}]}""")]
    [InlineData("""{"tools":[{"name":"other"},{"name":"other"}]}""")]
    [InlineData("""{"tools":{}}""")]
    [InlineData("""{}""")]
    [InlineData("""{"tools":[],"nextCursor":1}""")]
    [InlineData("""{"tools":[],"nextCursor":null}""")]
    [InlineData("""{"tools":[],"nextCursor":""}""")]
    [InlineData("""{"tools":[],"nextCursor":"next"}""")]
    [InlineData("""{"tools":[],"tools":[]}""")]
    public async Task InvalidLastPageNeverReturnsPartialMemberListing(string lastPage)
    {
        var calls = 0;
        var backend = await CreateBackendAsync(request =>
        {
            calls++;
            return ResultEnvelope(request, request.Params?["cursor"] is null
                ? """{"tools":[{"name":"read"}],"nextCursor":"next"}"""
                : lastPage);
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Equal("Backend tool catalog is invalid.", failure.Message);
        Assert.Null(failure.InnerException);
        Assert.Equal(2, calls);
        Assert.Empty(backend.Tools);
    }

    [Theory]
    [InlineData(""","error":null""")]
    [InlineData(""","error":{"code":-32603,"message":"private-key-marker"}""")]
    [InlineData(""","result":{"tools":[]}""")]
    [InlineData(",\"method\":\"not-a-response\"")]
    public async Task AmbiguousResponseEnvelopeRejectedWithoutRawError(string extra)
    {
        var backend = await CreateBackendAsync(request =>
            ResultEnvelope(request, """{"tools":[{"name":"read"}]}""")[..^1] + extra + "}");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Equal("Backend tool catalog is invalid.", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public async Task NonemptyCursorIsReturnedVerbatimEvenAfterAnEmptyPage()
    {
        var cursors = new List<string?>();
        var backend = await CreateBackendAsync(request =>
        {
            var cursor = request.Params?["cursor"]?.GetValue<string>();
            cursors.Add(cursor);
            return ResultEnvelope(request, cursor is null
                ? """{"tools":[],"nextCursor":" "}"""
                : """{"tools":[{"name":"read"}]}""");
        });
        var (tools, definitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        Assert.Equal([null, " "], cursors);
        Assert.Equal("read", Assert.Single(tools).OriginalName);
        Assert.NotNull(definitions?.VersionOf("read"));
    }

    [Fact]
    public async Task CompleteEmptyListingDiffersFromFailureAndPersonalPathKeepsItsExistingProjection()
    {
        string page = """{"tools":[null,{"name":"old","annotations":{"readOnlyHint":"unknown"}}],"nextCursor":null}""";
        var backend = await CreateBackendAsync(request => ResultEnvelope(request, page));
        var personal = await backend.ListToolsAsync(default, Timeout);
        Assert.Equal("old", Assert.Single(personal).OriginalName);
        Assert.Same(personal, backend.Tools);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Same(personal, backend.Tools);

        page = """{"tools":[]}""";
        var (tools, definitions) = await backend.ReadToolListingAsync(true, default, Timeout);
        Assert.Empty(tools);
        Assert.NotNull(definitions);
        Assert.Null(definitions!.VersionOf("old"));
        Assert.Same(personal, backend.Tools);
    }

    [Fact]
    public async Task MemberListingRetainsPageLimit()
    {
        var page = 0;
        var backend = await CreateBackendAsync(request => ResultEnvelope(request,
            new JsonObject { ["tools"] = new JsonArray(), ["nextCursor"] = (++page).ToString() }.ToJsonString()));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Equal(100, page);
    }

    [Fact]
    public async Task MemberListingRetainsItemLimit()
    {
        var items = new JsonArray();
        for (var i = 0; i < 10_001; i++)
            items.Add(new JsonObject { ["name"] = $"tool-{i}" });
        var listing = new JsonObject { ["tools"] = items }.ToJsonString();
        var backend = await CreateBackendAsync(request => ResultEnvelope(request, listing));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Empty(backend.Tools);
    }

    [Fact]
    public async Task MemberListingRetainsByteLimit()
    {
        var listing = "{\"tools\":[{\"name\":\"read\",\"extension\":\""
            + new string('x', 8 * 1024 * 1024) + "\"}]}";
        var backend = await CreateBackendAsync(request => ResultEnvelope(request, listing));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.ReadToolListingAsync(true, default, Timeout));
        Assert.Empty(backend.Tools);
    }

    [Fact]
    public async Task MemberActionHandoffRequiresTheExactActionAndChecksLocalStateLast()
    {
        var backend = new SpaceBackendSession(null!, NodeId.New(), "source", "docs", "session",
            (_, _, _) => Task.FromResult(true));
        var frames = new List<ulong>();
        var checkedNames = new List<string>();
        Forward(backend) = async (_, frame, ct) =>
        {
            frames.Add(frame.SequenceNumber);
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            await ReplyAsync(backend, ResultEnvelope(request, """{"content":[]}"""), ct);
            return FrameForwardOutcome.Delivered;
        };

        var current = true;
        var revision = 1;
        var wait = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> CheckAsync(string name, CancellationToken ct)
        {
            checkedNames.Add(name);
            if (wait)
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(Timeout, ct);
            }
            return name == "read" && revision == 1;
        }
        Task<JsonRpcMessage> SendAsync(string name, bool ticket = true) =>
            backend.SendRequestAsync("tools/call", new() { ["name"] = name }, default, Timeout,
                () => current, checkAction: ticket ? CheckAsync : null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("read", ticket: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("other"));
        revision++;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("read"));
        revision = 1;
        wait = true;
        var pending = SendAsync("read");
        await entered.Task.WaitAsync(Timeout);
        current = false;
        resume.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(Timeout));
        Assert.Equal(["other", "read", "read"], checkedNames);
        Assert.Empty(frames);

        current = true;
        await SendAsync("read").WaitAsync(Timeout);
        Assert.Equal([1UL], frames);
    }

    [Fact]
    public async Task FinalDefinitionCheckRunsAfterAuthorizationWaitAndBeforeSequenceAllocation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authorized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var isCurrent = true;
        var backend = new SpaceBackendSession(null!, NodeId.New(), "source", "docs", "session",
            (_, _, _) => { entered.TrySetResult(); return authorized.Task; });
        var frames = new List<ulong>();
        Forward(backend) = async (_, frame, ct) =>
        {
            frames.Add(frame.SequenceNumber);
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            await ReplyAsync(backend, ResultEnvelope(request, """{"content":[]}"""), ct);
            return FrameForwardOutcome.Delivered;
        };

        Task<JsonRpcMessage> SendReadAsync() => backend.SendRequestAsync("tools/call", new() { ["name"] = "read" },
            default, Timeout, () => isCurrent, checkAction: (name, _) => Task.FromResult(name == "read"));
        var stale = SendReadAsync();
        await entered.Task.WaitAsync(Timeout);
        isCurrent = false;
        authorized.SetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.WaitAsync(Timeout));
        Assert.Empty(frames);

        isCurrent = true;
        await SendReadAsync();
        Assert.Equal([1UL], frames);
    }

    [Fact]
    public async Task FinalDefinitionCheckRunsAfterMemberHandoffWait()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isCurrent = true;
        var authorizations = 0;
        var backend = new SpaceBackendSession(null!, NodeId.New(), "source", "docs", "session",
            (_, _, _) => { authorizations++; return Task.FromResult(true); });
        var frames = new List<ulong>();
        Forward(backend) = async (_, frame, ct) =>
        {
            frames.Add(frame.SequenceNumber);
            if (frame.SequenceNumber == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(Timeout, ct);
            }
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            await ReplyAsync(backend, ResultEnvelope(request, """{"content":[]}"""), ct);
            return FrameForwardOutcome.Delivered;
        };

        Task<JsonRpcMessage> SendReadAsync() => backend.SendRequestAsync("tools/call", new() { ["name"] = "read" },
            default, Timeout, () => isCurrent, checkAction: (name, _) => Task.FromResult(name == "read"));
        var first = SendReadAsync();
        await entered.Task.WaitAsync(Timeout);
        var waiting = SendReadAsync();
        Assert.Equal(1, authorizations);
        isCurrent = false;
        release.SetResult();
        await first.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(Timeout));
        Assert.Equal(2, authorizations);
        Assert.Equal([1UL], frames);
    }

    internal static async Task<SpaceBackendSession> CreateBackendAsync(Func<JsonRpcMessage, string> listingReply,
        MemberToolWatch? watch = null, string serverId = "source", string sessionId = "session",
        Func<string?, JsonObject?, CancellationToken, Task<bool>>? authorize = null,
        Func<JsonRpcMessage, string>? readOnlyReply = null)
    {
        var backend = new SpaceBackendSession(null!, NodeId.New(), serverId, "docs", sessionId,
            authorize ?? ((_, _, _) => Task.FromResult(true))) { ToolWatch = watch };
        Forward(backend) = async (_, frame, ct) =>
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            if (request.IsNotification) return FrameForwardOutcome.Delivered;
            var reply = request.Method switch
            {
                "initialize" => ResultEnvelope(request, """{"capabilities":{"tools":{}}}"""),
                "tools/list" => listingReply(request),
                "tools/call" when readOnlyReply is not null => readOnlyReply(request),
                _ => throw new InvalidOperationException("Unexpected synthetic backend operation.")
            };
            await ReplyAsync(backend, reply, ct);
            return FrameForwardOutcome.Delivered;
        };
        await backend.InitializeAsync(default, Timeout);
        return backend;
    }

    internal static string ResultEnvelope(JsonRpcMessage request, string result) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + request.Id!.ToJsonString() + ",\"result\":" + result + "}";

    private static Task ReplyAsync(SpaceBackendSession backend, string line, CancellationToken ct) =>
        backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(line + "\n"), 0, ct);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_forwardFrame")]
    private static extern ref Func<NodeId, RelayFrame, CancellationToken, Task<FrameForwardOutcome>>
        Forward(SpaceBackendSession backend);
}
