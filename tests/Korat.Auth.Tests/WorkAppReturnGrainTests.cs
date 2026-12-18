using Korat.GrainInterfaces;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Korat.Auth.Tests;

public sealed class WorkAppReturnGrainTests(WorkAppReturnGrainTests.ClusterFixture fixture)
    : IClassFixture<WorkAppReturnGrainTests.ClusterFixture>
{
    [Fact]
    public async Task ConcurrentRememberAndTakeUseTheSlotOnlyOnce()
    {
        var grain = NewGrain();
        Assert.Null(await grain.TakeAsync());
        var expiresAt = fixture.Clock.GetUtcNow().AddMinutes(5);
        var candidates = new[] { "synthetic-first", "synthetic-second" };
        var writes = await Task.WhenAll(candidates.Select(value => grain.RememberAsync(value, expiresAt)));
        Assert.Single(writes, accepted => accepted);
        var expected = candidates[Array.IndexOf(writes, true)];

        var reads = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => grain.TakeAsync()));
        Assert.Equal(expected, Assert.Single(reads.OfType<string>()));
        Assert.False(await grain.RememberAsync("synthetic-retry", expiresAt));
        Assert.Null(await grain.TakeAsync());
    }

    [Fact]
    public async Task ForgetClearsTheSlotAndRejectsDelayedRemember()
    {
        var grain = NewGrain();
        var expiresAt = fixture.Clock.GetUtcNow().AddMinutes(5);
        Assert.True(await grain.RememberAsync("synthetic-cancelled", expiresAt));
        await grain.ForgetAsync();
        Assert.Null(await grain.TakeAsync());
        Assert.False(await grain.RememberAsync("synthetic-retry", expiresAt));

        var cancelledBeforeRemember = NewGrain();
        await cancelledBeforeRemember.ForgetAsync();
        Assert.False(await cancelledBeforeRemember.RememberAsync("synthetic-late", expiresAt));
        Assert.Null(await cancelledBeforeRemember.TakeAsync());
    }

    [Fact]
    public async Task ExpiryUsesAbsoluteDeadlineAndCapsLifetimeWhenSiloClockLags()
    {
        var grain = NewGrain();
        var now = fixture.Clock.GetUtcNow();
        Assert.False(await grain.RememberAsync("synthetic-expired", now));
        var slower = NewGrain();
        Assert.True(await slower.RememberAsync("synthetic-offset", now.AddMinutes(10).AddSeconds(2)));
        Assert.True(await grain.RememberAsync("synthetic-expiring", now.AddMinutes(10)));

        // Advance the application clock without waiting for the grain's wall-clock timer.
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(await grain.TakeAsync());
        Assert.Null(await slower.TakeAsync());
        Assert.False(await grain.RememberAsync("synthetic-retry", now.AddMinutes(10)));
    }

    [Fact]
    public async Task UnreadSlotIsRemovedByItsTimer()
    {
        var grain = NewGrain();
        var expiry = fixture.Clock.GetUtcNow().AddSeconds(2);
        Assert.True(await grain.RememberAsync("synthetic-unread", expiry));
        Assert.True(fixture.Cluster.TryGetGrainContext(grain.GetGrainId(), out _));

        await fixture.Cluster.WaitForDeactivationAsync(grain.GetGrainId())
            .WaitAsync(TimeSpan.FromSeconds(20));

        // The manual application clock did not move, so only the lifetime timer removed the value.
        Assert.True(fixture.Clock.GetUtcNow() < expiry);
        Assert.Null(await grain.TakeAsync());
    }

    [Fact]
    public async Task ActivationLossOnAnotherSiloReturnsNull()
    {
        var grain = NewGrain();
        var silos = fixture.Cluster.GetActiveSilos().Select(silo => silo.SiloAddress).ToArray();
        Assert.Equal(2, silos.Distinct().Count());
        var expiresAt = fixture.Clock.GetUtcNow().AddMinutes(5);
        Assert.True(await grain.RememberAsync("synthetic-lost", expiresAt));
        Assert.True(fixture.Cluster.TryGetGrainContext(grain.GetGrainId(), out var before));
        var target = silos.Single(silo => silo != before.Address.SiloAddress);

        await fixture.Cluster.MigrateAsync(grain.GetGrainId(), target).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(await grain.TakeAsync());
        Assert.True(fixture.Cluster.TryGetGrainContext(grain.GetGrainId(), out var after));
        Assert.Equal(target, after.Address.SiloAddress);
        Assert.NotEqual(before.Address.ActivationId, after.Address.ActivationId);
    }

    private IWorkAppReturnGrain NewGrain() =>
        fixture.Cluster.Client.GetGrain<IWorkAppReturnGrain>(Guid.NewGuid());

    public sealed class ClusterFixture : IAsyncLifetime
    {
        public ManualClock Clock { get; } = new();
        public InProcessTestCluster Cluster { get; }

        public ClusterFixture()
        {
            var builder = new InProcessTestClusterBuilder(2);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
                services.AddSingleton<TimeProvider>(Clock)));
            Cluster = builder.Build();
        }

        public Task InitializeAsync() => Cluster.DeployAsync();

        public async Task DisposeAsync() => await Cluster.DisposeAsync();
    }

    public sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.Ticks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
