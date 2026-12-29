using System.Diagnostics;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Relay.V1;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Client = Korat.Relay.V1.NodeGatewayService.NodeGatewayServiceClient;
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
        var (publisher, agent, session, _) = await OpenSessionAsync(GrpcTestClient.Create(fixture.Factory));
        using var _1 = publisher;
        using var _2 = agent;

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
                await agent.RequestStream.WriteAsync(LargeFrame(session, i));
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

    /// <summary>
    /// The hub waits for a publisher that does not read, but not forever: the publisher's connection
    /// ends at the limit. That holds also when the app that sent the message is gone by then. The app
    /// alone must not end it, because other apps use the same connection.
    /// </summary>
    [Fact]
    public async Task PublisherThatStopsReading_IsDisconnectedAtTheLimitAlsoWhenTheAppHasLeft()
    {
        // On a socket, where the hub can send only as much ahead as in production.
        using var hub = fixture.Factory.WithWebHostBuilder(web => web
            .UseSetting("urls", "http://127.0.0.1:0").UseSetting("Korat:Cloud:GrpcPort", "0"));
        hub.UseKestrel();
        hub.StartServer();
        var addresses = hub.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        using var channel = GrpcChannel.ForAddress(addresses.Last());
        var (publisher, agent, session, publisherNode) = await OpenSessionAsync(new Client(channel));
        using var _1 = publisher;

        await agent.RequestStream.WriteAsync(LargeFrame(session, 1));
        await WaitUntilOthersWaitAsync(hub.Services.GetRequiredService<SessionRoutingTable>(), publisherNode);
        agent.Dispose();

        // The publisher goes on with its heartbeats, as the CLI does, and reads nothing. The replies
        // wait behind the frame. Its own writes fail as soon as the hub has ended the connection.
        var sinceTheAppLeft = Stopwatch.StartNew();
        var connected = true;
        while (connected && sinceTheAppLeft.Elapsed < TimeSpan.FromSeconds(40))
        {
            await Task.Delay(100);
            try { await publisher.RequestStream.WriteAsync(new() { Heartbeat = new() }); }
            catch (Exception ex) when (ex is RpcException or IOException) { connected = false; }
        }
        Assert.InRange(sinceTheAppLeft.Elapsed, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));

        // The client cancels nothing here, so this error comes from the hub.
        await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await publisher.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(20))) { }
        });
    }

    /// <summary>A message is on its way to the node once the next one has to wait behind it.</summary>
    private static async Task WaitUntilOthersWaitAsync(SessionRoutingTable routes, NodeId node)
    {
        for (var i = 0; i < 100; i++)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { Assert.True(await routes.SendToNodeAsync(node, new() { HeartbeatAck = new() }, limit.Token)); }
            catch (OperationCanceledException) { return; }
            await Task.Delay(50);
        }
        Assert.Fail("The large frame did not reach the publisher's connection.");
    }

    private static NodeToGatewayMessage LargeFrame(string session, int number) => new()
    {
        Frame = new()
        {
            SessionId = session,
            SequenceNumber = (ulong)number,
            Direction = "client_to_server",
            Ciphertext = ByteString.CopyFrom(new byte[3_000_000])
        }
    };

    private async Task<(Stream Publisher, Stream Agent, string Session, NodeId PublisherNode)> OpenSessionAsync(Client hub)
    {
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

        var publisher = await ConnectAsync(hub, publisherNode, token, "publisher");
        var agent = await ConnectAsync(hub, agentNode, token, "agent");
        await agent.RequestStream.WriteAsync(new()
        {
            RequestSession = new() { RequestId = "r", AgentClientId = consumer.Value, McpServerId = server.Id.Value }
        });
        return (publisher, agent, (await NextAsync(agent)).SessionOpened.SessionId, publisherNode);
    }

    private static async Task<Stream> ConnectAsync(Client hub, NodeId node, string token, string kind)
    {
        var call = hub.Connect(GrpcTestClient.BearerCallOptions(token));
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
