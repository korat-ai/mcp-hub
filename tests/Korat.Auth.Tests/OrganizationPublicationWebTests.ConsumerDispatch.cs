using System.Data.Common;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConsumerDispatchOwnerHttpDoesNotRequireReceiverOrRegistrationTables() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, request.Id, enabled: false), request);
            await using var db = await opening.Databases.CreateDbContextAsync();
            await db.GetService<IMigrator>().MigrateAsync(MemberResponseWritesMigration);
            var repo = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var permission = Assert.IsType<HttpDispatchPermission>(await repo.ReadHttpDispatchAsync(
                request.Id, request.AgentConnectionId, HttpDispatchTarget.Capture(opening.Target.Server), reserveLease: true));
            Assert.False(permission.Employee);
            Assert.True(permission.CanSend());
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsumerDispatchHttpRejectsIndexClosedAfterPolicyCommit(bool reserveLease)
    {
        var afterCommit = new CloseIndexAfterDispatchCommit();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var owner = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await owner.StartAsync(ct));
            var id = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, id, ct));
            var session = await ReceiveAsync(Receiver(opening, id), ReceiverRequest(opening, handle, id));
            var repo = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Task<HttpDispatchPermission?> CheckAsync() =>
                repo.ReadHttpDispatchAsync(id, session.AgentConnectionId, target, reserveLease, ct);

            Assert.True(Assert.IsType<HttpDispatchPermission>(await CheckAsync()).CanSend());
            afterCommit.Arm(owner);
            var result = await CheckAsync();
            Assert.True(afterCommit.Closed);
            Assert.Null(await CheckAsync());
            Assert.Null(result);
        }, afterCommit);
    }

    [Fact]
    public Task ConsumerDispatchPublisherRejectsIndexClosedAfterPolicyCommit()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var policy = new MemberServicePolicy(scopes, clock);
            await using var scope = services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var live = Assert.IsType<MemberServiceSnapshot>(await publications.ResolveServiceAsync(key, null, ct));
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
            var consumer = live.Binding.Approval.Client.Consumer;
            var server = live.Target.Server;
            var handle = MintIntentHandle();
            var digest = McpServerDefinition.Digest(server);
            var owner = Assert.IsType<MemberReceiverReservation>(
                await policy.ReserveReceiverAsync(pin, consumer, handle, ct));
            Assert.True(await owner.StartAsync(ct));
            Assert.True(await policy.ReserveBackendAsync(pin, consumer, handle, id,
                server.PublisherNodeId, server.Transport, digest, ct));

            var afterCommit = new CloseIndexAfterDispatchCommit();
            await using var observed = new ServiceCollection().AddDbContextFactory<KoratDbContext>(o =>
                o.UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(afterCommit)).BuildServiceProvider();
            var repo = new EfMetadataRepository(observed.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                new MemberSessionAuthority(scopes));
            var receiver = Receiver(repo, id);
            var session = await receiver.OpenAsync(live.Target.Grant.Id, consumer, server.Id,
                SessionAdmission.AggregatorSentinelNodeId, server.PublisherNodeId, GatewayId.New(), server.SpaceId,
                SpaceMcpConsumerIdentity.SyntheticConnectionId(handle));
            Task<Func<bool>?> CheckAsync() => repo.CheckPublisherDispatchAsync(id, session.AgentConnectionId,
                server.SpaceId, server.Id, server.PublisherNodeId, profile, digest, ct);

            Assert.True(await owner.AdmitFrameAsync(id.Value, ct));
            Assert.True(Assert.IsType<Func<bool>>(await CheckAsync())());
            afterCommit.Arm(owner);
            var result = await CheckAsync();
            Assert.True(afterCommit.Closed);
            Assert.False(await owner.AdmitFrameAsync(id.Value, ct));
            Assert.Null(await CheckAsync());
            Assert.Null(result);
            await receiver.CloseAsync(SessionCloseReason.Revoked);
        }, id);
    }

    // The policy holds the registration FOR SHARE. Close only after that lock
    // is released and before the repository can issue its final statement.
    private sealed class CloseIndexAfterDispatchCommit : DbTransactionInterceptor
    {
        private MemberReceiverReservation? _owner;
        public bool Closed { get; private set; }

        public void Arm(MemberReceiverReservation owner) => _owner = owner;

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
            await owner.CloseIndexAsync(cancellationToken);
            Assert.False(await owner.IsIndexedAsync(cancellationToken));
            Closed = true;
        }
    }
}
