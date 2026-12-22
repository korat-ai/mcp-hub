using System.Text.Json.Nodes;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Fact]
    public async Task OwnerHandshakeRoutesAdmittedRepliesAndListsToolsAndPrompts()
    {
        var target = Target("owner-service", "Runbooks");
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var session = new SessionId("owner-backend");
        var publisher = new NodeId("synthetic-publisher");
        var space = OpeningStub<ISpaceGrain>((method, _) => method.Name == nameof(ISpaceGrain.ListMcpServersAsync)
            ? Task.FromResult<IReadOnlyList<McpServer>>([target.Server]) : throw new NotSupportedException(method.Name));
        var cluster = OpeningStub<IClusterClient>((method, _) => method.Name == nameof(IGrainFactory.GetGrain)
            ? space : throw new NotSupportedException(method.Name));
        var repository = OpeningStub<IMetadataRepository>((method, _) => method.Name switch
        {
            nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(target.Server),
            nameof(IMetadataRepository.GetActiveGrantAsync) => Task.FromResult<Grant?>(target.Grant),
            _ => throw new NotSupportedException(method.Name),
        });
        var inspector = new McpToolCallInspector(OpeningStub<IMcpToolCallSink>((_, _) => null),
            NullLogger<McpToolCallInspector>.Instance);
        var accounting = OpeningStub<ISessionGrain>((method, _) => method.Name == nameof(ISessionGrain.RecordBytesAsync)
            ? Task.CompletedTask : throw new NotSupportedException(method.Name));
        await using var routing = new SessionRoutingTable(new NullRelayBackplane(), null!, inspector,
            _ => accounting, null!, NullLogger<SessionRoutingTable>.Instance);
        var outbound = Channel.CreateUnbounded<RelayFrame>();
        await routing.RegisterStreamAsync(publisher, new OwnerPublisher(outbound.Writer), default);
        var admission = OpeningStub<ISessionAdmission>((_, args) =>
        {
            var principal = Assert.IsType<ConsumerPrincipal>(args![1]);
            Assert.Null(principal.Member);
            Assert.Equal(connection, principal.AgentConnectionId);
            routing.OpenSession(session, principal.RequestingNodeId, publisher, target.Server.Id, SpaceId, connection);
            return Task.FromResult<AdmissionResult>(new AdmissionResult.Opened(session, new("gateway"), false)
            { AdmittedGrantId = target.Grant.Id });
        });
        var owner = OpeningFixture(null, OpeningHandle, routing, _ => Task.CompletedTask, admission,
            cluster: cluster, repository: repository);

        var initializing = owner.InitializeAsync(OpeningContext, "{}");
        await ExchangeAsync("initialize", """{"capabilities":{"tools":{},"prompts":{}}}""");
        await ExchangeAsync("notifications/initialized", null);
        await ExchangeAsync("tools/list", SyntheticRunbooks.ToolList);
        await ExchangeAsync("prompts/list", """{"prompts":[{"name":"rollback"}]}""");
        await initializing.WaitAsync(TestTimeout);
        var tools = JsonNode.Parse((await owner.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
        var prompts = JsonNode.Parse((await owner.DispatchAsync(Request("prompts/list")).WaitAsync(TestTimeout))!)!;
        Assert.Contains(tools["result"]!["tools"]!.AsArray(), t => t?["name"]?.GetValue<string>() == "runbooks__get_runbook");
        Assert.Contains(prompts["result"]!["prompts"]!.AsArray(), p => p?["name"]?.GetValue<string>() == "runbooks__rollback");
        Assert.False(await routing.SendToConnectionAsync(connection, OpeningReplyFrame(), default).WaitAsync(TestTimeout));

        async Task ExchangeAsync(string method, string? result)
        {
            var frame = await outbound.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            Assert.Equal(session.Value, frame.SessionId);
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            Assert.Equal(method, request.Method);
            if (result is null) { Assert.True(request.IsNotification); return; }
            var reply = new RelayFrame
            {
                SessionId = frame.SessionId, Direction = "server_to_client",
                Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n"),
            };
            Assert.True(await routing.ForwardFrameAsync(publisher, reply, default).WaitAsync(TestTimeout));
        }
    }

    private sealed class OwnerPublisher(ChannelWriter<RelayFrame> outbound) : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) =>
            outbound.WriteAsync(message.Frame, ct).AsTask();
    }
}
