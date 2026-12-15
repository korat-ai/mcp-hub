using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record PublisherAttempt(RelaySession Session, Guid Profile, string Digest, DateTimeOffset Until,
        IMemberSessionAuthority Authority, IDbContextFactory<KoratDbContext> Databases, Korat.Grains.SessionGrain ReceiverGrain)
    {
        public Task<Func<bool>?> CheckAsync(IMemberSessionAuthority? authority = null, CancellationToken ct = default) =>
            new EfMetadataRepository(Databases, authority ?? Authority).CheckPublisherDispatchAsync(
                Session.Id, Session.AgentConnectionId, Session.SpaceId, Session.McpServerId, Session.PublisherNodeId,
                Profile, Digest, ct);

        public Task CloseAsync() => Receiver(new EfMetadataRepository(Databases, Authority), Session.Id)
            .CloseAsync(SessionCloseReason.Revoked);
    }

    private static async Task<PublisherAttempt> OpenPublisherAttemptAsync(IServiceProvider services, ReviewClock clock,
        MemberBindingKey key, Guid profileId, SessionId id)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var databases = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        var authority = new MemberSessionAuthority(scopes);
        var policy = new MemberServicePolicy(scopes, clock);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        var live = Assert.IsType<MemberServiceSnapshot>(await service.ResolveServiceAsync(key, null, default));
        var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
        var consumer = live.Binding.Approval.Client.Consumer;
        var server = live.Target.Server;
        var handle = MintIntentHandle();
        var digest = McpServerDefinition.Digest(server);
        Assert.True(await policy.ReserveHandleAsync(pin, consumer, handle, default));
        Assert.True(await policy.ReserveBackendAsync(pin, consumer, handle, id, server.PublisherNodeId,
            server.Transport, digest, default));
        var receiver = Receiver(new EfMetadataRepository(databases, authority), id);
        var session = await receiver.OpenAsync(live.Target.Grant.Id, consumer, server.Id,
            SessionAdmission.AggregatorSentinelNodeId, server.PublisherNodeId, GatewayId.New(), server.SpaceId,
            SpaceMcpConsumerIdentity.SyntheticConnectionId(handle));
        var until = new[] { live.DirectoryUntil, live.Binding.Path.ExpiresAt, live.Binding.ExpiresAt }.Min();
        return new(session, profileId, digest, until, authority, databases, receiver);
    }

    [Fact]
    public Task ServicePublisherDispatchRequiresOriginalSessionProfileAndExactDestination()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, _) =>
        {
            var attempt = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var s = attempt.Session;
            var registration = await db.Set<OrganizationPublisherProfile>().AsNoTracking().SingleAsync();
            Assert.NotEqual(registration.Revision, registration.SourceRevision);
            Assert.Equal(registration.Revision, (await db.Set<MemberBackendIntent>().SingleAsync()).ExecutionBinding);
            var before = await CaptureLiveBindingStoreAsync(db);
            Assert.True(Assert.IsType<Func<bool>>(await attempt.CheckAsync())());
            Assert.Equal(before, await CaptureLiveBindingStoreAsync(db));

            var repo = new EfMetadataRepository(attempt.Databases, attempt.Authority);
            Task<Func<bool>?> Check(SessionId? session = null, ConnectionId? connection = null, SpaceId? space = null,
                McpServerId? server = null, NodeId? publisher = null, Guid? localProfile = null, string? digest = null) =>
                repo.CheckPublisherDispatchAsync(session ?? id, connection ?? s.AgentConnectionId, space ?? s.SpaceId,
                    server ?? s.McpServerId, publisher ?? s.PublisherNodeId, localProfile ?? profile, digest ?? attempt.Digest);
            Assert.Null(await Check(session: SessionId.New()));
            Assert.Null(await Check(connection: ConnectionId.New()));
            Assert.Null(await Check(space: SpaceId.New()));
            Assert.Null(await Check(server: McpServerId.New()));
            Assert.Null(await Check(publisher: NodeId.New()));
            Assert.Null(await Check(localProfile: Guid.Empty));
            Assert.Null(await Check(localProfile: registration.Revision));
            Assert.Null(await Check(localProfile: registration.SourceRevision));
            Assert.Null(await Check(digest: Guid.NewGuid().ToString("N")));
            Assert.Null(await new EfMetadataRepository(attempt.Databases).CheckPublisherDispatchAsync(id,
                s.AgentConnectionId, s.SpaceId, s.McpServerId, s.PublisherNodeId, profile, attempt.Digest));
            Assert.Null(await attempt.CheckAsync(new AfterHttpDispatchAuthorityRead(attempt.Authority,
                _ => throw new InvalidOperationException("Instantaneous authority cannot authorize a publisher."))));
            Assert.True(Assert.IsType<Func<bool>>(await Check())());
            await attempt.CloseAsync();
            Assert.Null(await Check());
        }, id);
    }

    [Fact]
    public Task ServicePublisherDispatchReservesTheFullChallengeLifetimeThroughTheWriterWait()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, profile, _) =>
        {
            var attempt = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var boundary = attempt.Until - MemberDispatchProtocol.Lifetime;
            clock.Now = boundary.AddTicks(-10);
            var allowed = Assert.IsType<Func<bool>>(await attempt.CheckAsync());
            Assert.True(allowed());
            clock.Now = boundary;
            Assert.False(allowed());
            Assert.Null(await attempt.CheckAsync());
            clock.Now = attempt.Until;
            Assert.False(allowed());
            Assert.Null(await attempt.CheckAsync());
            await attempt.CloseAsync();
        }, id);
    }

    [Fact]
    public Task ServicePublisherDispatchReapprovalCannotRestoreAnOldAttempt()
    {
        var oldId = SessionId.New();
        var newId = SessionId.New();
        return WithLocalProfileApprovalsAsync(async (db, services, clock, key, profile, withdraw, reapprove) =>
        {
            var old = await OpenPublisherAttemptAsync(services, clock, key, profile, oldId);
            Assert.True(Assert.IsType<Func<bool>>(await old.CheckAsync())());
            await withdraw();
            Assert.Null(await old.CheckAsync());
            var fresh = await OpenPublisherAttemptAsync(services, clock, await reapprove(), profile, newId);
            Assert.Equal(old.Session.ConsumerId, fresh.Session.ConsumerId);
            Assert.Equal(old.Session.McpServerId, fresh.Session.McpServerId);
            Assert.NotEqual(old.Session.GrantId, fresh.Session.GrantId);
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == oldId.Value && s.Status == SessionStatus.Active));
            Assert.Null(await old.CheckAsync());
            Assert.True(Assert.IsType<Func<bool>>(await fresh.CheckAsync())());
            await old.CloseAsync();
            Assert.True(Assert.IsType<Func<bool>>(await fresh.CheckAsync())());
            await fresh.CloseAsync();
        }, oldId, newId);
    }
}
