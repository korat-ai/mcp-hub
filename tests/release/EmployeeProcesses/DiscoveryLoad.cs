using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Only compiled by the disposable employee process runner. The normal
    // recorder also runs the same checks with a shorter measurement window.
    [Fact]
    public Task EmployeeDiscoveryMeasurement() => MeasureDiscoveryAsync(64);

    private static async Task MeasureDiscoveryAsync(int rounds)
    {
        RequireProcessFixture();
        await CheckReservationOrderAsync();
        Signal("reservation-order", "both-confirmed");
        var off = await MeasureDiscoveryModeAsync(rounds, false);
        var on = await MeasureDiscoveryModeAsync(rounds, true);
        Signal("discovery.json", JsonSerializer.Serialize(new { rounds, off, on }));
    }

    private sealed class DiscoverySamples
    {
        private readonly List<long> _times = [];
        private int _observed, _skipped;

        internal void Record(TimeSpan elapsed, bool saved, bool capture)
        {
            _times.Add((long)Math.Ceiling(elapsed.TotalMicroseconds));
            if (saved) _observed++;
            else if (capture) _skipped++;
        }

        internal object Summarize()
        {
            _times.Sort();
            long Rank(int percentile) => _times[(_times.Count * percentile + 99) / 100 - 1];
            return new
            {
                listed = _times.Count, observed = _observed, skipped = _skipped,
                p50_us = Rank(50), p95_us = Rank(95), max_us = _times[^1]
            };
        }
    }

    private static async Task<object> MeasureDiscoveryModeAsync(int rounds, bool capture)
    {
        object? result = null;
        await WithWriterPairAsync(sameGrant: false, capacity: true, async pair =>
        {
            var db = pair.Database;
            var services = pair.Setup.Services;
            var policy = Assert.IsType<MemberServicePolicy>(services.GetRequiredService<IMemberServicePolicy>());
            var observer = services.GetService<MemberToolObserver>();
            var streams = services.GetService<MemberToolStreams>();
            Assert.Same(observer, policy.ToolObserver);
            Assert.Equal(capture, observer is not null);
            Assert.Equal(capture, streams is not null);
            await BindMaintenanceInstallationAsync(db, services, pair.Organization);
            var factory = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var audit = new AuditVerifier(factory);
            var before = await audit.VerifyAsync();
            Assert.True(before.Ok && before.CheckedCount > 0);
            var held = new DiscoverySamples();
            var busy = new DiscoverySamples();
            var quiet = new DiscoverySamples();
            var quietCheck = new DiscoverySamples();
            var recovery = new DiscoverySamples();
            var holder = pair.Local.NewScope();
            var colleague = pair.Remote.NewScope();
            var neighbor = pair.Neighbor.NewScope();

            if (streams is not null)
                foreach (var endpoint in new[] { pair.Local, pair.Remote, pair.Neighbor })
                    Assert.True(await streams.OpenAsync(new(endpoint.SessionId), new(endpoint.ConnectionId),
                        Guid.NewGuid(), default));
            var access = await CaptureBudgetOwnerIndependentStateAsync(db);

            async Task<(TimeSpan Elapsed, bool Entered)> List(WriterEndpoint endpoint, MemberToolScope scope,
                bool? expect, Func<CancellationToken, Task>? between = null, Action? started = null)
            {
                var entered = false;
                TimeSpan? duration = null;
                await ReadCapacityCatalogAsync(services, scope, endpoint.ConnectionId, expect,
                    between, () => entered = true, captureEnabled: capture, elapsed: time => duration = time,
                    listingStarted: started);
                Assert.True(duration.HasValue);
                return (duration.Value, entered);
            }

            async Task Confirm(WriterEndpoint endpoint, MemberToolScope scope, DiscoverySamples? samples,
                Func<CancellationToken, Task>? between = null, Func<Task>? compete = null, Action? started = null)
            {
                var prior = await db.Set<MemberToolObservation>().AsNoTracking()
                    .SingleOrDefaultAsync(o => o.ActivationId == scope.Pin.ActivationId);
                var read = List(endpoint, scope, compete is not null && capture ? null : capture, between, started);
                // Keep all the evidence checks outside the contested window.
                if (compete is not null) await Task.WhenAll(read, compete());
                var (elapsed, entered) = await read;
                if (observer is null)
                {
                    Assert.Null(prior);
                    samples?.Record(elapsed, false, false);
                    return;
                }
                var stored = await ReadToolObservationCompletionAsync(db, scope);
                Assert.Equal((scope.Pin.GrantId, scope.SessionId, scope.ObserverId),
                    (stored.GrantId, stored.SessionId, stored.ObserverId));
                if (compete is not null && !scope.Confirms(stored.Revision))
                {
                    // Concurrent writers can miss optional storage. No result
                    // from the prior attempt may be reported as current.
                    Assert.NotNull(prior);
                    AssertToolObservationReviewAgeSlots(prior, stored);
                    Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(scope, default)).Status);
                    samples!.Record(elapsed, false, true);
                    return;
                }
                Assert.True(entered && scope.Confirms(stored.Revision));
                Assert.Equal("current", stored.Status);
                Assert.NotEqual(prior?.Revision, stored.Revision);
                Assert.NotNull(stored.SnapshotId);
                var fresh = await observer.ReadAsync(scope, default);
                Assert.Equal(MemberToolStatus.Current, fresh.Status);
                Assert.Equal(stored.Revision, fresh.Revision);
                Assert.Equal(stored.SnapshotId, fresh.SnapshotId);
                Assert.NotNull(fresh.Snapshot);
                Assert.Equal(new[] { "read_guide", "read_history" }, fresh.Snapshot.Names.Order());
                await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, stored.Revision, "saved");
                samples?.Record(elapsed, true, true);
            }

            // Warm each distinct authorization and populate both organizations
            // before timing any listing. No measured sample includes setup.
            foreach (var (endpoint, scope) in new[]
                { (pair.Local, holder), (pair.Remote, colleague), (pair.Neighbor, neighbor) })
                await Confirm(endpoint, scope, null);

            object? busyStore = null, quietStore = null;
            for (var round = 0; round < rounds; round++)
            {
                var original = capture ? await ReadToolObservationCompletionAsync(db, colleague) : null;
                var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var quietStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Compete(bool overlap)
                {
                    for (var i = 0; i < (overlap ? 7 : 1); i++)
                    {
                        var (elapsed, _) = overlap && i == 0
                            ? await List(pair.Remote, colleague, false,
                                ct => quietStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct), busyStarted.SetResult)
                            : await List(pair.Remote, colleague, false);
                        busy.Record(elapsed, false, capture);
                    }
                }

                // The holder cannot finish page two until both other employees
                // finish. No sleep or latency threshold establishes progress.
                await Confirm(pair.Local, holder, held, between: async _ =>
                {
                    var slot = await ReadCapacityStreamSlotAsync(db, pair.Organization);
                    Assert.Equal(capture ? holder.Pin.ActivationId : (Guid?)null, slot.ActivationId);
                    if (capture)
                    {
                        var pending = await ReadToolObservationCompletionAsync(db, holder);
                        Assert.Equal("pending", pending.Status);
                        Assert.Equal(slot.AttemptId, pending.Revision);
                    }
                    // Neither first listing can fetch page two before its
                    // counterpart has begun. Their SQL statements may serialize.
                    await Confirm(pair.Neighbor, neighbor, quiet,
                        ct => busyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct),
                        () => Compete(true), quietStarted.SetResult);
                    // Always schedule these two independent listings, even
                    // after success. They have no competing writer in flight.
                    await Compete(false);
                    await Confirm(pair.Neighbor, neighbor, quietCheck);
                    if (observer is not null)
                    {
                        var head = await db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync();
                        Assert.Equal((colleague.Pin.ActivationId, colleague.Pin.GrantId),
                            (head.ActivationId, head.GrantId));
                        var stale = await ReadToolObservationCompletionAsync(db, colleague);
                        Assert.Equal(original!.Revision, stale.Revision);
                        AssertToolObservationReviewAgeSlots(original, stale);
                        Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(colleague, default)).Status);
                    }
                    Assert.Equal(slot, await ReadCapacityStreamSlotAsync(db, pair.Organization));
                    Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.OtherOrganization));
                    if (round == rounds - 1)
                    {
                        busyStore = await DiscoveryInventoryAsync(db, pair.Organization, 2, capture, occupied: true);
                        quietStore = await DiscoveryInventoryAsync(db, pair.OtherOrganization, 1, capture, occupied: false);
                    }
                });
                Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.Organization));
                await Confirm(pair.Remote, colleague, recovery);
                Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
                Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.Organization));
            }
            Assert.NotNull(busyStore);
            Assert.NotNull(quietStore);
            await DiscoveryInventoryAsync(db, pair.Organization, 2, capture, occupied: false);
            Assert.Equal(before, await audit.VerifyAsync());
            Assert.Equal(access, await CaptureBudgetOwnerIndependentStateAsync(db));
            result = new
            {
                held = held.Summarize(), busy = busy.Summarize(), quiet = quiet.Summarize(),
                quiet_check = quietCheck.Summarize(), recovery = recovery.Summarize(),
                busy_store = busyStore, quiet_store = quietStore
            };
        }, capture);
        Assert.NotNull(result);
        return result;
    }
}
