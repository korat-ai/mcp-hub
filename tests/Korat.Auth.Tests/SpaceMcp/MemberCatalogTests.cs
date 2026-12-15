using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Relay.V1;
using Korat.Mcp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    private static readonly ConsumerId ConsumerId = new("member-consumer");
    private static readonly SpaceId SpaceId = new("shared-space");
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task CatalogProjectsOnlyPinnedServiceBeforeSerializingPreviouslyPopulatedCaches()
    {
        var first = Target("first", "Runbooks");
        var second = Target("second", "Runbooks copy");
        var pin = Pin(first);
        var policy = new Policy(pin, first);
        var grain = Grain(pin, policy);
        Seed(grain, first, "runbooks");
        Seed(grain, second, "runbooks-copy");
        Catalog(grain).SetUngranted([new("hidden", "Hidden namesake")]);

        var list = JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")))!)!;

        Assert.Equal(["runbooks__read"], list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
        Assert.DoesNotContain("Hidden", list.ToJsonString());
        Assert.False(Catalog(grain).HasGrantedServer(second.Server.Id.Value));
        Assert.All(policy.Calls, call => Assert.Equal((pin, ConsumerId, SpaceId, first.Server.Id), call));
        // Null repository and cluster are deliberate: any legacy grant or Space-wide read fails.
        Assert.True(policy.Calls.Count > 0);
    }

    [Theory]
    [InlineData("resources/list")]
    [InlineData("resources/templates/list")]
    [InlineData("resources/read")]
    [InlineData("resources/subscribe")]
    [InlineData("resources/unsubscribe")]
    [InlineData("prompts/list")]
    [InlineData("prompts/get")]
    [InlineData("completion/complete")]
    public async Task UnsupportedSurfacesDoNotExposeBuiltInGuideOrStartBackendWork(string method)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        var response = JsonNode.Parse((await grain.DispatchAsync(Request(method)))!)!;
        Assert.Equal(-32601, response["error"]!["code"]!.GetValue<int>());
        Assert.Empty((await grain.NextNotificationsAsync(74)).Messages);
        Assert.Equal(74, await grain.NextListChangedAsync(74));
    }

    [Fact]
    public async Task WithdrawnPinCannotUseCachedRoutesOrReplacementApprovalAndIndependentServiceSurvives()
    {
        var first = Target("first", "Runbooks");
        var second = Target("second", "Runbooks copy");
        var pin = Pin(first);
        var policy = new Policy(pin, first);
        var grain = Grain(pin, policy);
        Seed(grain, first, "runbooks");
        var secondPin = Pin(second) with { AccountId = pin.AccountId };
        var survivor = Grain(secondPin, new Policy(secondPin, second));
        Seed(survivor, second, "second");
        policy.Current = pin with { Stamp = "replacement-generation" };

        var legacy = await grain.DispatchAsync(Request("tools/call", "runbooks__read"));
        var observed = await grain.DispatchToolCallAsync(Request("tools/call", "runbooks__read"));
        Assert.NotNull(JsonNode.Parse(legacy!)!["error"]);
        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, observed.Reason);
        Assert.False(Catalog(grain).HasGrantedServer(first.Server.Id.Value));
        policy.Current = pin;
        Assert.NotNull(JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")))!)!["error"]);
        Assert.Equal("second__read", JsonNode.Parse((await survivor.DispatchAsync(Request("tools/list")))!)!["result"]!["tools"]![0]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedAndAccessRequestRoutesAreRemovedBeforeBothDispatchEntryPoints(bool observed)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        Catalog(grain).SetUngranted([new("service", "Runbooks")]);
        Seed(grain, Target("other", "Hidden"), "hidden");
        foreach (var name in new[] { "request-access__runbooks", "hidden__read" })
        {
            var json = Request("tools/call", name);
            var response = observed ? (await grain.DispatchToolCallAsync(json)).Response : await grain.DispatchAsync(json);
            Assert.Equal(-32601, JsonNode.Parse(response!)!["error"]!["code"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("definition")]
    [InlineData("grant")]
    [InlineData("consumer")]
    [InlineData("space")]
    [InlineData("status")]
    [InlineData("exception")]
    [InlineData("missing-policy")]
    public async Task InvalidFreshTargetNeverFallsBackToOwnerOrCachedAuthorization(string fault)
    {
        var original = Target("service", "Runbooks");
        var pin = Pin(original);
        var target = Target("service", "Runbooks");
        var grant = target.Grant;
        if (fault == "definition") grant.ApprovedDefinitionDigest = "stale";
        if (fault == "grant") target = new(target.Server, new Grant { Id = new("replacement") });
        if (fault == "consumer") target = new(target.Server, new Grant { Id = original.Grant.Id, ConsumerId = new("other") });
        if (fault == "space") target = new(new McpServer { Id = original.Server.Id, SpaceId = new("unrelated") }, grant);
        if (fault == "status") target.Server.Status = McpServerStatus.Disabled;
        var policy = new Policy(pin, target) { Throw = fault == "exception" };
        var grain = Grain(pin, fault == "missing-policy" ? null : policy);
        Seed(grain, original, "runbooks");
        var result = await grain.DispatchAsync(Request("tools/list"));
        Assert.NotNull(JsonNode.Parse(result!)!["error"]);
        Assert.False(Catalog(grain).HasGrantedServer(original.Server.Id.Value));
    }

    [Fact]
    public async Task TeardownDuringFreshPolicyReadCannotReleaseCatalog()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var wait = new TaskCompletionSource<MemberServiceTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new Policy(pin, target) { Read = () => wait.Task.WaitAsync(TestTimeout) };
        var grain = Grain(pin, policy);
        Seed(grain, target, "runbooks");
        var pending = grain.DispatchAsync(Request("tools/list"));
        TornDown(grain) = true;
        wait.SetResult(target);
        Assert.NotNull(JsonNode.Parse((await pending.WaitAsync(TestTimeout))!)!["error"]);
        Assert.False(Catalog(grain).HasGrantedServer(target.Server.Id.Value));
    }

    [Fact]
    public async Task DeliveryAfterWithdrawalFaultsPendingReadAndDropsPayloadBeforeParsing()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId, target.Server.Id.Value, "runbooks", "session");
        Backends(grain).Add(backend.SessionId, backend);
        var pending = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending(backend)["1"] = pending;
        policy.Current = pin with { Stamp = "new-approval" };
        await grain.OnDeliveryAsync("session", Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"must-not-escape\"}]}}\n"), 0, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.Task.WaitAsync(TestTimeout));
        Assert.False(backend.IsAlive);
        Assert.Empty(Backends(grain));
    }

    [Fact]
    public async Task AuthorizedDeliveryCompletesOnlyMatchingPendingLocalRequest()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId, target.Server.Id.Value, "runbooks", "session");
        Backends(grain).Add(backend.SessionId, backend);
        var pending = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending(backend)["1"] = pending;
        await grain.OnDeliveryAsync("session", Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"synthetic\"}]}}\n"), 0, null);
        Assert.Contains("synthetic", (await pending.Task.WaitAsync(TestTimeout)).Raw());
    }

    [Fact]
    public async Task MemberRejectsBackendRequestsAndStillProcessesTheNextReplyInOneBatch()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId, "service", "runbooks", "session",
            (method, args, ct) => AuthorizeSend(grain, "service", method, args, ct));
        var pending = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending(backend)["1"] = pending;
        var replies = new List<JsonNode>();
        Forward(backend) = (_, frame, _) =>
        {
            replies.Add(JsonNode.Parse(frame.Ciphertext.ToStringUtf8())!);
            return Task.FromResult(FrameForwardOutcome.Delivered);
        };
        const string batch = """
            {"jsonrpc":"2.0","id":"request","method":"roots/list"}
            {"jsonrpc":"2.0","id":1,"result":{"content":[]}}
            """;
        await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(batch + "\n"), 0, default).WaitAsync(TestTimeout);
        var reply = Assert.Single(replies);
        Assert.Equal("request", reply["id"]!.GetValue<string>());
        Assert.Equal(-32601, reply["error"]!["code"]!.GetValue<int>());
        Assert.Single(policy.Calls);
        Assert.Equal("1", (await pending.Task.WaitAsync(TestTimeout)).IdAsString);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializeWaitRacingTeardownPreservesOnlyExistingOwnerCompletion(bool employee)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        var ctx = new SpaceMcpSessionContext(ConsumerId, SpaceId, new(OwnerId));
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        InitContext(grain) = ctx with { Member = employee ? pin : null };
        Binding(grain) = Binding(grain)! with { Member = employee ? pin : null };
        InitTask(grain) = waiting.Task;
        var result = employee ? grain.InitializeMemberAsync(ctx, pin, "{}") : grain.InitializeAsync(ctx, "{}");
        TornDown(grain) = true;
        waiting.SetResult("{}");
        if (employee) await Assert.ThrowsAsync<InvalidOperationException>(() => result.WaitAsync(TestTimeout));
        else Assert.Equal("{}", await result.WaitAsync(TestTimeout));
        Assert.Null(await grain.GetBindingAsync());
    }

    [Fact]
    public async Task BackendChecksAuthorityBeforeEveryRequestIncludingPagesAndAcknowledgement()
    {
        var methods = new List<string?>();
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId, "service", "runbooks", "session",
            (method, _, _) => { methods.Add(method); return Task.FromResult(false); });
        foreach (var method in new[] { "initialize", "tools/list", "tools/call" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => backend.SendRequestAsync(method, null, CancellationToken.None, TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.SendNotificationAsync("notifications/initialized", null, CancellationToken.None));
        Assert.Equal(["initialize", "tools/list", "tools/call", "notifications/initialized"], methods);
        Assert.Empty(Pending(backend));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedMemberRegistrationCleansPartialEffectsEvenBeforeInitialization(bool delivery, bool invalidateDuringWait)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        Initialized(grain) = false;
        bool indexed = false, installed = false;
        Task RemoveIndex() { indexed = false; return Task.CompletedTask; }
        Task RemoveDelivery() { installed = false; return Task.CompletedTask; }
        Task RegisterIndex()
        {
            indexed = true;
            return delivery ? Task.CompletedTask : Task.FromException(new InvalidOperationException("lost reply"));
        }
        if (delivery)
        {
            await RegisterPart(grain, pin, false, RegisterIndex, RemoveIndex);
            Assert.True(indexed);
            Task Install()
            {
                if (invalidateDuringWait) Invalidate(grain);
                installed = true;
                return invalidateDuringWait ? Task.CompletedTask : Task.FromException(new InvalidOperationException("subscription failed"));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterPart(grain, pin, true, Install, RemoveDelivery));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterPart(grain, pin, false, RegisterIndex, RemoveIndex));
        }
        Assert.False(indexed);
        Assert.False(installed);
        Assert.Null(await grain.GetBindingAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterPart(grain, pin, false, RegisterIndex, RemoveIndex));
        Assert.False(indexed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledRegistrationCompensatesAnEntryInstalledAfterCancellation(bool delivery)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        Initialized(grain) = false;
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = false;
        var consumer = false;
        if (delivery)
            await RegisterPart(grain, pin, false, () => { consumer = true; return Task.CompletedTask; },
                () => { consumer = false; return Task.CompletedTask; });
        var checks = policy.Calls.Count;
        var registration = RegisterPart(grain, pin, delivery, async () =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TestTimeout);
            registered = true;
        }, () => { registered = false; return Task.CompletedTask; }, cancel.Token);
        await entered.Task.WaitAsync(TestTimeout);
        cancel.Cancel();
        Assert.False(registration.IsCompleted);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(TestTimeout));
        Assert.False(consumer);
        Assert.False(registered);
        Assert.Null(await grain.GetBindingAsync());
        Assert.Equal(checks, policy.Calls.Count);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RegisterMemberPartAsync")]
    private static extern Task RegisterPart(SpaceMcpAggregatorGrain grain, MemberServicePin pin, bool delivery,
        Func<Task> register, Func<Task> undo, CancellationToken ct = default);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InvalidateMemberLocal")]
    private static extern void Invalidate(SpaceMcpAggregatorGrain grain);

    [Fact]
    public async Task InitializationCannotCoalesceDifferentRightsAndReturnsToolsOnly()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        var ctx = new SpaceMcpSessionContext(ConsumerId, SpaceId, new(OwnerId));
        InitContext(grain) = ctx with { Member = pin };
        InitTask(grain) = Task.FromResult(MemberInitialize("2025-06-18"));
        var result = JsonNode.Parse(await grain.InitializeMemberAsync(ctx, pin, "{}"))!;
        Assert.Equal(["tools"], result["capabilities"]!.AsObject().Select(p => p.Key));
        Assert.Null(result["instructions"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.InitializeMemberAsync(ctx, pin with { GrantId = "another" }, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.InitializeAsync(ctx, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.InitializeAsync(ctx with { Member = pin }, "{}"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RealToolDispatchRechecksOriginalAuthorityAfterInMemoryBackendWait(bool observed, bool withdraw)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        Seed(grain, target, "runbooks");
        Slugs(grain)[target.Server.Id.Value] = "runbooks";
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            target.Server.Id.Value, "runbooks", "session",
            (method, args, ct) => AuthorizeSend(grain, target.Server.Id.Value, method, args, ct));
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[backend.Slug] = backend;
        var sent = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Forward(backend) = (_, frame, _) =>
        {
            sent.SetResult(JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim()));
            return Task.FromResult(FrameForwardOutcome.Delivered);
        };
        var pending = observed
            ? grain.DispatchToolCallAsync(Request("tools/call", "runbooks__read"))
            : Wrap(grain.DispatchAsync(Request("tools/call", "runbooks__read")));
        var request = await sent.Task.WaitAsync(TestTimeout);
        Assert.Equal("read", request.Params!["name"]!.GetValue<string>());
        if (withdraw) policy.Current = pin with { Stamp = "new-approval" };
        // Complete only the lowest-level local response wait: no network, relay or listener.
        await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(JsonRpcMessage.Result(request.Id,
            "{\"content\":[{\"type\":\"text\",\"text\":\"Synthetic release rollback runbook\"}]}") + "\n"), 0, CancellationToken.None);
        var result = await pending.WaitAsync(TestTimeout);
        if (withdraw)
        {
            Assert.DoesNotContain("Synthetic release rollback", result.Response!);
            Assert.NotNull(JsonNode.Parse(result.Response!)!["error"]);
            Assert.Null(await grain.GetBindingAsync());
            if (observed) Assert.NotEqual(SpaceMcpToolCallReason.Completed, result.Reason);
        }
        else
        {
            Assert.Contains("Synthetic release rollback runbook", result.Response!);
            Assert.NotNull(await grain.GetBindingAsync());
            if (observed) Assert.Equal(SpaceMcpToolCallReason.Completed, result.Reason);
        }
        static async Task<SpaceMcpToolCallResult> Wrap(Task<string?> response) => new(await response, default);
    }

    [Fact]
    public async Task DirtyRefreshFetchesToolsOnlyEvenWhenBackendAdvertisesContent()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var grain = Grain(pin, new Policy(pin, target));
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            target.Server.Id.Value, "runbooks", "session",
            (method, args, ct) => AuthorizeSend(grain, target.Server.Id.Value, method, args, ct));
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[backend.Slug] = backend;
        Slugs(grain)[target.Server.Id.Value] = backend.Slug;
        var methods = new List<string?>();
        Forward(backend) = async (_, frame, _) =>
        {
            var message = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            methods.Add(message.Method);
            if (message.Id is not null)
            {
                var response = message.Method == "initialize"
                    ? "{\"capabilities\":{\"tools\":{},\"resources\":{\"subscribe\":true},\"prompts\":{}}}"
                    : "{\"tools\":[{\"name\":\"changed\",\"inputSchema\":{\"type\":\"object\"}}]}";
                await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(JsonRpcMessage.Result(message.Id, response) + "\n"), 0, CancellationToken.None);
            }
            return FrameForwardOutcome.Delivered;
        };
        await backend.InitializeAsync(CancellationToken.None).WaitAsync(TestTimeout);
        await Refresh(grain, backend, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list"], methods);
        Assert.Equal("runbooks__changed", JsonNode.Parse(Catalog(grain).ToolsListJson())!["tools"]![0]!["name"]!.GetValue<string>());
        Assert.Empty((await grain.NextNotificationsAsync(0)).Messages);
    }

    [Fact]
    public async Task ConfirmedNonDeliveryDoesNotRetryUnderReplacementAuthority()
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        Seed(grain, target, "runbooks");
        Slugs(grain)[target.Server.Id.Value] = "runbooks";
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            target.Server.Id.Value, "runbooks", "session",
            (method, args, ct) => AuthorizeSend(grain, target.Server.Id.Value, method, args, ct));
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[backend.Slug] = backend;
        var sends = 0;
        Forward(backend) = (_, _, _) =>
        {
            sends++;
            policy.Current = pin with { Stamp = "replacement" };
            return Task.FromResult(FrameForwardOutcome.PeerUnavailable);
        };
        var result = await grain.DispatchToolCallAsync(Request("tools/call", "runbooks__read"));
        Assert.Equal(1, sends);
        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
        Assert.Null(await grain.GetBindingAsync());
    }

    [Theory]
    [InlineData("Revoked")]
    [InlineData("ServerDisabled")]
    public async Task InvalidatingClosePermanentlyDropsBindingBeforeAnyDelayedPolicyOrCleanup(string reason)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target);
        var grain = Grain(pin, policy);
        Seed(grain, target, "runbooks");
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            target.Server.Id.Value, "runbooks", "session");
        Backends(grain)[backend.SessionId] = backend;
        BySlug(grain)[backend.Slug] = backend;
        await grain.OnDeliveryAsync("session", [], 0, reason);
        Assert.Null(await grain.GetBindingAsync());
        Assert.Empty(Backends(grain));
        Assert.False(backend.IsAlive);
        Assert.NotNull(JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")))!)!["error"]);
        Assert.Empty(policy.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overlapping_member_sends_check_permission_again_after_the_previous_handoff(bool stillAllowed)
    {
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var allowed = true;
        var sent = new ConcurrentQueue<ulong>();
        var backend = new SpaceBackendSession(null!, SessionAdmission.AggregatorSentinelNodeId,
            "service", "runbooks", "session", (_, _, _) =>
            {
                Interlocked.Increment(ref checks);
                return Task.FromResult(allowed);
            });
        Forward(backend) = async (_, frame, _) =>
        {
            sent.Enqueue(frame.SequenceNumber);
            if (frame.SequenceNumber == 1)
            {
                firstWrite.TrySetResult();
                await resume.Task.WaitAsync(TestTimeout);
            }
            return FrameForwardOutcome.Delivered;
        };
        var first = backend.SendNotificationAsync("notifications/initialized", null, default);
        await firstWrite.Task.WaitAsync(TestTimeout);
        var next = backend.SendNotificationAsync("notifications/cancelled", null, default);
        try
        {
            Assert.False(next.IsCompleted);
            Assert.Equal(1, checks);
            allowed = stillAllowed;
        }
        finally { resume.TrySetResult(); }
        await first.WaitAsync(TestTimeout);
        if (stillAllowed) await next.WaitAsync(TestTimeout);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => next.WaitAsync(TestTimeout));
        Assert.Equal(2, checks);
        Assert.Equal(stillAllowed ? new ulong[] { 1, 2 } : new ulong[] { 1 }, sent.ToArray());
    }

    private static string Request(string method, string? tool = null) => new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method,
        ["params"] = tool is null ? null : new JsonObject { ["name"] = tool },
    }.ToJsonString();
    private static MemberServiceTarget Target(string id, string name)
    {
        var server = new McpServer { Id = new(id), SpaceId = SpaceId, DisplayName = name };
        return new(server, new Grant { Id = new("grant-" + id), SpaceId = SpaceId, ConsumerId = ConsumerId,
            McpServerId = server.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(server) });
    }
    private static MemberServicePin Pin(MemberServiceTarget target) => new(Guid.NewGuid(), "authorization", Guid.NewGuid(),
        "application", "client", SpaceId.Value, target.Server.Id.Value, target.Grant.Id.Value, OwnerId, "original-authority");
    private static void Seed(SpaceMcpAggregatorGrain grain, MemberServiceTarget target, string slug) =>
        Catalog(grain).SetGranted(target.Server.Id.Value, slug, target.Server.DisplayName, [new(slug + "__read", "read", slug, null, "Synthetic")]);
    private static SpaceMcpAggregatorGrain Grain(MemberServicePin pin, IMemberServicePolicy? policy)
    {
        var grain = new SpaceMcpAggregatorGrain(null!, null!, null!, null!, null!, null!, NullLogger<SpaceMcpAggregatorGrain>.Instance, policy);
        Initialized(grain) = true; Space(grain) = SpaceId; Consumer(grain) = ConsumerId; Owner(grain) = new(OwnerId);
        Binding(grain) = new(ConsumerId.Value, SpaceId.Value) { Member = pin };
        return grain;
    }
    private sealed class Policy(MemberServicePin pin, MemberServiceTarget target) : IMemberServicePolicy
    {
        public MemberServicePin Current = pin;
        public bool Throw;
        public Func<Task<MemberServiceTarget?>>? Read;
        public Func<MemberServicePin, ConsumerId, string, CancellationToken, Task<bool>>? Reserve;
        public List<(MemberServicePin, ConsumerId, SpaceId, McpServerId)> Calls { get; } = [];
        public List<(MemberServicePin, ConsumerId, string)> Reservations { get; } = [];
        public Task<MemberServiceTarget?> ResolveAsync(MemberServicePin original, ConsumerId consumer, SpaceId space, McpServerId server, CancellationToken ct)
        {
            Calls.Add((original, consumer, space, server));
            if (Throw) throw new InvalidOperationException("private-policy-error");
            return Read?.Invoke() ?? Task.FromResult(original == Current ? target : null);
        }

        public Task<bool> ReserveHandleAsync(MemberServicePin original, ConsumerId consumer, string handle, CancellationToken ct)
        {
            Reservations.Add((original, consumer, handle));
            return Reserve?.Invoke(original, consumer, handle, ct) ?? Task.FromResult(false);
        }
    }
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RefreshCatalogAsync")] private static extern Task Refresh(SpaceMcpAggregatorGrain grain, SpaceBackendSession backend, CancellationToken ct);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AuthorizeMemberSendAsync")] private static extern Task<bool> AuthorizeSend(SpaceMcpAggregatorGrain grain, string server, string? method, JsonObject? args, CancellationToken ct);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_forwardFrame")] private static extern ref Func<NodeId, RelayFrame, CancellationToken, Task<FrameForwardOutcome>> Forward(SpaceBackendSession backend);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_backendsBySlug")] private static extern ref Dictionary<string, SpaceBackendSession> BySlug(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_reservedSlugsByServerId")] private static extern ref Dictionary<string, string> Slugs(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initialized")] private static extern ref bool Initialized(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tornDown")] private static extern ref bool TornDown(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spaceId")] private static extern ref SpaceId Space(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_consumerIdentity")] private static extern ref ConsumerId Consumer(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_owner")] private static extern ref UserId Owner(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_binding")] private static extern ref SpaceMcpBinding? Binding(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_catalog")] private static extern ref AggregateCatalog Catalog(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_backendsBySessionId")] private static extern ref Dictionary<string, SpaceBackendSession> Backends(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pending")] private static extern ref ConcurrentDictionary<string, TaskCompletionSource<JsonRpcMessage>> Pending(SpaceBackendSession session);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initializeContext")] private static extern ref SpaceMcpSessionContext? InitContext(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initializeTask")] private static extern ref Task<string>? InitTask(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BuildMemberInitializeResultJson")] private static extern string MemberInitialize(SpaceMcpAggregatorGrain? unused, string version);
    private static string MemberInitialize(string version) => MemberInitialize(null, version);
}
