using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpReturnsExactSelectedBytesInBothTelemetryModes(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ids = new List<int>();
            const string uri = "docs://fixture/a%2Fb?q=100%25#part";
            foreach (var id in new JsonNode[] { JsonValue.Create(17)!, JsonValue.Create("17")! })
            {
                var request = WaiterRequest(id);
                var mapped = await AssertSelectedHttpReplyAsync(entry, request, ids);
                var json = JsonNode.Parse(mapped.Bytes.Span)!;
                Assert.Equal(id.ToJsonString(), json["id"]!.ToJsonString());
                AssertRunbookResult(json["result"]);
            }
            Assert.NotEqual(ids[0], ids[1]);

            var resource = new JsonObject
            {
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "resource_link", ["name"] = "Runbook", ["uri"] = uri },
                    new JsonObject { ["type"] = "text", ["text"] = uri })
            };
            entry.Source.Transport.OverrideCallResult = resource.ToJsonString();
            var link = await AssertSelectedHttpReplyAsync(entry, WaiterRequest("link"), ids);
            resource["content"]![0]!["uri"] = McpContentCatalog.WrapResourceUri(entry.Member.Opening.Pin.ServerId, uri);
            Assert.True(JsonNode.DeepEquals(resource, JsonNode.Parse(link.Bytes.Span)!["result"]));
            await entry.AssertPeerAsync();
            await AssertSelectedHttpTotalsAsync(entry, ids);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpPreservesErrorDataAndDistinguishesRefusal(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var ids = new List<int>();
            foreach (var kind in new[] { "absent", "null", "nested" })
            {
                var error = SourceActionError();
                if (kind == "absent") error.Remove("data");
                if (kind == "null") error["data"] = null;
                if (kind == "nested")
                    error["data"] = new JsonObject { ["value"] = new JsonArray(1, null, "test") };
                entry.Source.Transport.OverrideCallError = _ => error.DeepClone().AsObject();
                var actual = await AssertSelectedHttpReplyAsync(entry, WaiterRequest(kind), ids);
                Assert.Equal(SpaceMcpToolCallReason.BackendError, actual.Reason);
                var json = JsonNode.Parse(actual.Bytes.Span)!;
                Assert.True(JsonNode.DeepEquals(error, json["error"]));
                Assert.Equal(kind != "absent", json["error"]!.AsObject().ContainsKey("data"));
                Assert.Null(json["result"]);
            }

            // A genuine source error with the local refusal's exact message
            // still requires action output admission and a matched HTTP return.
            var sameError = new JsonObject
            {
                ["code"] = -32000, ["message"] = "The observed tool is unavailable."
            };
            entry.Source.Transport.OverrideCallError = _ => sameError.DeepClone().AsObject();
            var realError = await AssertSelectedHttpReplyAsync(entry, WaiterRequest("same"), ids);
            Assert.Equal(SpaceMcpToolCallReason.BackendError, realError.Reason);
            Assert.False(realError.Source.IsRefusal);
            await AssertSelectedHttpTotalsAsync(entry, ids);

            var pause = NewStopSignal();
            var release = NewStopSignal();
            entry.Queue.BeforeReplyAdmission = async ct =>
            {
                if (pause.TrySetResult()) await release.Task.WaitAsync(ct);
            };
            var request = entry.SendAsync(WaiterRequest("same"));
            try
            {
                Assert.Same(pause.Task, await Task.WhenAny(pause.Task, request).WaitAsync(entry.Token));
                await RemoveOutputActionAsync(entry.Source);
                Assert.False(request.IsCompleted);
            }
            finally { release.TrySetResult(); }
            var refused = await request.WaitAsync(entry.Token);
            Assert.Equal(200, refused.Status);
            Assert.Equal(realError.Bytes.ToByteArray(), refused.Content);
            var refusal = entry.Selected.Last();
            Assert.True(refusal.Source.IsRefusal);
            Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, refusal.Reason);
            Assert.NotEqual(realError.Digest, refusal.Digest);
            var dispatch = refusal.Source.Dispatch;
            await entry.Queue.ReadReplyAsync((int)dispatch.RequestId, refusal: true);
            ids.Add((int)dispatch.RequestId);
            entry.Queue.AssertReceived(entry.Source, ids.ToArray());
            await AssertStartedAsync(entry.Source, dispatch);
            await using var db = Database(entry.Writer);
            Assert.False(await db.Set<MemberActionOutput>().AnyAsync(o => o.AttemptId == dispatch.AttemptId &&
                o.Stage == "http", entry.Token));
            var writes = await entry.WritesAsync();
            Assert.Equal(1 + ids.Count, writes.Length);
            Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));
            Assert.Equal(ids.Count, entry.Dispatches.Count);
            Assert.All(entry.Dispatches, call => Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), call));
            Assert.Equal(refused.Content, entry.Output.Offered.Last());
            Assert.Equal(refused.Content, entry.Output.Returned.Last());
            Assert.Equal(ids.Count, entry.Output.Offered.Count);
            Assert.Equal(ids.Count, entry.Output.Returned.Count);
            await entry.AssertPeerAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpKeepsHiddenAndOrdinaryCallsAndNotificationsSeparate(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var list = await entry.SendAsync("""{"jsonrpc":"2.0","id":11,"method":"tools/list"}""");
            Assert.Equal(200, list.Status);
            AssertRunbookToolList(JsonNode.Parse(list.Body)!["result"], qualified: true);
            var hidden = await entry.SendAsync(EmployeeCatalogCallRequest(InstalledHidden));
            var unresolved = await entry.SendAsync(EmployeeCatalogCallRequest("synthetic_absent"));
            Assert.Equal(200, hidden.Status);
            Assert.Equal(hidden.Content, unresolved.Content);
            AssertEmployeeCatalogError(JsonNode.Parse(hidden.Body)!, 7, -32601, "unknown tool");

            var ping = await entry.SendAsync("""{"jsonrpc":"2.0","id":12,"method":"ping"}""");
            Assert.Equal(200, ping.Status);
            Assert.True(JsonNode.DeepEquals(new JsonObject(), JsonNode.Parse(ping.Body)!["result"]));
            var initialized = await entry.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            Assert.Equal((202, 0, 0), initialized.Summary);

            Assert.Equal(5, entry.Dispatches.Count);
            Assert.Equal(2, entry.Dispatches.Count(call => call == nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync)));
            Assert.Empty(entry.Selected);
            Assert.Equal(2, entry.Ordinary.Count);
            Assert.All(entry.Ordinary, call =>
            {
                Assert.Equal(SpaceMcpToolCallReason.UnresolvedTool, call.Reason);
                Assert.Null(call.ServerId);
                Assert.Null(call.ToolId);
            });
            entry.Queue.AssertReceived(entry.Source);
            Assert.Empty(entry.Queue.OfferedReplies);
            var writes = await entry.WritesAsync();
            Assert.Equal(5, writes.Length);
            Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));
            Assert.Equal(4, entry.Output.Offered.Count);
            Assert.Equal(4, entry.Output.Returned.Count);
            await entry.AssertPeerAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredActionHttpRemainsClosedWithoutDeliveryOptIn(bool telemetry) =>
        WithActionHttpEntryAsync(telemetry, async entry =>
        {
            var reply = await entry.SendAsync(EmployeeCatalogCallRequest(EmployeeCatalogRead));
            Assert.Equal(200, reply.Status);
            AssertEmployeeCatalogError(JsonNode.Parse(reply.Body)!, 7, -32000, "Server unavailable.");
            Assert.Equal(telemetry ? nameof(ISpaceMcpAggregatorGrain.DispatchToolCallAsync)
                : nameof(ISpaceMcpAggregatorGrain.DispatchAsync), Assert.Single(entry.Dispatches));
            Assert.Empty(entry.Selected);
            entry.Queue.AssertReceived(entry.Source);
            Assert.Empty(entry.Queue.OfferedReplies);
            var writes = await entry.WritesAsync();
            Assert.Equal(2, writes.Length);
            Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));
            Assert.Equal(reply.Content, Assert.Single(entry.Output.Offered));
            Assert.Equal(reply.Content, Assert.Single(entry.Output.Returned));
            await entry.AssertPeerAsync();
        }, enabled: false);

    private static async Task<MemberActionResult> AssertSelectedHttpReplyAsync(ActionHttpEntry entry, string request,
        List<int> ids, int otherWrites = 0)
    {
        var before = await entry.WritesAsync();
        var reply = await entry.SendAsync(request);
        Assert.Equal(200, reply.Status);
        Assert.Empty(reply.SessionHandles);
        Assert.Equal(ids.Count + 1, entry.Selected.Count);
        var mapped = entry.Selected.Last();
        Assert.False(mapped.Source.IsRefusal);
        Assert.Equal(mapped.Bytes.ToByteArray(), reply.Content);
        Assert.Equal(mapped.Bytes.ToByteArray(), entry.Output.Offered.Last());
        Assert.Equal(mapped.Bytes.ToByteArray(), entry.Output.Returned.Last());
        Assert.Equal(otherWrites + ids.Count + 1, entry.Output.Offered.Count);
        Assert.Equal(otherWrites + ids.Count + 1, entry.Output.Returned.Count);

        var dispatch = mapped.Source.Dispatch;
        ids.Add((int)dispatch.RequestId);
        var origin = await entry.Queue.ReadReplyAsync((int)dispatch.RequestId, refusal: false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(mapped.Source.Bytes.Span), origin));
        await AssertStartedAsync(entry.Source, dispatch);
        entry.Queue.AssertReceived(entry.Source, ids.ToArray());
        var after = await entry.WritesAsync();
        Assert.Equal(before.Length + 1, after.Length);
        var write = Assert.Single(after.Where(w => before.All(old => old.AttemptId != w.AttemptId)));
        Assert.NotNull(write.ConfirmedAt);
        Assert.Equal(entry.Handle, write.Handle);
        Assert.Equal(dispatch.Evidence.ActivationId, write.ActivationId);
        Assert.Equal(dispatch.Evidence.GrantId, write.GrantId);
        Assert.Equal(dispatch.Evidence.Worker.ActivationVersion, write.ActivationVersion);
        Assert.NotEqual(dispatch.AttemptId, write.AttemptId);

        await using var db = Database(entry.Writer);
        var outputs = await db.Set<MemberActionOutput>().AsNoTracking()
            .Where(o => o.AttemptId == dispatch.AttemptId).ToListAsync(entry.Token);
        var http = Assert.Single(outputs.Where(o => o.Stage == "http"));
        Assert.Equal(write.AttemptId, http.ReservationId);
        Assert.Equal(mapped.Digest, http.Digest);
        Assert.Equal("returned", http.State);
        Assert.NotNull(http.InvokedAt);
        Assert.NotNull(http.FinishedAt);
        Assert.Single(outputs.Where(o => o.Stage == "local"));
        Assert.All(new[] { dispatch.AttemptId.ToString(), dispatch.AdmissionDigest, mapped.Digest, write.AttemptId.ToString() },
            field => Assert.DoesNotContain(field, reply.Body, StringComparison.OrdinalIgnoreCase));
        return mapped;
    }

    private static async Task AssertSelectedHttpTotalsAsync(ActionHttpEntry entry, List<int> ids, int otherWrites = 0)
    {
        entry.Queue.AssertReceived(entry.Source, ids.ToArray());
        Assert.Equal(ids.Count, entry.Queue.OfferedReplies.Count);
        Assert.Equal(ids.Count, entry.Queue.ReturnedReplies.Count);
        Assert.Equal(ids.Count, entry.Selected.Count);
        Assert.Equal(ids.Count, entry.Dispatches.Count);
        Assert.All(entry.Dispatches, call => Assert.Equal(nameof(ISpaceMcpAggregatorGrain.DispatchMemberToolCallAsync), call));
        Assert.Equal(otherWrites + ids.Count, entry.Output.Offered.Count);
        Assert.Equal(otherWrites + ids.Count, entry.Output.Returned.Count);
        var writes = await entry.WritesAsync();
        Assert.Equal(ids.Count + 1, writes.Length); // the registered initializer also writes.
        Assert.All(writes, write => Assert.NotNull(write.ConfirmedAt));
        await using var db = Database(entry.Writer);
        Assert.Equal((long)writes.Length, await db.Set<MemberResponseCoverage>().Where(c => c.Handle == entry.Handle)
            .Select(c => c.AttemptCount).SingleAsync(entry.Token));
        var attempts = await db.Set<MemberActionStart>().Where(r => r.ActivationId == entry.Member.Opening.Pin.ActivationId)
            .ToListAsync(entry.Token);
        Assert.Equal(ids.Count, attempts.Count);
        Assert.All(attempts, start => Assert.NotNull(start.FinishedAt));
        Assert.Equal(ids.Count, await db.Set<MemberActionOutput>().CountAsync(
            r => r.ActivationId == entry.Member.Opening.Pin.ActivationId && r.Stage == "http" && r.State == "returned", entry.Token));
    }
}
