using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableFact]
    public Task TransferPublisherStdioReplyFinishesAfterTheRemoteMemberWriterReturns()
    {
        var id = SessionId.New();
        return Broker.WithBrokerAsync(url => WithLocalProfileActivationAsync(async (db, services, clock, key, profile, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var databases = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = new MemberServicePolicy(scopes, clock);
            await using var scope = services.CreateAsyncScope();
            var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var live = Assert.IsType<MemberServiceSnapshot>(await publications.ResolveServiceAsync(key, null, ct));
            var pin = Assert.IsType<MemberServicePin>(MemberServicePolicy.Pin(live));
            var server = live.Target.Server;
            Assert.Equal("Stdio", server.Transport);
            var consumer = live.Binding.Approval.Client.Consumer;
            var handle = MintIntentHandle();
            var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
            var reservation = Assert.IsType<MemberReceiverReservation>(await policy.ReserveReceiverAsync(pin, consumer, handle, ct));
            Assert.True(await reservation.StartAsync(ct));

            var opts = NatsUrl.ToOpts(url, "transfer-publisher") with { RetryOnInitialConnect = false, MaxReconnectRetry = 0 };
            await using var publisherConnection = new NatsConnection(opts);
            await using var memberConnection = new NatsConnection(opts with { Name = "transfer-member" });
            await using var sender = Broker.NewTable(publisherConnection, new MemberTransferStore(databases));
            await using var recipient = Broker.NewTable(memberConnection, new MemberTransferStore(databases));
            var writes = new Broker.RecordingWriter();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var route = recipient.BeginMemberStreamRegistration(address, new PausedFrameWriter(writes, release.Task, ct), ct, reservation);
            try
            {
                await route.Registered.WaitAsync(ct);
                var digest = McpServerDefinition.Digest(server);
                Assert.True(await policy.ReserveBackendAsync(pin, consumer, handle, id, server.PublisherNodeId, server.Transport, digest, ct));
                var authority = new MemberSessionAuthority(scopes);
                var grain = Receiver(new EfMetadataRepository(databases, authority), id);
                var session = await grain.OpenAsync(live.Target.Grant.Id, consumer, server.Id,
                    SessionAdmission.AggregatorSentinelNodeId, server.PublisherNodeId, GatewayId.New(), server.SpaceId, address);
                Assert.True(route.TryBindBackend(id.Value));
                sender.OpenSession(id, session.ClientNodeId, session.PublisherNodeId, server.Id, server.SpaceId, address, isMemberPublisher: true);
                var until = new[] { live.DirectoryUntil, live.Binding.Path.ExpiresAt, live.Binding.ExpiresAt }.Min();
                var opened = new PublisherAttempt(session, profile, digest, until, authority, databases, grain);
                var wire = new PublisherWire();
                var epoch = await sender.RegisterStreamAsync(server.PublisherNodeId, new PublisherWriter(wire), ct, Provisioned(opened));
                var offer = await AdmitPublisherLeaseInputAsync(sender, opened, wire, epoch, 1);
                var reply = PublisherLeaseOutput(offer, 1);
                await memberConnection.PingAsync(ct);
                Assert.True(await sender.ForwardMemberOutputAsync(server.PublisherNodeId, epoch, reply, ct));
                Assert.Equal(reply.Frame, (await writes.ReadAsync(ct)).Frame);

                var pending = await db.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync(ct);
                var target = Assert.IsType<MemberTransferTarget>(reservation.TransferTarget);
                Assert.Equal((handle, target.ReceiverId, id.Value), (pending.Handle, pending.ReceiverId, pending.SessionId));
                Assert.NotNull(pending.ClaimedAt);
                Assert.Null(pending.FinishedAt);

                release.TrySetResult();
                Assert.False(await sender.ForwardMemberOutputAsync(server.PublisherNodeId, epoch, reply.Clone(), ct));
                var end = new GatewayToNodeMessage { CloseSession = new CloseSession { SessionId = id.Value, Reason = "fixture_end" } };
                Assert.True(await sender.SendToConnectionAsync(address, end, ct));
                Assert.Equal(end, await writes.ReadAsync(ct));
                var finished = await db.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync(ct);
                Assert.Equal(pending.AttemptId, finished.AttemptId);
                Assert.NotNull(finished.FinishedAt);
                Assert.False(finished.Withheld);
                await opened.CloseAsync();
            }
            finally
            {
                release.TrySetResult();
                route.Close();
                await route.Cleanup.WaitAsync(ct);
            }
        }, id));
    }
}
