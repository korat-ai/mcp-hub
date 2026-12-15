using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Cloud.IntegrationTests;

internal static class HttpProxySessions
{
    // Direct proxy tests bypass admission. Give the receiver the same
    // committed grant and session it would see after a regular node open.
    internal static async Task<NodeId> OpenHttpProxySessionAsync(this KoratIntegrationFixture fixture,
        McpServer server, SessionId sessionId, ConnectionId connection)
    {
        var repository = fixture.Services.GetRequiredService<IMetadataRepository>();
        var space = await repository.GetSpaceAsync(server.SpaceId) ?? throw new InvalidOperationException();
        var grant = new Grant
        {
            Id = GrantId.New(), ConsumerId = ConsumerId.New(), SpaceId = server.SpaceId, McpServerId = server.Id,
            ApprovedAt = DateTimeOffset.UtcNow, ApprovedByUserId = space.OwnerUserId,
            ApprovedDefinitionDigest = McpServerDefinition.Digest(server)
        };
        await repository.UpsertGrantAsync(grant);
        var node = NodeId.New();
        await fixture.ClusterClient.GetGrain<ISessionGrain>(sessionId.Value).OpenAsync(
            grant.Id, grant.ConsumerId, server.Id, node, new NodeId(string.Empty),
            GatewayId.New(), server.SpaceId, connection);
        return node;
    }
}
