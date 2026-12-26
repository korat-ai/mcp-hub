using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Mcp;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData(false, "unchanged")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "unchanged-reordered")]
    [InlineData(true, "unchanged-reordered")]
    [InlineData(false, "changed")]
    [InlineData(true, "changed")]
    [InlineData(false, "changed-extension")]
    [InlineData(true, "changed-extension")]
    [InlineData(false, "changed-restored")]
    [InlineData(true, "changed-restored")]
    [InlineData(false, "removed-restored")]
    [InlineData(true, "removed-restored")]
    public async Task QueuedToolsKeepTheirOwnDefinitionAcrossRefreshes(bool observed, string transition)
    {
        var source = await ContinuitySource.CreateAsync();
        var initial = await source.ListAsync();
        var queuedRead = source.HoldBeforePolicy(observed, "get_runbook");
        var queuedSibling = source.HoldBeforePolicy(observed, "list_runbooks");
        try
        {
            if (transition == "removed-restored")
            {
                source.Page = request => ContinuityPage(request, read: null);
                await source.RefreshAsync();
                Assert.Equal(["runbooks__list_runbooks"], ContinuityNames(await source.ListAsync()));
            }
            else if (transition is "changed" or "changed-restored" or "changed-extension")
            {
                source.Page = request => ContinuityPage(request, transition == "changed-extension" ? ExtendedRunbook : ChangedRunbook);
                await source.RefreshAsync();
                // The changed output schema or extension is omitted from the aggregate catalog.
                Assert.Equal(ContinuityProjection(initial), ContinuityProjection(await source.ListAsync()));
            }

            if (transition is not ("changed" or "changed-extension"))
            {
                source.Page = request => ContinuityPage(request, transition == "unchanged-reordered" ? ReorderedRunbook : OriginalRunbook);
                await source.RefreshAsync();
                Assert.Equal(ContinuityProjection(initial), ContinuityProjection(await source.ListAsync()));
            }

            queuedRead.Release();
            var read = await queuedRead.Result.WaitAsync(TestTimeout);
            var unchanged = transition is "unchanged" or "unchanged-reordered";
            if (unchanged)
            {
                AssertContinuitySuccess(read, observed);
                Assert.Equal(["get_runbook"], source.Calls.ToArray());
            }
            else
            {
                AssertContinuityRejected(read, observed);
                Assert.Empty(source.Calls);
            }

            queuedSibling.Release();
            AssertContinuitySuccess(await queuedSibling.Result.WaitAsync(TestTimeout), observed);
            Assert.Equal(unchanged ? ["get_runbook", "list_runbooks"] : new[] { "list_runbooks" },
                source.Calls.ToArray());

            // The new request uses the completed catalog and original service-wide grant.
            AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Equal("get_runbook", source.Calls.Last());
            Assert.NotNull(await source.Grain.GetBindingAsync());
        }
        finally
        {
            queuedRead.Release();
            queuedSibling.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolHandoffWaitingForPreviousFrameRechecksDefinitionBeforeSending(bool observed)
    {
        var source = await ContinuitySource.CreateAsync();
        var lastPage = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Page = request =>
        {
            if (ContinuityCursor(request) is null) return ContinuityPage(request, ChangedRunbook);
            lastPage.SetResult(request);
            return null;
        };
        var refresh = source.RefreshAsync();
        var delayed = await lastPage.Task.WaitAsync(TestTimeout);

        // The first call has reached the source but the acknowledgement of its handoff
        // is held. Another call has to wait behind it without entering forwardFrame.
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ToolReplyAsync = async request =>
        {
            if (request.Params!["name"]!.GetValue<string>() == "list_runbooks")
            {
                sent.SetResult();
                await resume.Task.WaitAsync(TestTimeout);
            }
            return ContinuityAnswer;
        };
        var sibling = source.CallAsync(observed, "list_runbooks");
        try
        {
            await sent.Task.WaitAsync(TestTimeout);
            var queued = source.CallAsync(observed, "get_runbook");
            Assert.False(queued.IsCompleted);
            Assert.Equal(["list_runbooks"], source.Calls.ToArray());
            await source.ReplyAsync(delayed, ContinuityPage(delayed, ChangedRunbook));
            await refresh.WaitAsync(TestTimeout);

            resume.SetResult();
            AssertContinuitySuccess(await sibling.WaitAsync(TestTimeout), observed);
            AssertContinuityRejected(await queued.WaitAsync(TestTimeout), observed);
            Assert.Equal(["list_runbooks"], source.Calls.ToArray());
        }
        finally { resume.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteEmptyCatalogRemovesToolsAndCannotRescueOldRequestsOnRestoration(bool observed)
    {
        var source = await ContinuitySource.CreateAsync();
        var queued = source.HoldBeforePolicy(observed, "get_runbook");
        try
        {
            source.Page = _ => """{"tools":[]}""";
            await source.RefreshAsync();
            Assert.Empty(ContinuityNames(await source.ListAsync()));
            AssertContinuityRejected(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Empty(source.Calls);

            source.Page = request => ContinuityPage(request, OriginalRunbook);
            await source.RefreshAsync();
            await source.ListAsync();
            queued.Release();
            AssertContinuityRejected(await queued.Result.WaitAsync(TestTimeout), observed);
            Assert.Empty(source.Calls);
            AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Equal(["get_runbook"], source.Calls.ToArray());
        }
        finally { queued.Release(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplyCannotCrossDefinitionChangeDuringFinalAuthorityCheck(bool observed)
    {
        var source = await ContinuitySource.CreateAsync();
        var sent = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ToolReply = request => { sent.SetResult(request); return null; };
        var pending = source.CallAsync(observed, "get_runbook");
        var call = await sent.Task.WaitAsync(TestTimeout);
        var finalRead = source.HoldNextPolicyRead();
        try
        {
            await source.ReplyAsync(call, ContinuityAnswer);
            await finalRead.Entered.WaitAsync(TestTimeout);
            Assert.False(pending.IsCompleted);
            source.Page = request => ContinuityPage(request, ChangedRunbook);
            await source.RefreshAsync();
            finalRead.Release();
            AssertContinuityRejected(await pending.WaitAsync(TestTimeout), observed);
            Assert.Equal(["get_runbook"], source.Calls.ToArray());
        }
        finally { finalRead.Release(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InFlightToolReplyRequiresItsDefinitionToRemainCurrent(bool observed, bool change)
    {
        var source = await ContinuitySource.CreateAsync();
        await source.ListAsync();
        var sent = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ToolReply = request => { sent.SetResult(request); return null; };
        var pending = source.CallAsync(observed, "get_runbook");
        var call = await sent.Task.WaitAsync(TestTimeout);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());

        source.Page = request => ContinuityPage(request, change ? ChangedRunbook : OriginalRunbook);
        await source.RefreshAsync();
        await source.ReplyAsync(call, ContinuityAnswer);
        var result = await pending.WaitAsync(TestTimeout);
        if (change) AssertContinuityRejected(result, observed);
        else AssertContinuitySuccess(result, observed);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
        Assert.NotNull(await source.Grain.GetBindingAsync());

        source.ToolReply = _ => ContinuityAnswer;
        await source.ListAsync();
        AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
        Assert.Equal(["get_runbook", "get_runbook"], source.Calls.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ToolDefinitionsAreBoundToTheirOwnMemberSession(bool observed, bool sameService)
    {
        var first = await ContinuitySource.CreateAsync("first-service", "first-consumer");
        var second = await ContinuitySource.CreateAsync(sameService ? "first-service" : "second-service", "second-consumer");
        await first.ListAsync();
        await second.ListAsync();
        var firstCall = first.HoldBeforePolicy(observed, "get_runbook");
        var secondCall = second.HoldBeforePolicy(observed, "get_runbook");
        try
        {
            first.Page = request => ContinuityPage(request, ChangedRunbook);
            await first.RefreshAsync();
            firstCall.Release();
            AssertContinuityRejected(await firstCall.Result.WaitAsync(TestTimeout), observed);
            Assert.Empty(first.Calls);
            secondCall.Release();
            AssertContinuitySuccess(await secondCall.Result.WaitAsync(TestTimeout), observed);
            Assert.Equal(["get_runbook"], second.Calls.ToArray());
        }
        finally
        {
            firstCall.Release();
            secondCall.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListEntryPointRefreshesAfterChangeAndRetiresCallsAcrossAnObservationGap(bool twice)
    {
        var source = await ContinuitySource.CreateAsync();
        var queued = source.HoldBeforePolicy(true, "list_runbooks");
        try
        {
            await source.NotifyAsync();
            if (twice) await source.NotifyAsync();
            // Both pages complete synchronously in this fixture. No private refresh call.
            var visible = await source.ListAsync();
            Assert.Equal(["runbooks__get_runbook", "runbooks__list_runbooks"], ContinuityNames(visible).Order());
            Assert.Collection(source.Pages,
                cursor => Assert.Null(cursor), cursor => Assert.Equal("next", cursor),
                cursor => Assert.Null(cursor), cursor => Assert.Equal("next", cursor));
            queued.Release();
            var result = await queued.Result.WaitAsync(TestTimeout);
            if (twice)
            {
                AssertContinuityRejected(result, true);
                Assert.Empty(source.Calls);
            }
            else
            {
                AssertContinuitySuccess(result, true);
                Assert.Equal(["list_runbooks"], source.Calls.ToArray());
            }

            AssertContinuitySuccess(await source.CallAsync(true, "get_runbook"), true);
        }
        finally { queued.Release(); }
    }

    [Fact]
    public async Task ListEntryPointWithholdsDirtyCatalogUntilACompleteRetry()
    {
        var source = await ContinuitySource.CreateAsync();
        await source.NotifyAsync();
        source.Page = _ => "{}";
        var stale = JsonNode.Parse((await source.Grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
        Assert.Null(stale["result"]);
        Assert.Equal(-32000, stale["error"]!["code"]!.GetValue<int>());
        Assert.DoesNotContain("get_runbook", stale.ToJsonString());
        AssertContinuityRejected(await source.CallAsync(false, "get_runbook"), false);
        Assert.Empty(source.Calls);
        source.Page = request => ContinuityPage(request, OriginalRunbook);
        Assert.Contains("runbooks__get_runbook", ContinuityNames(await source.ListAsync()));
        AssertContinuitySuccess(await source.CallAsync(false, "get_runbook"), false);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListChangeDuringReadSupersedesTheEntirePagedSnapshot(bool observed)
    {
        var source = await ContinuitySource.CreateAsync();
        await source.ListAsync();
        var accepted = Catalog(source.Grain).ToolsListJson();
        var secondPage = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Page = request =>
        {
            if (ContinuityCursor(request) == "next")
            {
                secondPage.SetResult(request);
                return null;
            }
            return ContinuityPage(request, InterimRunbook);
        };
        var refresh = source.RefreshAsync();
        var delayed = await secondPage.Task.WaitAsync(TestTimeout);
        Assert.False(refresh.IsCompleted);

        SpaceMcpToolCallResult whileRefreshing;
        try
        {
            // Real backend notification path, including the backend's subscription to the grain.
            await source.NotifyAsync();
            whileRefreshing = await source.CallAsync(observed, "get_runbook");
        }
        finally
        {
            await source.ReplyAsync(delayed, ContinuityPage(delayed, InterimRunbook));
            await refresh.WaitAsync(TestTimeout);
        }

        Assert.Equal(accepted, Catalog(source.Grain).ToolsListJson());
        AssertContinuityRejected(whileRefreshing, observed);
        AssertContinuityRejected(await source.CallAsync(observed, "get_runbook"), observed);
        Assert.Empty(source.Calls);

        source.Page = request => ContinuityPage(request, ChangedRunbook);
        await source.RefreshAsync();
        await source.ListAsync();
        AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
        Assert.Equal(["get_runbook"], source.Calls.ToArray());
    }

    [Theory]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    [InlineData(false, "repeated-cursor")]
    [InlineData(true, "repeated-cursor")]
    [InlineData(false, "conflicting-tool")]
    [InlineData(true, "conflicting-tool")]
    public async Task FailedDirtyRefreshDoesNotAuthorizeEarlierQueuedCalls(bool observed, string fault)
    {
        var source = await ContinuitySource.CreateAsync();
        await source.ListAsync();
        var accepted = Catalog(source.Grain).ToolsListJson();
        var queued = source.HoldBeforePolicy(observed, "get_runbook");
        try
        {
            await source.NotifyAsync();
            source.Page = request => ContinuityCursor(request) is null
                ? ContinuityPage(request, OriginalRunbook)
                : fault switch
                {
                    "failed" => "{}", // Missing the required tools array.
                    "repeated-cursor" => """{"tools":[],"nextCursor":"next"}""",
                    "conflicting-tool" => """{"tools":[""" + ChangedRunbook + "]}",
                    _ => throw new InvalidOperationException("Unexpected synthetic page fault.")
                };
            await source.RefreshAsync();
            Assert.Equal(accepted, Catalog(source.Grain).ToolsListJson());
            queued.Release();
            AssertContinuityRejected(await queued.Result.WaitAsync(TestTimeout), observed);
            AssertContinuityRejected(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Empty(source.Calls);

            source.Page = request => ContinuityPage(request, OriginalRunbook);
            await source.RefreshAsync();
            await source.ListAsync();
            AssertContinuitySuccess(await source.CallAsync(observed, "get_runbook"), observed);
            Assert.Equal(["get_runbook"], source.Calls.ToArray());
        }
        finally { queued.Release(); }
    }

    private const string OriginalRunbook = """
        {"name":"get_runbook","description":"Read a synthetic runbook","inputSchema":{"type":"object"},"outputSchema":{"type":"object","properties":{"title":{"type":"string"}}}}
        """;
    private const string ChangedRunbook = """
        {"name":"get_runbook","description":"Read a synthetic runbook","inputSchema":{"type":"object"},"outputSchema":{"type":"object","properties":{"title":{"type":"array"}}}}
        """;
    private const string ExtendedRunbook = """
        {"name":"get_runbook","description":"Read a synthetic runbook","inputSchema":{"type":"object"},"outputSchema":{"type":"object","properties":{"title":{"type":"string"}}},"x-synthetic":{"version":2}}
        """;
    private const string ReorderedRunbook = """
        {"outputSchema":{"properties":{"title":{"type":"string"}},"type":"object"},"inputSchema":{"type":"object"},"description":"Read a synthetic runbook","name":"get_runbook"}
        """;
    private const string InterimRunbook = """
        {"name":"get_runbook","description":"Interim synthetic definition","inputSchema":{"type":"object"}}
        """;
    private const string SiblingRunbook = """
        {"name":"list_runbooks","description":"List synthetic runbooks","inputSchema":{"type":"object"}}
        """;
    private const string ContinuityAnswer = """
        {"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}
        """;

    private static string? ContinuityCursor(JsonRpcMessage request) => request.Params?["cursor"]?.GetValue<string>();

    private static string ContinuityPage(JsonRpcMessage request, string? read) => ContinuityCursor(request) switch
    {
        null => "{\"tools\":[" + read + "],\"nextCursor\":\"next\"}",
        "next" => "{\"tools\":[" + SiblingRunbook + "]}",
        _ => throw new InvalidOperationException("Unexpected synthetic cursor.")
    };

    private static string[] ContinuityNames(JsonNode result) => result["tools"]!.AsArray()
        .Select(tool => tool!["name"]!.GetValue<string>()).ToArray();

    private static string[] ContinuityProjection(JsonNode result) => result["tools"]!.AsArray()
        .OrderBy(tool => tool!["name"]!.GetValue<string>(), StringComparer.Ordinal)
        .Select(tool => tool!.ToJsonString()).ToArray();

    private static void AssertContinuitySuccess(SpaceMcpToolCallResult result, bool observed)
    {
        var response = JsonNode.Parse(Assert.IsType<string>(result.Response))!;
        Assert.Equal("Synthetic release rollback runbook", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(1, response["id"]!.GetValue<int>());
        if (observed) Assert.Equal(SpaceMcpToolCallReason.Completed, result.Reason);
    }

    private static void AssertContinuityRejected(SpaceMcpToolCallResult result, bool observed)
    {
        var response = JsonNode.Parse(Assert.IsType<string>(result.Response))!;
        Assert.Null(response["result"]);
        Assert.NotNull(response["error"]);
        Assert.Equal(1, response["id"]!.GetValue<int>());
        Assert.DoesNotContain("Synthetic release rollback runbook", response.ToJsonString());
        if (observed) Assert.NotEqual(SpaceMcpToolCallReason.Completed, result.Reason);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnBackendNotification")]
    private static extern void ContinuityNotification(SpaceMcpAggregatorGrain grain,
        SpaceBackendSession backend, string method, JsonObject? parameters);

    private sealed record QueuedContinuityCall(Task<SpaceMcpToolCallResult> Result, Action Release);
    private sealed record QueuedPolicyRead(Task Entered, Action Release);

    private sealed class ContinuitySource
    {
        private readonly Policy _policy;
        private readonly MemberServiceTarget _target;
        private readonly SpaceBackendSession _backend;
        public SpaceMcpAggregatorGrain Grain { get; }
        public Policy ActionPolicy => _policy;
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<string?> Pages { get; } = new();
        public Func<JsonRpcMessage, string?> Page { get; set; } = request => ContinuityPage(request, OriginalRunbook);
        public Func<JsonRpcMessage, string?> ToolReply { get; set; } = _ => ContinuityAnswer;
        public Func<JsonRpcMessage, Task<string?>>? ToolReplyAsync { get; set; }

        private ContinuitySource(string serverId, string consumerId, bool http)
        {
            var template = http ? ActionHttpTarget(serverId) : Target(serverId, "Runbooks");
            var consumer = new ConsumerId(consumerId);
            _target = new(template.Server, new Grant
            {
                ConsumerId = consumer,
                Id = new("grant-" + serverId + "-" + consumerId),
                SpaceId = template.Grant.SpaceId,
                McpServerId = template.Grant.McpServerId,
                ApprovedDefinitionDigest = template.Grant.ApprovedDefinitionDigest,
            });
            var pin = Pin(_target);
            _policy = new Policy(pin, _target);
            Grain = MemberCatalogTests.Grain(pin, _policy);
            Consumer(Grain) = consumer;
            Binding(Grain) = new(consumer.Value, SpaceId.Value) { Member = pin };
            _backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
                serverId, "runbooks", "continuity-" + consumerId + "-" + serverId,
                (method, args, ct) => AuthorizeSend(Grain, serverId, method, args, ct));
            Slugs(Grain)[serverId] = _backend.Slug;
            Backends(Grain)[_backend.SessionId] = _backend;
            BySlug(Grain)[_backend.Slug] = _backend;
            _backend.Notification += (method, parameters) => ContinuityNotification(Grain, _backend, method, parameters);
            Forward(_backend) = async (_, frame, ct) =>
            {
                var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
                string? reply;
                switch (request.Method)
                {
                    case "initialize":
                        reply = """{"capabilities":{"tools":{"listChanged":true}}}""";
                        break;
                    case "notifications/initialized":
                        Assert.True(request.IsNotification);
                        return FrameForwardOutcome.Delivered;
                    case "tools/list":
                        Pages.Enqueue(ContinuityCursor(request));
                        reply = Page(request);
                        break;
                    case "tools/call":
                        Calls.Enqueue(request.Params!["name"]!.GetValue<string>());
                        reply = ToolReplyAsync is { } asyncReply ? await asyncReply(request) : ToolReply(request);
                        break;
                    default:
                        throw new InvalidOperationException("Unexpected synthetic operation.");
                }
                if (reply is not null) await ReplyAsync(request, reply, ct);
                return FrameForwardOutcome.Delivered;
            };
        }

        public static async Task<ContinuitySource> CreateAsync(string serverId = "service", string consumerId = "continuity-consumer", bool http = false)
        {
            var source = new ContinuitySource(serverId, consumerId, http);
            await source._backend.InitializeAsync(default).WaitAsync(TestTimeout);
            await source.RefreshAsync();
            Assert.Collection(source.Pages, cursor => Assert.Null(cursor), cursor => Assert.Equal("next", cursor));
            var list = await source.ListAsync();
            Assert.Equal(["runbooks__get_runbook", "runbooks__list_runbooks"], ContinuityNames(list));
            Assert.All(list["tools"]!.AsArray(), tool => Assert.Null(tool!["outputSchema"]));
            return source;
        }

        public Task RefreshAsync() => Refresh(Grain, _backend, default).WaitAsync(TestTimeout);

        public async Task<JsonNode> ListAsync()
        {
            var response = JsonNode.Parse((await Grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
            return Assert.IsAssignableFrom<JsonNode>(response["result"]);
        }

        public async Task<SpaceMcpToolCallResult> CallAsync(bool observed, string name)
        {
            var request = Request("tools/call", "runbooks__" + name);
            return observed
                ? await Grain.DispatchToolCallAsync(request).WaitAsync(TestTimeout)
                : new(await Grain.DispatchAsync(request).WaitAsync(TestTimeout), default);
        }

        public QueuedContinuityCall HoldBeforePolicy(bool observed, string name)
        {
            var read = HoldNextPolicyRead();
            var pending = CallAsync(observed, name);
            Assert.True(read.Entered.IsCompletedSuccessfully);
            Assert.False(pending.IsCompleted);
            return new(pending, read.Release);
        }

        public QueuedPolicyRead HoldNextPolicyRead()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<MemberServiceTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _policy.Read = () =>
            {
                _policy.Read = null;
                entered.SetResult();
                return gate.Task.WaitAsync(TestTimeout);
            };
            return new(entered.Task, () => gate.TrySetResult(_target));
        }

        public Task ReplyAsync(JsonRpcMessage request, string result, CancellationToken ct = default) =>
            _backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(JsonRpcMessage.Result(request.Id, result) + "\n"), 0, ct);

        public Task NotifyAsync() => _backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(
            JsonRpcMessage.Notification("notifications/tools/list_changed", null) + "\n"), 0, default);
    }
}
