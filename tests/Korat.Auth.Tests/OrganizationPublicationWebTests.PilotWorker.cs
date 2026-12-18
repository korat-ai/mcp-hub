using System.Collections.Concurrent;
using System.Net;
using Korat.Cloud;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using Orleans;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    public Task PilotWorkerOnlyCompletesRemovalAfterReceiverConfirmationIsStored(int failures) =>
        Broker.WithBrokerAsync(url => WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            // Allow the normal worker's one-minute interval if a pass races the local drain.
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = deadline.Token;
            var fixture = await PreparePilotWebAsync(start, ct);
            var space = fixture.Space;
            void Configure(IConfiguration settings) => SetPilot(settings, space.OrganizationId!.Value,
                space.SpaceId, fixture.Server, fixture.Revision);

            var fault = new ReceiverRetryFault(afterUpdate: false, failAttempts: failures);
            await using var reader = await start(observer: fault, pilot: Configure);
            await using var writer = await start(pilot: Configure);
            using var employee = await SignInAsync(reader, "employee");
            using var peer = await SignInAsync(reader, "peer");
            using var owner = await SignInAsync(writer, "owner");
            using var client = CreateRenewalClient(writer);
            var old = await ApproveRegisteredRunbookAsync(reader, reader, client, owner, employee,
                fixture.Publication, clock, () => CloseRegisteredAssignmentAsync(owner, fixture.Assignment));
            var opening = old.Opening;

            // Use the real registry, receiver and NATS subscription. The synthetic source
            // declines backend admission. No external tool or publisher is involved.
            var admissions = new ConcurrentQueue<string>();
            await using var cluster = ConsumerCluster(opening, url, admissions);
            await cluster.DeployAsync().WaitAsync(ct);
            var silos = cluster.GetActiveSilos().Select(s => s.SiloAddress).ToArray();
            Assert.Equal(2, silos.Distinct().Count());
            Assert.All(silos, silo => Assert.True(IPAddress.IsLoopback(silo.Endpoint.Address)));
            var index = cluster.Client.GetGrain<ISpaceMcpConsumerSessionsGrain>(opening.Consumer.Value);
            Assert.Empty(await PlaceOn(silos[0], index.ListAsync).WaitAsync(ct));
            var handle = MintIntentHandle();
            var session = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(handle);
            var context = new SpaceMcpSessionContext(opening.Consumer, opening.Target.Server.SpaceId,
                new(opening.Pin.OwnerId));
            await PlaceOn(silos[1], () => session.InitializeMemberAsync(context, opening.Pin, "{}")).WaitAsync(ct);
            Assert.Equal(silos[0], LocationIn(cluster, index).SiloAddress);
            Assert.Equal(silos[1], LocationIn(cluster, session).SiloAddress);
            Assert.Contains(handle, admissions);
            Assert.Equal(opening.Pin, (await session.GetBindingAsync().WaitAsync(ct))?.Member);
            Assert.Equal(handle, Assert.Single(await index.ListAsync().WaitAsync(ct)));

            await using var db = Database(reader);
            var stops = db.Set<MemberReceiverStop>().AsNoTracking().Where(s => s.Handle == handle);
            var running = await stops.SingleAsync(ct);
            Assert.NotNull(running.StartedAt);
            Assert.Null(running.DrainedAt);
            var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fault.Arm(new MemberTransferTarget(handle, running.ReceiverId), _ =>
            {
                if (fault.Attempts.Count == failures) interrupted.TrySetResult();
                throw TransientReceiverFailure();
            });

            await opening.Withdraw();
            var pending = await ReadPilotRemovalAsync(owner, fixture);
            Assert.Equal("pending", pending.Summary.Status);
            Assert.Null(pending.Summary.CompletedAt);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            await writer.StopAsync(ct);
            Assert.True(writer.Lifetime.ApplicationStopped.IsCancellationRequested);

            // The replacement owns the hosted worker. No direct calls to the runner,
            // stop, confirmation or queue scheduling are made by the test.
            await using var connection = new NatsConnection(NatsUrl.ToOpts(url, "pilot-worker"));
            await using var table = Broker.NewTable(connection);
            await using var replacement = await start(cluster: cluster.Client, pilot: Configure, recoveryTable: table);
            var listener = reader.Services.GetRequiredService<PilotWebListener>();
            Assert.NotEqual(listener.Port(reader), listener.Port(replacement));
            Assert.Single(replacement.Services.GetServices<IHostedService>().OfType<MemberInvalidationService>());
            using var manager = await SignInAsync(replacement, "owner");
            await interrupted.Task.WaitAsync(ct);
            var id = opening.Pin.ActivationId;
            if (failures == 2)
            {
                // The queue can revisit history. It cannot recreate a lost local receipt.
                while (!await db.Set<MemberInvalidationObservation>()
                    .AnyAsync(o => o.ActivationId == id && o.Reason == "confirmation", ct))
                    await Task.Delay(200, ct);
                fault.AssertRetriedWithNewContext();
                Assert.Null((await stops.SingleAsync(ct)).DrainedAt);
                await AssertPilotWaitingAsync(manager, fixture, opening, pending, handle, ct);
                Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
                Assert.False(await old.Principal.CanDeliverAsync(ct));
                return;
            }
            // The routing table already bounds its independent acknowledgement wait to 3s.
            using (var check = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                check.CancelAfter(TimeSpan.FromSeconds(10));
                while (!await stops.AnyAsync(s => s.DrainedAt != null, check.Token))
                    await Task.Delay(100, check.Token);
            }
            fault.AssertRetriedWithNewContext();
            var drained = await stops.SingleAsync(ct);
            Assert.Equal(running.ReceiverId, drained.ReceiverId);
            Assert.True(drained.DrainedAt >= running.StartedAt);

            while (!await db.Set<MemberActivation>().AnyAsync(a => a.Id == id && a.InvalidationCompletedAt != null, ct))
                await Task.Delay(200, ct);
            await AssertInvalidationCompletionAsync(db, id, ct);
            Assert.Empty(await index.ListAsync().WaitAsync(ct));
            Assert.Null(await session.GetBindingAsync().WaitAsync(ct));
            var done = await ReadPilotRemovalAsync(manager, fixture);
            Assert.Equal("completed", done.Summary.Status);
            Assert.NotNull(done.Summary.CompletedAt);
            Assert.Equal(done.Summary.CompletedAt, Assert.Single(done.Items).CompletedAt);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            Assert.False(await old.Principal.CanDeliverAsync(ct));
        }, dcr: false, useHttps: true));
}
