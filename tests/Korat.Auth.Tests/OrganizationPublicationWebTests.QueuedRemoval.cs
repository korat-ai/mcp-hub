using System.Net;
using System.Threading.Channels;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Orleans;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval(bool self, bool interrupted) =>
        Broker.WithBrokerAsync(url => WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, clock, self);
            var (_, ownerSession, _) = await ApproveRegisteredRunbookOwnerAsync(writer, reader, client, owner, fixedUrl: false);
            var opening = accounts.Member.Opening;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IMetadataRepository>();
            var probe = new QueuedDeliveryProbe(ct);
            await using var cluster = probe.Cluster(opening, url, store);
            await cluster.DeployAsync().WaitAsync(ct);
            var silos = cluster.GetActiveSilos().Select(s => s.SiloAddress).ToArray();
            Assert.Equal(2, silos.Distinct().Count());
            Assert.All(silos, s => Assert.True(IPAddress.IsLoopback(s.Endpoint.Address)));
            var registry = cluster.Client.GetGrain<ISpaceMcpConsumerSessionsGrain>(opening.Consumer.Value);
            Assert.Empty(await PlaceOn(silos[0], registry.ListAsync).WaitAsync(ct));
            var original = await OpenQueuedReceiverAsync(cluster, silos[1], accounts.Member, probe, ct);
            var peer = await OpenQueuedReceiverAsync(cluster, silos[0], accounts.Peer, probe, ct);
            Assert.Equal(silos[0], LocationIn(cluster, registry).SiloAddress);
            Assert.Equal(original.Handle, Assert.Single(await registry.ListAsync().WaitAsync(ct)));

            await using var link = new NatsConnection(NatsUrl.ToOpts(url, "removal-test") with
                { RetryOnInitialConnect = false, MaxReconnectRetry = 0 });
            await link.ConnectAsync();
            var bus = new NatsRelayBackplane(link, NullLogger<NatsRelayBackplane>.Instance);
            var transfers = new MemberTransferStore(opening.Databases);
            var wire = Channel.CreateUnbounded<Guid>();
            await using var tap = await bus.SubscribeTransferAsync(original.Session.AgentConnectionId,
                (_, id, token) => id.HasValue ? wire.Writer.WriteAsync(id.Value, token).AsTask() : Task.CompletedTask, ct);
            await link.PingAsync(ct);
            await using var db = Database(reader);
            var receipts = db.Set<MemberTransferAttempt>().AsNoTracking();
            Task<MemberTransferAttempt> ReadAsync(Guid id) => receipts.SingleAsync(t => t.AttemptId == id, ct);

            async Task<Guid> PublishAsync(QueuedReceiver receiver, byte value)
            {
                var session = receiver.Session;
                var attempt = Assert.IsType<MemberTransfer>(
                    await transfers.ReserveAsync(session.AgentConnectionId, session.Id.Value, ct));
                Assert.True(await bus.PublishTransferAsync(session.AgentConnectionId,
                    Broker.Frame(session.Id, value), attempt.AttemptId, ct));
                if (receiver == original)
                    Assert.Equal(attempt.AttemptId, await wire.Reader.ReadAsync(ct));
                return attempt.AttemptId;
            }

            async Task CheckCallbackAsync(QueuedReceiver receiver, byte value)
            {
                var id = await PublishAsync(receiver, value);
                MemberTransferAttempt row;
                while ((row = await ReadAsync(id)).FinishedAt == null)
                    await Task.Delay(15, ct);
                Assert.False(row.Withheld);
                Assert.Equal(receiver.Session.Id.Value, row.SessionId);
                Assert.Contains((receiver.Handle, row.SessionId, value), probe.Calls);
                var session = cluster.Client.GetGrain<ISessionGrain>(row.SessionId);
                Assert.Equal(SessionStatus.Active, (await session.GetAsync().WaitAsync(ct)).Status);
                Assert.True(receiver.Route.IsActive);
            }

            // The worker has its own empty routing table. It can only reach
            // the original receiver through the normal distributed cleanup.
            var resolver = InvalidationFake<ISessionRouteResolver>((_, _) => Task.FromResult<SessionRouteInfo?>(null));
            await using var table = new SessionRoutingTable(bus, resolver,
                new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance),
                cluster.Client, NullLogger<SessionRoutingTable>.Instance, opening.Databases);
            var terminator = new SessionTerminator(table, store, cluster.Client, NullLogger<SessionTerminator>.Instance);
            var runner = new MemberInvalidationRunner(new(opening.Databases),
                new(opening.Databases, cluster.Client, terminator),
                scope.ServiceProvider.GetRequiredService<OrganizationPublications>())
            {
                CompletionEnabled = true, RetryDelay = TimeSpan.FromMilliseconds(10),
                CompletionTimeout = TimeSpan.FromSeconds(8)
            };

            async Task<(int Matches, bool Completed)> PassAsync()
            {
                var matches = 0;
                for (var page = 0; page < 6; page++)
                {
                    MemberInvalidationRunner.Turn? turn;
                    while ((turn = await runner.RunOnceAsync(ct)) == null)
                        await Task.Delay(15, ct);
                    Assert.Equal((accounts.Organization, opening.Pin.ActivationId), (turn.OrganizationId, turn.ActivationId));
                    Assert.True(turn.Saved);
                    matches += turn.Page.AggregatorMatches;
                    if (turn.PassEnded) return (matches, turn.Completed);
                    Assert.False(turn.Completed);
                }
                throw new InvalidOperationException("The small fixture did not finish a cleanup pass.");
            }

            async Task CheckPendingAsync()
            {
                var check = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
                Assert.Equal("confirmation", check.Reason);
                Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));
                Assert.Null(await db.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == opening.Pin.ActivationId)
                    .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
            }

            try
            {
                await CheckCallbackAsync(peer, 0x41);
                var first = await PublishAsync(original, 0x31);
                await probe.Started.Task.WaitAsync(ct);
                var second = await PublishAsync(original, 0x32);
                var claim = (await ReadAsync(first)).ClaimedAt;
                Assert.NotNull(claim);
                Assert.Null((await ReadAsync(first)).FinishedAt);
                Assert.Null((await ReadAsync(second)).ClaimedAt);
                Assert.Null((await ReadAsync(second)).FinishedAt);
                await accounts.Revoke();
                Assert.True(original.Route.IsActive);
                var pass = await PassAsync();
                Assert.True(pass.Matches > 0);
                Assert.False(pass.Completed);
                Assert.False(original.Route.IsActive);
                Assert.False(original.Route.Cleanup.IsCompleted);
                var session = cluster.Client.GetGrain<ISessionGrain>(original.Session.Id.Value);
                Assert.Equal(SessionStatus.Closed, (await session.GetAsync().WaitAsync(ct)).Status);
                await CheckPendingAsync();
                Assert.Null((await ReadAsync(first)).FinishedAt);
                Assert.Null((await ReadAsync(second)).ClaimedAt);
                await CheckCallbackAsync(peer, 0x42);

                if (interrupted) probe.Release.TrySetException(new IOException("Interrupted test callback."));
                else probe.Release.TrySetResult();
                await original.Route.Cleanup.WaitAsync(ct);
                var attempted = await ReadAsync(first);
                Assert.Equal(claim, attempted.ClaimedAt);
                Assert.Equal(interrupted, attempted.FinishedAt == null);
                Assert.False(attempted.Withheld);
                var withheld = await ReadAsync(second);
                Assert.NotNull(withheld.ClaimedAt);
                Assert.NotNull(withheld.FinishedAt);
                Assert.True(withheld.Withheld);

                // Reapprove before the next cleanup pass for the old grant.
                var approved = await accounts.Reapprove();
                var fresh = await OpenQueuedReceiverAsync(cluster, silos[1], approved, probe, ct);
                Assert.NotEqual(original.Handle, fresh.Handle);
                Assert.NotEqual(original.Session.Id, fresh.Session.Id);
                Assert.Equal(opening.Consumer, approved.Opening.Consumer);
                var retry = await PassAsync();
                Assert.Equal(!interrupted, retry.Completed);
                if (interrupted)
                {
                    await CheckPendingAsync();
                    Assert.False((await PassAsync()).Completed);
                    await CheckPendingAsync();
                }
                else
                {
                    await AssertInvalidationCompletionAsync(db, opening.Pin.ActivationId, ct);
                    Assert.Null(await runner.RunOnceAsync(ct));
                }
                Assert.Equal(fresh.Handle, Assert.Single(await registry.ListAsync().WaitAsync(ct)));
                Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
                Assert.True(await accounts.Peer.Principal.CanDeliverAsync(ct));
                Assert.True(await approved.Principal.CanDeliverAsync(ct));
                await AssertAdmissionOwnerAsync(reader, owner, ownerSession.Access!);
                await CheckCallbackAsync(peer, 0x43);
                await CheckCallbackAsync(fresh, 0x51);
                Assert.False(original.Route.IsActive);
                Assert.Equivalent(attempted, await ReadAsync(first), strict: true);
                Assert.Equivalent(withheld, await ReadAsync(second), strict: true);
                Assert.Equal(new (string, string, byte)[]
                {
                    (peer.Handle, peer.Session.Id.Value, 0x41),
                    (original.Handle, original.Session.Id.Value, 0x31),
                    (peer.Handle, peer.Session.Id.Value, 0x42),
                    (peer.Handle, peer.Session.Id.Value, 0x43),
                    (fresh.Handle, fresh.Session.Id.Value, 0x51)
                }, probe.Calls.ToArray());
            }
            finally
            {
                probe.Release.TrySetResult();
            }
        }, memberHttpCoverage: true));
}
