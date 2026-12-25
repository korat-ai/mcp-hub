using Korat.Cloud.Web.Spaces;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public async Task EmployeeMaintenanceGateAllowsConcurrentObserversAndSkipsTheirActivation()
    {
        var installation = Guid.NewGuid();
        var gate = new MemberToolMaintenanceGate(installation);
        Assert.Equal(installation, gate.InstallationId);
        Assert.Throws<ArgumentException>(() => new MemberToolMaintenanceGate(Guid.Empty));
        var activation = Guid.NewGuid();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = await gate.ObserveAsync(activation, limit.Token);
        using var second = await gate.ObserveAsync(activation, limit.Token);
        Assert.Equal(1, gate.TrackedActivationCount);
        Assert.Null(gate.TryMaintain(activation));

        var otherActivation = Guid.NewGuid();
        using (var other = gate.TryMaintain(otherActivation))
        {
            Assert.NotNull(other);
            Assert.Null(gate.TryMaintain(otherActivation));
        }

        first.Dispose();
        first.Dispose();
        Assert.Null(gate.TryMaintain(activation));
        second.Dispose();
        Assert.Equal(0, gate.TrackedActivationCount);
        using var maintenance = gate.TryMaintain(activation);
        Assert.NotNull(maintenance);
        // Releasing stale leases cannot affect the new owner.
        first.Dispose();
        second.Dispose();
        Assert.Null(gate.TryMaintain(activation));
        maintenance.Dispose();
        Assert.Equal(0, gate.TrackedActivationCount);
    }

    [Fact]
    public async Task EmployeeMaintenanceGateObservationsWaitOnlyForTheirOwnMaintenance()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var activation = Guid.NewGuid();
        using var maintenance = gate.TryMaintain(activation);
        Assert.NotNull(maintenance);
        Assert.Null(gate.TryMaintain(activation));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = gate.ObserveAsync(activation, limit.Token).AsTask();
        var second = gate.ObserveAsync(activation, limit.Token).AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        using (await gate.ObserveAsync(Guid.NewGuid(), limit.Token))
            Assert.Equal(2, gate.TrackedActivationCount);

        maintenance.Dispose();
        using (await first.WaitAsync(limit.Token))
        using (await second.WaitAsync(limit.Token))
        {
            maintenance.Dispose();
            Assert.Null(gate.TryMaintain(activation));
        }
        Assert.Equal(0, gate.TrackedActivationCount);
    }

    [Fact]
    public async Task EmployeeMaintenanceGateCancellationLeavesNoObservationOrMaintenanceLease()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var activation = Guid.NewGuid();
        using var cancelled = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var maintenance = gate.TryMaintain(activation);
        Assert.NotNull(maintenance);
        var waiting = gate.ObserveAsync(activation, cancelled.Token).AsTask();
        var other = gate.ObserveAsync(activation, limit.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(other.IsCompleted);
        Assert.Null(gate.TryMaintain(activation));
        Assert.Equal(1, gate.TrackedActivationCount);

        maintenance.Dispose();
        using (await other.WaitAsync(limit.Token))
            Assert.Null(gate.TryMaintain(activation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => gate.ObserveAsync(activation, cancelled.Token).AsTask());
        Assert.Equal(0, gate.TrackedActivationCount);
        using var next = gate.TryMaintain(activation);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task EmployeeMaintenanceGateCancellationRacingMaintenanceReleaseHasNoLeakedLease()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 128; i++)
        {
            var activation = Guid.NewGuid();
            using var maintenance = gate.TryMaintain(activation);
            Assert.NotNull(maintenance);
            using var cancelled = new CancellationTokenSource();
            var pending = gate.ObserveAsync(activation, cancelled.Token).AsTask();
            await Task.WhenAll(Task.Run(cancelled.Cancel), Task.Run(maintenance.Dispose)).WaitAsync(limit.Token);
            // If observation was admitted before cancellation, its caller owns
            // a lease. Otherwise cancellation must leave the activation free.
            try { using var observation = await pending.WaitAsync(limit.Token); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancelled.Token) { }
            Assert.Equal(0, gate.TrackedActivationCount);
            using var next = gate.TryMaintain(activation);
            Assert.NotNull(next);
        }
    }

    [Fact]
    public async Task EmployeeMaintenanceGateRepeatedConcurrentDisposeReleasesExactlyOnce()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var activation = Guid.NewGuid();
        using var first = await gate.ObserveAsync(activation, CancellationToken.None);
        using var second = await gate.ObserveAsync(activation, CancellationToken.None);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(first.Dispose)))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(gate.TryMaintain(activation));
        second.Dispose();
        using var maintenance = gate.TryMaintain(activation);
        Assert.NotNull(maintenance);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(maintenance.Dispose)))
            .WaitAsync(TimeSpan.FromSeconds(5));
        using var successor = gate.TryMaintain(activation);
        Assert.NotNull(successor);
        maintenance.Dispose();
        Assert.Null(gate.TryMaintain(activation));
    }

    [Fact]
    public async Task EmployeeMaintenanceGateReleasesAfterAnException()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var activation = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var observation = await gate.ObserveAsync(activation, CancellationToken.None);
            throw new InvalidOperationException();
        });
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var maintenance = gate.TryMaintain(activation);
            Assert.NotNull(maintenance);
            throw new InvalidOperationException();
        }));
        Assert.Equal(0, gate.TrackedActivationCount);
        using var next = gate.TryMaintain(activation);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task EmployeeMaintenanceGateDoesNotRetainCompletedActivations()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var active = Guid.NewGuid();
        using var observation = await gate.ObserveAsync(active, CancellationToken.None);
        for (var i = 0; i < 2048; i++)
        {
            var activation = Guid.NewGuid();
            using (await gate.ObserveAsync(activation, CancellationToken.None))
                Assert.Equal(2, gate.TrackedActivationCount);
            using (var maintenance = gate.TryMaintain(activation))
                Assert.NotNull(maintenance);
            Assert.Equal(1, gate.TrackedActivationCount);
        }
        observation.Dispose();
        Assert.Equal(0, gate.TrackedActivationCount);
    }

    [Fact]
    public async Task EmployeeMaintenanceGateNeverOverlapsMaintenanceWithObservation()
    {
        var gate = new MemberToolMaintenanceGate(Guid.NewGuid());
        var activation = Guid.NewGuid();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var observers = 0;
        var operators = 0;

        async Task Observe()
        {
            await start.Task;
            for (var i = 0; i < 128; i++)
            {
                using var observation = await gate.ObserveAsync(activation, limit.Token);
                Interlocked.Increment(ref observers);
                try
                {
                    Assert.Equal(0, Volatile.Read(ref operators));
                    await Task.Yield();
                    Assert.Equal(0, Volatile.Read(ref operators));
                }
                finally { Interlocked.Decrement(ref observers); }
            }
        }

        async Task Maintain()
        {
            await start.Task;
            for (var i = 0; i < 128; i++)
            {
                limit.Token.ThrowIfCancellationRequested();
                using (var maintenance = gate.TryMaintain(activation))
                {
                    if (maintenance is not null)
                    {
                        var active = Interlocked.Increment(ref operators);
                        try
                        {
                            Assert.Equal(1, active);
                            Assert.Equal(0, Volatile.Read(ref observers));
                            await Task.Yield();
                            Assert.Equal(0, Volatile.Read(ref observers));
                        }
                        finally { Interlocked.Decrement(ref operators); }
                    }
                }
                await Task.Yield();
            }
        }

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(Observe)).Concat(
            Enumerable.Range(0, 4).Select(_ => Task.Run(Maintain))).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(limit.Token);
        Assert.Equal(0, gate.TrackedActivationCount);
        // Maintenance is opportunistic and might lose every contended attempt.
        using var next = gate.TryMaintain(activation);
        Assert.NotNull(next);
    }
}
