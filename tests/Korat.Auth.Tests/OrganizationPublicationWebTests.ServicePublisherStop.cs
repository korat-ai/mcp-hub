using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServicePublisherStopOnlyOriginalStreamCanConfirmAfterReapprovalAndRouteLoss()
    {
        var id = SessionId.New();
        var nextId = SessionId.New();
        return WithLocalProfileApprovalsAsync(async (db, services, clock, key, profile, withdraw, reapprove) =>
        {
            var old = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            await using var routes = PublisherRoutes(old);
            var node = old.Session.PublisherNodeId;
            var original = Provisioned(old);
            var wire = new PublisherWire();
            var epoch = await routes.RegisterStreamAsync(node, new PublisherWriter(wire), default, original);
            var first = await AdmitPublisherLeaseInputAsync(routes, old, wire, epoch, 1);
            var later = await AdmitPublisherLeaseInputAsync(routes, old, wire, epoch, 2);
            var durable = db.Set<MemberPublisherStop>().AsNoTracking();
            var pending = await durable.SingleAsync();
            Assert.Equal((id.Value, epoch, Guid.ParseExact(first.OfferId, "N"), key.ActivationId),
                (pending.SessionId, pending.Epoch, pending.LeaseId, pending.ActivationId));
            Assert.Null(pending.ConfirmedAt);

            await withdraw();
            await old.ReceiverGrain.CloseAsync(SessionCloseReason.Revoked);
            routes.CancelPublisherOffer(node, id.Value, epoch);
            Assert.True(await routes.UnregisterStreamAsync(node, epoch));
            Assert.Null(await old.CheckAsync());

            var fresh = await OpenPublisherAttemptAsync(services, clock, await reapprove(), profile, nextId);
            await using var replacement = PublisherRoutes(fresh);
            var next = new PublisherWire();
            var nextEpoch = await replacement.RegisterStreamAsync(node, new PublisherWriter(next), default, Provisioned(fresh));
            var nextFirst = await AdmitPublisherLeaseInputAsync(replacement, fresh, next, nextEpoch, 1);
            Assert.NotEqual(epoch, nextEpoch);

            async Task Report(Guid stream, NodeId sender, SpaceId space, string session, string lease)
            {
                // No route or active lease is used when a delayed stop arrives.
                await using var inbox = new MemberPublisherInbox(routes, sender, stream, original with { Space = space },
                    (_, _) => throw new InvalidOperationException(), NullLogger<MemberPublisherInbox>.Instance, default);
                var stopped = new NodeToGatewayMessage
                    { MemberPublisherStopped = new() { SessionId = session, LeaseId = lease } };
                Assert.True(inbox.TryHandle(NodeToGatewayMessage.Parser.ParseFrom(stopped.ToByteArray())));
                await inbox.DrainAsync();
            }

            await Report(nextEpoch, node, original.Space, id.Value, first.OfferId);
            await Report(epoch, NodeId.New(), original.Space, id.Value, first.OfferId);
            await Report(epoch, node, SpaceId.New(), id.Value, first.OfferId);
            await Report(epoch, node, original.Space, id.Value, later.OfferId);
            await Report(epoch, node, original.Space, id.Value, nextFirst.OfferId);
            await Report(epoch, node, original.Space, nextId.Value, first.OfferId);
            Assert.Equal(2, await durable.CountAsync(x => x.ConfirmedAt == null));

            await Report(epoch, node, original.Space, id.Value, first.OfferId);
            var confirmed = await durable.SingleAsync(x => x.SessionId == id.Value);
            Assert.NotNull(confirmed.ConfirmedAt);
            await Report(epoch, node, original.Space, id.Value, first.OfferId);
            await using var observer = await old.Databases.CreateDbContextAsync();
            var afterRestart = await observer.Set<MemberPublisherStop>().AsNoTracking().ToDictionaryAsync(x => x.SessionId);
            Assert.Equal(confirmed.ConfirmedAt, afterRestart[id.Value].ConfirmedAt);
            Assert.Null(afterRestart[nextId.Value].ConfirmedAt);
            Assert.True(Assert.IsType<Func<bool>>(await fresh.CheckAsync())());
            Assert.Null((await observer.Set<MemberActivation>().SingleAsync(a => a.Id == key.ActivationId)).InvalidationCompletedAt);
            Assert.True(await observer.Set<MemberInvalidationProgress>().AnyAsync(i => i.ActivationId == key.ActivationId));
            await fresh.CloseAsync();
        }, id, nextId);
    }

    [Fact]
    public Task ServicePublisherStopRecoveryCountsTheOriginalReceiptAfterRestartWithoutCompletingTheQueue()
    {
        var id = SessionId.New();
        return WithLocalProfileActivationAsync(async (db, services, clock, key, profile, withdraw) =>
        {
            var opened = await OpenPublisherAttemptAsync(services, clock, key, profile, id);
            var publisher = opened.Session.PublisherNodeId;
            await using var routes = PublisherRoutes(opened);
            var wire = new PublisherWire();
            var registration = Provisioned(opened);
            var epoch = await routes.RegisterStreamAsync(publisher, new PublisherWriter(wire), default, registration);
            var first = await AdmitPublisherLeaseInputAsync(routes, opened, wire, epoch, 1);
            await withdraw();
            await opened.CloseAsync();
            var obligation = await db.Set<MemberPublisherStop>().AsNoTracking().SingleAsync();
            Assert.Null(obligation.ConfirmedAt);

            async Task Restart(string observation)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = deadline.Token;
                var timer = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
                var closes = new List<string>();
                ISpaceMcpAggregatorGrain Lookup(string handle) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                {
                    if (method.Name != nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync))
                        throw new NotSupportedException(method.Name);
                    closes.Add(handle);
                    return Task.FromResult(true);
                });

                using var measurements = new RecoveryMeasurements(name: "korat.member.recovery.publisher.stops");
                using var turns = new RecoveryMeasurements();
                using var worker = RecoveryWorkerHost(opened.Databases, timer, _ => RecoveryRegistry(), Lookup,
                    (_, _) => throw new InvalidOperationException("The session is already closed."));
                await MakeInvalidationDueAsync(opened.Databases, key.ActivationId);
                await worker.StartAsync(ct);
                try
                {
                    await AdvanceRecoveryAsync(timer, RecoveryPoll, RecoveryContinue, ct);
                    await AdvanceRecoveryAsync(timer, RecoveryContinue, RecoveryContinue, ct);
                    await AdvanceRecoveryAsync(timer, RecoveryContinue, RecoveryContinue, ct);
                    Assert.Equal(obligation.Handle, Assert.Single(closes));
                    measurements.AssertOutcomes(observation);
                    // Another delivery boundary is still outstanding.
                    turns.AssertOutcomes("checkpointed", "checkpointed", "uncertain");
                    await using var check = await opened.Databases.CreateDbContextAsync(ct);
                    Assert.True(await check.Set<MemberInvalidationProgress>().AnyAsync(i => i.ActivationId == key.ActivationId, ct));
                    Assert.Null((await check.Set<MemberActivation>().SingleAsync(a => a.Id == key.ActivationId, ct)).InvalidationCompletedAt);
                }
                finally { await worker.StopAsync(ct); }
            }

            await Restart("pending");
            Assert.True(await registration.Stops.ConfirmPublisherStopAsync(id, registration.Space, publisher,
                epoch, Guid.ParseExact(first.OfferId, "N")));
            await Restart("confirmed");
        }, id);
    }
}
