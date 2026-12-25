using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Mcp;
using Korat.Relay.V1;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializedMemberAggregatorAdmitsBackendFramesBeforeOnDelivery(bool subscribe)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        var accepted = true;
        var receipts = new List<string>();
        policy.Receiver = policy.Receiver with
        {
            AdmitFrameAsync = (session, _) =>
            {
                receipts.Add(session);
                return Task.FromResult(accepted);
            }
        };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        OpeningInbox? inbox = null;
        await using var routing = OpeningRoutingTable(subscribe: receive =>
        {
            inbox = new OpeningInbox(receive);
            return Task.FromResult<IAsyncDisposable>(inbox);
        });
        var admission = OpeningStub<ISessionAdmission>((method, _) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            return Task.FromResult<AdmissionResult>(new AdmissionResult.Opened(new(OpeningBackendSession), new("gateway"), false));
        });
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission);
        var toolRequest = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Replace only the publisher transport. Admission, registration, binding, handshake
        // replies and tool replies still use the normal aggregator and routing code.
        policy.Read = () =>
        {
            if (Backends(grain).TryGetValue(OpeningBackendSession, out var backend))
                Forward(backend) = SendAsync;
            return Task.FromResult<MemberServiceTarget?>(target);
        };

        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        Assert.Equal([OpeningBackendSession, OpeningBackendSession], receipts);
        Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
        var toolCall = grain.DispatchAsync(JsonRpcMessage.Request(1, "tools/call", new JsonObject
        {
            ["name"] = "runbooks__get_runbook",
            ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" }
        }));
        try
        {
            var request = await toolRequest.Task.WaitAsync(TestTimeout);
            Assert.True(SyntheticRunbooks.Matches(request.Params));
            var readsBeforeReply = policy.Calls.Count;
            var reply = Reply(request, """{"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}""");

            accepted = false;
            await DeliverAsync(reply, expected: false);
            Assert.Equal(3, receipts.Count);
            Assert.Equal(readsBeforeReply, policy.Calls.Count);
            Assert.False(toolCall.IsCompleted);

            accepted = true;
            await DeliverAsync(reply, expected: true);
            Assert.Equal([OpeningBackendSession, OpeningBackendSession, OpeningBackendSession, OpeningBackendSession], receipts);
            var result = JsonNode.Parse((await toolCall.WaitAsync(TestTimeout))!)!;
            Assert.Equal("Synthetic release rollback runbook", result["result"]!["content"]![0]!["text"]!.GetValue<string>());
        }
        finally
        {
            await grain.TerminateAsync().WaitAsync(TestTimeout);
        }

        async Task<FrameForwardOutcome> SendAsync(NodeId _, RelayFrame frame, CancellationToken token)
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            switch (request.Method)
            {
                case "notifications/initialized":
                    return FrameForwardOutcome.Delivered;
                case "tools/call":
                    toolRequest.SetResult(request);
                    return FrameForwardOutcome.Delivered;
                case "initialize":
                    await DeliverAsync(Reply(request, """{"capabilities":{"tools":{}}}"""), expected: true, token);
                    return FrameForwardOutcome.Delivered;
                case "tools/list":
                    await DeliverAsync(Reply(request, SyntheticRunbooks.ToolList), expected: true, token);
                    return FrameForwardOutcome.Delivered;
                default:
                    throw new InvalidOperationException("Unexpected synthetic runbook operation.");
            }
        }

        async Task DeliverAsync(GatewayToNodeMessage message, bool expected, CancellationToken token = default)
        {
            if (subscribe)
                await Assert.IsType<OpeningInbox>(inbox).DeliverAsync(message).WaitAsync(TestTimeout);
            else
                Assert.Equal(expected, await routing.SendToConnectionAsync(connection, message, token).WaitAsync(TestTimeout));
        }
    }

    private static GatewayToNodeMessage Reply(JsonRpcMessage request, string result)
    {
        var response = OpeningReplyFrame();
        response.Frame.Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n");
        return response;
    }
}
