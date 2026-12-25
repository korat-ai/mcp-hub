using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationCompletionPublisherRequiresTheOriginalStopForAClosedStdioSession(bool reserveStop)
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, _, withdraw) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = deadline.Token;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var databases = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = new MemberServicePolicy(scopes, clock);
            await using var scope = services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var live = Assert.IsType<MemberServiceSnapshot>(await publications.ResolveServiceAsync(key, null, ct));
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
            var consumer = live.Binding.Approval.Client.Consumer;
            var server = live.Target.Server;
            Assert.Equal("Stdio", server.Transport);
            var handle = MintIntentHandle();
            var receiver = Assert.IsType<MemberReceiverReservation>(await policy.ReserveReceiverAsync(pin, consumer, handle, ct));
            Assert.True(await receiver.StartAsync(ct));
            Assert.True(await policy.ReserveBackendAsync(pin, consumer, handle, id, server.PublisherNodeId,
                server.Transport, McpServerDefinition.Digest(server), ct));
            var store = new EfMetadataRepository(databases, new MemberSessionAuthority(scopes));
            var grain = Receiver(store, id);
            var session = await grain.OpenAsync(live.Target.Grant.Id, consumer, server.Id,
                SessionAdmission.AggregatorSentinelNodeId, server.PublisherNodeId, GatewayId.New(), server.SpaceId,
                SpaceMcpConsumerIdentity.SyntheticConnectionId(handle));

            var epoch = Guid.NewGuid();
            var lease = Guid.NewGuid();
            if (reserveStop)
                Assert.True(await store.ReservePublisherStopAsync(id, session.AgentConnectionId, server.SpaceId,
                    server.Id, server.PublisherNodeId, epoch, lease, ct));
            await withdraw();
            await grain.CloseAsync(SessionCloseReason.Revoked);
            await receiver.ConfirmAsync(ct);
            await receiver.CloseIndexAsync(ct);
            var claim = Assert.IsType<MemberInvalidationProgress>(
                await new MemberInvalidationQueue(databases).ClaimAsync(TimeSpan.FromMinutes(2), ct));
            Assert.Equal(key.ActivationId, claim.ActivationId);
            Assert.True(await publications.PrepareMemberInvalidationAsync(claim, ct));
            var activation = db.Set<MemberActivation>().Where(a => a.Id == key.ActivationId);
            var stops = db.Set<MemberPublisherStop>().Where(s => s.SessionId == id.Value);
            Assert.Equal(reserveStop, await stops.AnyAsync(ct));
            Assert.False(await stops.AnyAsync(s => s.ConfirmedAt != null, ct));
            Assert.True(await db.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value && r.Sealed, ct));
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == id.Value && s.Status == SessionStatus.Closed &&
                s.CloseReason == SessionCloseReason.Revoked && s.EndedAt != null, ct));
            Assert.False(await store.ConfirmPublisherStopAsync(id, server.SpaceId, server.PublisherNodeId,
                epoch, Guid.NewGuid(), ct));
            Assert.False(await publications.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.Null(await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
            Assert.Equal(reserveStop, await store.ConfirmPublisherStopAsync(id, server.SpaceId, server.PublisherNodeId,
                epoch, lease, ct));
            Assert.Equal(reserveStop, await publications.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.Equal(reserveStop, (await activation.Select(a => a.InvalidationCompletedAt).SingleAsync(ct)).HasValue);
        }, id);
    }
}
