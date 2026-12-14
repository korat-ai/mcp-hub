using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Microsoft.Extensions.DependencyInjection;
using Korat.Cloud.Orleans;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceSessionReceiverUsesOnlyTheApprovedLocalComputer()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (_, services, clock, key, _, withdraw) =>
        {
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var databases = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = new MemberServicePolicy(scopes, clock);
            await using var scope = services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var live = Assert.IsType<MemberServiceSnapshot>(await service.ResolveServiceAsync(key, null, default));
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
            var consumer = live.Binding.Approval.Client.Consumer;
            var server = live.Target.Server;
            var handle = MintIntentHandle();
            Assert.Equal("Stdio", server.Transport);
            Assert.True(await policy.ReserveHandleAsync(pin, consumer, handle, default));
            Assert.True(await policy.ReserveBackendAsync(pin, consumer, handle, id,
                server.PublisherNodeId, server.Transport, McpServerDefinition.Digest(server), default));
            var receiver = Receiver(new EfMetadataRepository(databases, new MemberSessionAuthority(scopes)), id);
            var gateway = GatewayId.New();
            Task<RelaySession> Open(NodeId node) => receiver.OpenAsync(live.Target.Grant.Id, consumer,
                server.Id, SessionAdmission.AggregatorSentinelNodeId, node, gateway, server.SpaceId,
                SpaceMcpConsumerIdentity.SyntheticConnectionId(handle));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(NodeId.New()));
            Assert.Equal(id, (await Open(server.PublisherNodeId)).Id);
            Assert.Equal(server.PublisherNodeId, (await receiver.GetAsync()).PublisherNodeId);
            await withdraw();
            Assert.Equal(SessionStatus.Failed, (await receiver.GetAsync()).Status);
            await receiver.CloseAsync(SessionCloseReason.Revoked);
            receiver = Receiver(new EfMetadataRepository(databases, new MemberSessionAuthority(scopes)), id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(server.PublisherNodeId));
            Assert.Equal(SessionStatus.Failed, (await receiver.GetAsync()).Status);
            await using var observer = await databases.CreateDbContextAsync();
            var row = await observer.Sessions.AsNoTracking().SingleAsync();
            Assert.Equal((id.Value, server.PublisherNodeId.Value, SessionStatus.Closed),
                (row.Id, row.PublisherNodeId, row.Status));
            Assert.True((await observer.Set<MemberSessionReceipt>().SingleAsync()).Sealed);
        }, expectedClosed: id);
    }

    [Fact]
    public Task ServiceSessionReceiverEvictsTheCachedRouteWhenThePermissionIsGone() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(fixture);
            var receiver = Receiver(fixture, id);
            var request = ReceiverRequest(fixture, handle, id);
            await ReceiveAsync(receiver, request);
            var inspector = new McpToolCallInspector(InvalidationFake<IMcpToolCallSink>((_, _) =>
                throw new NotSupportedException()), NullLogger<McpToolCallInspector>.Instance);
            await using var table = new SessionRoutingTable(new NullRelayBackplane(), null!, inspector,
                key => key == id.Value ? receiver : throw new NotSupportedException(),
                _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance);
            table.OpenSession(id, request.ClientNodeId, request.PublisherNodeId,
                request.McpServerId, request.SpaceId, request.AgentConnectionId, isHttpCloud: true);
            await table.SweepClosedSessionsForTestAsync();
            Assert.NotNull(table.GetParticipants(id));
            await fixture.Withdraw();
            await table.SweepClosedSessionsForTestAsync();
            Assert.Null(table.GetParticipants(id));
            Assert.Equal(SessionStatus.Failed, (await receiver.GetAsync()).Status);
            await using var db = await fixture.Databases.CreateDbContextAsync();
            Assert.Null((await db.Set<MemberActivation>().SingleAsync()).InvalidationCompletedAt);
        });

    [Fact]
    public Task ServiceSessionReceiverReaperCanRetryFailedOwnerClose()
    {
        var fault = new FailFirstSessionClose();
        return WithApprovedOpeningAsync(async fixture =>
        {
            var id = SessionId.New();
            var request = await LegacyReceiverRequestAsync(fixture, MintIntentHandle(), id, owner: true);
            var receiver = Receiver(fixture, id, enabled: false);
            await ReceiveAsync(receiver, request);
            await receiver.RecordBytesAsync(100, 200);
            fault.Session = id;
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => receiver.CloseAsync(SessionCloseReason.Completed));
            Assert.True(DataExceptionTranslationFilter.ShouldTranslate(failure));
            Assert.Equal(SessionStatus.Failed, (await receiver.GetAsync()).Status);
            var repo = new EfMetadataRepository(fixture.Databases);
            Assert.Equal(SessionStatus.Active, (await repo.GetSessionAsync(id))!.Status);
            await receiver.CloseAsync(SessionCloseReason.Abandoned);
            await receiver.RecordBytesAsync(15, 25);
            var saved = Assert.IsType<RelaySession>(await repo.GetSessionAsync(id));
            Assert.Equal((SessionStatus.Closed, SessionCloseReason.Abandoned, 115L, 225L),
                (saved.Status, saved.CloseReason!.Value, saved.BytesClientToServer, saved.BytesServerToClient));
        }, fault);
    }

    private sealed class FailFirstSessionClose : SaveChangesInterceptor
    {
        public SessionId? Session { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Session is { } id && data.Context!.ChangeTracker.Entries<SessionRecord>().Any(entry =>
                entry.Entity.Id == id.Value && entry.Entity.Status == SessionStatus.Closed))
            {
                Session = null;
                throw new DbUpdateException("Synthetic close failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public Task ServiceSessionReceiverReaperCanStillFindOwnerAfterLostOpenReply()
    {
        var fault = new SessionOrderCommitFault(committed: true);
        return WithApprovedOpeningAsync(async fixture =>
        {
            var id = SessionId.New();
            var request = await LegacyReceiverRequestAsync(fixture, MintIntentHandle(), id, owner: false);
            var receiver = Receiver(fixture, id, enabled: false);
            fault.Session = id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(receiver, request));
            Assert.Equal(1, fault.Commits);
            Assert.Equal(default, (await receiver.GetAsync()).Id);
            var repo = new EfMetadataRepository(fixture.Databases);
            Assert.Equal(SessionStatus.Active, (await repo.GetSessionAsync(id))!.Status);
            await receiver.CloseAsync(SessionCloseReason.Abandoned);
            var saved = Assert.IsType<RelaySession>(await repo.GetSessionAsync(id));
            Assert.Equal(SessionStatus.Closed, saved.Status);
            Assert.Equal(SessionCloseReason.Abandoned, saved.CloseReason);
        }, fault);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionReceiverReaperRefinesColdRestartOnlyForLegacySessions(bool member) =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = member ? await ReserveSessionOrderAsync(fixture) : (MintIntentHandle(), SessionId.New());
            var request = member ? ReceiverRequest(fixture, handle, id)
                : await LegacyReceiverRequestAsync(fixture, handle, id, owner: true);
            await ReceiveAsync(Receiver(fixture, id), request);
            var cold = Receiver(fixture, id);
            await cold.OnActivateAsync(default);
            var initial = await cold.GetAsync();
            Assert.Equal(SessionStatus.Closed, initial.Status);
            Assert.Equal(SessionCloseReason.ServiceRestart, initial.CloseReason);
            Assert.NotNull(initial.EndedAt);
            var repo = new EfMetadataRepository(fixture.Databases);
            var persisted = Assert.IsType<RelaySession>(await repo.GetSessionAsync(id));
            Assert.Equal((initial.Status, initial.CloseReason, initial.StartedAt, initial.EndedAt),
                (persisted.Status, persisted.CloseReason, persisted.StartedAt, persisted.EndedAt));

            await cold.CloseAsync(SessionCloseReason.Abandoned);
            var repeated = await cold.GetAsync();
            var end = Assert.IsType<RelaySession>(await repo.GetSessionAsync(id));
            Assert.Equal(initial.EndedAt, repeated.EndedAt);
            Assert.Equal(initial.EndedAt, end.EndedAt);
            Assert.Equal(initial.StartedAt, end.StartedAt);
            Assert.Equal(member ? SessionCloseReason.ServiceRestart : SessionCloseReason.Abandoned, end.CloseReason);
        });

    [Fact]
    public Task ServiceSessionReceiverCompatibilityWriteCannotRestoreEmployeeAccess() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(fixture);
            var repo = new EfMetadataRepository(fixture.Databases);
            var request = ReceiverRequest(fixture, handle, id);
            request.Status = SessionStatus.Active;
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.UpsertSessionAsync(request));
            Assert.Null(await repo.GetSessionAsync(id));
            var receiver = Receiver(fixture, id);
            await ReceiveAsync(receiver, request);
            await receiver.CloseAsync(SessionCloseReason.Revoked);
            var legacy = await LegacyReceiverRequestAsync(fixture, handle, id, owner: true);
            legacy.Status = SessionStatus.Active;
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.UpsertSessionAsync(legacy));
            var terminal = Assert.IsType<RelaySession>(await repo.GetSessionAsync(id));
            Assert.Equal(request.GrantId, terminal.GrantId);
            Assert.Equal(SessionStatus.Closed, terminal.Status);
        });
}
