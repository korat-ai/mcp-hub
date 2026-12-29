using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Serialization;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static ServiceProvider ActionHttpRpcCodecs()
    {
        var services = new ServiceCollection();
        services.AddSerializer(builder => builder.AddAssembly(typeof(MemberToolDispatch).Assembly)
            .AddAssembly(typeof(MemberActionDispatch).Assembly)
            .AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true));
        return services.BuildServiceProvider();
    }

    [Fact]
    public Task ActionHttpRpcStoppingTheAggregatorCancelsTheSourceWhileTheCallerRemainsLive() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            var hub = source.Card.WriterServices.GetRequiredService<IHostApplicationLifetime>();
            var caller = source.Card.ReaderServices.GetRequiredService<IHostApplicationLifetime>();
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = NewStopSignal();
            var resume = NewStopSignal();
            queue.HoldResponse = async (id, token) =>
            {
                entered.TrySetResult(Assert.IsType<int>(id));
                try { await resume.Task.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            };

            var request = WaiterRequest("stopping");
            var pending = source.Grain.DispatchMemberToolCallAsync(request, source.Token);
            try
            {
                var id = await entered.Task.WaitAsync(source.Token);
                Assert.False(pending.IsCompleted);
                hub.StopApplication();
                var dispatch = await pending.WaitAsync(TimeSpan.FromSeconds(5), source.Token);
                Assert.Null(dispatch.Ordinary);
                Assert.Null(dispatch.ReadSelected(request));
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), source.Token);
                Assert.False(caller.ApplicationStopping.IsCancellationRequested);
                Assert.False(source.Token.IsCancellationRequested);
                queue.AssertReceived(source, id);
                queue.AssertNoReply();
            }
            finally { resume.TrySetResult(); }
        });

    [Fact]
    public Task ActionHttpRpcPreservesOneSelectedCallAndValidatesBothWireForms() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            ConnectActionReceiver(source, queue);
            var request = WaiterRequest("17");
            var outcome = await source.Grain.DispatchMemberToolCallAsync(request, source.Token);
            var offered = Assert.Single(queue.OfferedReplies);
            var originalLine = await queue.ReadReplyAsync(checked((int)offered.Dispatch.RequestId), false);
            Assert.True(JsonNode.DeepEquals(originalLine, JsonNode.Parse(offered.Bytes.Span)));
            using var sender = ActionHttpRpcCodecs();
            using var receiver = ActionHttpRpcCodecs();

            MemberToolDispatch RoundTrip(MemberToolDispatch input)
            {
                var bytes = sender.GetRequiredService<Serializer<MemberToolDispatch>>().SerializeToArray(input);
                return receiver.GetRequiredService<Serializer<MemberToolDispatch>>().Deserialize(bytes);
            }

            var copy = RoundTrip(outcome);
            Assert.Null(copy.Ordinary);
            var action = Assert.IsType<MemberActionResult>(copy.ReadSelected(request));
            Assert.Equal(source.Admission.Pin.ServerId, action.ServerId);
            Assert.Equal(EmployeeCatalogHash(EmployeeCatalogRead), action.ToolId);
            AssertRunbookResult(JsonNode.Parse(action.Bytes.Span)!["result"]);
            Assert.Equal("{}", JsonSerializer.Serialize(copy));
            Assert.Equal(nameof(MemberToolDispatch), copy.ToString());
            Assert.Equal(offered.Dispatch, action.Source.Dispatch);
            Assert.Equal(offered.Bytes, action.Source.Bytes);
            Assert.Equal(offered.Digest(), action.Source.Digest());
            queue.AssertReceived(source, (int)offered.Dispatch.RequestId);
            queue.AssertNoOrdinaryReply();
            Assert.Null(copy.ReadSelected(WaiterRequest(17)));
            Assert.Null(copy.ReadSelected(request.Replace("release-rollback", "different")));
            var receipt = Assert.IsType<MemberActionReceipt>(copy.Receipt);
            var mixed = copy with { ServiceResult = new("{}", SpaceMcpToolCallReason.Completed) };
            foreach (var invalid in new[]
            {
                mixed, copy with { ClientIdJson = "17" }, copy with { Reason = SpaceMcpToolCallReason.BackendError },
                copy with { Digest = offered.Digest() }, copy with { RequestBinding = action.Digest },
                copy with { MappedBytes = offered.Bytes.ToByteArray() },
                copy with { Receipt = receipt with { IsRefusal = true } },
                copy with { Receipt = receipt with { Dispatch = receipt.Dispatch with { AttemptId = Guid.NewGuid() } } },
                copy with { Receipt = null }, MemberToolDispatch.Withheld()
            })
            {
                var rejected = RoundTrip(invalid);
                Assert.Null(rejected.Ordinary);
                Assert.Null(rejected.ReadSelected(request));
            }

            // Both outcomes contain precisely the same public error. Only the verified
            // receipt and reason identify a refusal. Round-trip each independently.
            var refusal = MemberActionReply.Refused(offered.Dispatch);
            var realError = MemberActionReply.Bind(offered.Dispatch, HttpMcpMessage.Parse(refusal.Bytes.ToStringUtf8()));
            var members = new[] { refusal, Assert.IsType<MemberActionReply>(realError) };
            var numeric = WaiterRequest(17);
            foreach (var original in members)
            {
                var mapped = Assert.IsType<MemberActionResult>(MemberActionResult.Map(original, JsonRpcMessage.Parse(numeric)));
                var transported = RoundTrip(MemberToolDispatch.FromSelected(mapped));
                var restored = Assert.IsType<MemberActionResult>(transported.ReadSelected(numeric));
                Assert.Equal(original.IsRefusal, restored.Source.IsRefusal);
                Assert.Equal(original.IsRefusal ? SpaceMcpToolCallReason.GrantUnavailable : SpaceMcpToolCallReason.BackendError,
                    restored.Reason);
                Assert.Equal("17", restored.ClientIdJson);
                Assert.Equal(mapped.Bytes, restored.Bytes);
                Assert.Null((transported with { Receipt = transported.Receipt! with { IsRefusal = !original.IsRefusal } })
                    .ReadSelected(numeric));
            }

            foreach (var errorData in new[] { "", ",\"data\":null", ",\"data\":{\"nested\":[null,2]}" })
            {
                var error = "{\"code\":-32001,\"message\":\"Source failure\"" + errorData + "}";
                var backend = HttpMcpMessage.Parse($$"""{"jsonrpc":"2.0","id":{{offered.Dispatch.RequestId}},"error":{{error}}}""");
                var original = Assert.IsType<MemberActionReply>(MemberActionReply.Bind(offered.Dispatch, backend));
                var mapped = Assert.IsType<MemberActionResult>(MemberActionResult.Map(original, JsonRpcMessage.Parse(numeric)));
                var restored = Assert.IsType<MemberActionResult>(RoundTrip(MemberToolDispatch.FromSelected(mapped)).ReadSelected(numeric));
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(error), JsonNode.Parse(restored.Bytes.Span)!["error"]));
            }
        });

    [Fact]
    public Task ActionHttpRpcHiddenAndUnknownAreIdenticalAndNotificationHasNoWrite() =>
        WithQueuedActionsAsync(async (source, queue) =>
        {
            async Task<MemberToolDispatch> Call(string request) =>
                await source.Grain.DispatchMemberToolCallAsync(request, source.Token);

            var hidden = await Call(EmployeeCatalogCallRequest(InstalledHidden));
            var absent = await Call(EmployeeCatalogCallRequest(EmployeeCatalogAbsent));
            var denial = Assert.IsType<SpaceMcpToolCallResult>(hidden.Ordinary);
            Assert.Equal(denial, absent.Ordinary);
            Assert.Null(denial.ServerId);
            Assert.Null(denial.ToolId);
            AssertEmployeeCatalogError(JsonNode.Parse(denial.Response!)!, 7, -32601, "unknown tool");

            var request = JsonNode.Parse(ReadRunbook)!.AsObject();
            request.Remove("id");
            var notice = await Call(request.ToJsonString());
            Assert.Null(Assert.IsType<SpaceMcpToolCallResult>(notice.Ordinary).Response);
            request["id"] = null;
            Assert.Null((await Call(request.ToJsonString())).Ordinary);
            request["id"] = "17";
            request["params"]!["arguments"] = new JsonArray();
            var invalid = await Call(request.ToJsonString());
            Assert.Null(invalid.Ordinary);
            Assert.Null(invalid.ReadSelected(request.ToJsonString()));
            queue.AssertReceived(source);
            Assert.Empty(queue.OfferedReplies);
        });
}
