using Google.Protobuf;
using Grpc.Core;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Stream = Grpc.Core.AsyncDuplexStreamingCall<Korat.Relay.V1.NodeToGatewayMessage, Korat.Relay.V1.GatewayToNodeMessage>;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// A node's stream has several writers: its own replies and everything other peers relay to it.
/// gRPC refuses a write that starts while another one is pending. The refusal used to end the
/// stream of a healthy node or lose a frame.
/// </summary>
public sealed class RelayStreamWriteTests(KoratIntegrationFixture fixture) : IClassFixture<KoratIntegrationFixture>
{
    [Fact]
    public async Task HeartbeatRepliesAndLargeFrames_ShareOneStream()
    {
        const int frames = 12;
        const int heartbeats = 60;
        var user = await fixture.SeedUserAsync($"writes-{Guid.NewGuid():N}@example.com", "Writes");
        var token = await fixture.IssueCliTokenAsync(user.UserId);
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(user.SpaceId);
        var publisherNode = NodeId.New();
        var agentNode = NodeId.New();
        var consumer = ConsumerId.New();
        var server = (await space.PublishMcpServerAsync(publisherNode, "fs", "echo", "x"))!;
        await fixture.ClusterClient.GetGrain<IConsumerGrain>(consumer.Value)
            .RegisterAsync(new SpaceId(user.SpaceId), agentNode, "agent");
        var request = await space.CreateAccessRequestAsync(consumer, server.Id, agentNode);
        await space.ApproveAccessRequestAsync(request.Id, user.UserId);

        using var publisher = await ConnectAsync(publisherNode, token, "publisher");
        using var agent = await ConnectAsync(agentNode, token, "agent");
        await agent.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "r", AgentClientId = consumer.Value, McpServerId = server.Id.Value }
        });
        var session = (await NextAsync(agent)).SessionOpened.SessionId;

        var beating = Task.Run(async () =>
        {
            for (var i = 0; i < heartbeats; i++)
            {
                await publisher.RequestStream.WriteAsync(new() { Heartbeat = new() });
                await Task.Delay(10);
            }
        });
        var sending = Task.Run(async () =>
        {
            for (var i = 1; i <= frames; i++)
            {
                await agent.RequestStream.WriteAsync(new()
                {
                    Frame = new()
                    {
                        SessionId = session,
                        SequenceNumber = (ulong)i,
                        Direction = "client_to_server",
                        Ciphertext = ByteString.CopyFrom(new byte[3_000_000])
                    }
                });
            }
        });

        var (receivedFrames, receivedReplies) = (0, 0);
        while (receivedFrames < frames || receivedReplies < heartbeats)
        {
            var message = await NextAsync(publisher);
            if (message.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.Frame)
                Assert.Equal((ulong)++receivedFrames, message.Frame.SequenceNumber);
            else if (message.PayloadCase == GatewayToNodeMessage.PayloadOneofCase.HeartbeatAck)
                receivedReplies++;
        }
        await Task.WhenAll(beating, sending);
    }

    private async Task<Stream> ConnectAsync(NodeId node, string token, string kind)
    {
        var call = GrpcTestClient.Create(fixture.Factory).Connect(GrpcTestClient.BearerCallOptions(token));
        await call.RequestStream.WriteAsync(new() { Hello = new() { NodeId = node.Value, DisplayName = kind, NodeKind = kind } });
        await NextAsync(call);
        return call;
    }

    private static async Task<GatewayToNodeMessage> NextAsync(Stream call)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(await call.ResponseStream.MoveNext(timeout.Token), "the hub ended the stream");
        return call.ResponseStream.Current;
    }
}
