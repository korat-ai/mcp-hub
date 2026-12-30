using Korat.Cloud.Gateways;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Open the owner's own grant and route once, before the employee loses access.
    // Only the server is shared. Each checkpoint must reach this original writer.
    private static async Task<Func<byte, Task>> OpenOwnerDeliveryAsync(ApprovedOpening service,
        SpaceMcpPrincipal owner, SessionRoutingTable sender, SessionRoutingTable receiver,
        List<byte> delivered, CancellationToken ct)
    {
        var id = SessionId.New();
        var request = await LegacyReceiverRequestAsync(service, MintIntentHandle(), id, owner: true);
        Assert.Null(owner.Member);
        Assert.Equal(service.Pin.OwnerId, owner.Owner.Value);
        Assert.Equal((owner.SpaceId, owner.ConsumerIdentity, service.Pin.ServerId),
            (request.SpaceId, request.ConsumerId, request.McpServerId.Value));
        Assert.NotEqual(service.Consumer, request.ConsumerId);
        Assert.NotEqual(service.Pin.GrantId, request.GrantId.Value);

        var session = Receiver(service, id, enabled: false);
        await ReceiveAsync(session, request);
        var store = new EfMetadataRepository(service.Databases);
        var writer = new Broker.RecordingWriter();
        var route = await Broker.RegisterAsync(receiver, request.AgentConnectionId, writer, id, ct);

        return async marker =>
        {
            var grant = await store.GetActiveGrantAsync(owner.SpaceId, owner.ConsumerIdentity, request.McpServerId, ct);
            Assert.NotNull(grant);
            Assert.Equal((request.GrantId, owner.Owner), (grant.Id, grant.ApprovedByUserId));
            await AssertReceiverActiveAsync(service, session, request);
            Assert.True(route.IsActive);
            Assert.False(writer.HasPendingMessages);
            var reply = Broker.Frame(id, marker);
            Assert.True(await sender.SendToConnectionAsync(request.AgentConnectionId, reply, ct));
            var received = await writer.ReadAsync(ct);
            Assert.Equal(id.Value, received.Frame.SessionId);
            var value = Assert.Single(received.Frame.Ciphertext);
            Assert.Equal(marker, value);
            delivered.Add(value);
            Assert.False(writer.HasPendingMessages);
        };
    }
}
