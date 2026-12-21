using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [Fact]
    public async Task MonitorOnlyShowsCompletedAttemptsForTheSameInstallationOrganizationAndConnector()
    {
        var clock = new Clock(InitialTime);
        var agreement = Agreement;
        var reads = 0;
        var policy = new HostedDirectoryAutomationPolicy(_ => { reads++; return agreement; }, clock);
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        var directory = OrganizationDirectory.Create(Configuration(_sourceA), _ownerA);
        var monitor = new DirectoryAutomationMonitor(_installation, [job]);
        SharingDirectoryStatus? Read() => SharingDirectoryStatus.Read(directory, clock.GetUtcNow(), monitor);

        Assert.Throws<ArgumentException>(() => new DirectoryAutomationMonitor(Guid.Empty, []));
        Assert.Throws<ArgumentException>(() => new DirectoryAutomationMonitor(Guid.NewGuid(), [job]));
        Assert.Throws<ArgumentException>(() => new DirectoryAutomationMonitor(_installation, [job, job]));
        Assert.Null(Read());
        Assert.Equal(0, reads);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        var completed = reads;
        Assert.Null(Read()!.Snapshot);
        Assert.Equal(new SharingDirectoryAttempt(InitialTime, "noChanges"), Read()!.LastAttempt);
        Assert.Null(monitor.LastAttempt(_sourceA with { Connector = _sourceB.Connector }));
        Assert.Null(monitor.LastAttempt(_sourceA with { Organization = _sourceB.Organization }));
        var replacement = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        Assert.Null(new DirectoryAutomationMonitor(_installation, [replacement]).LastAttempt(_sourceA));
        Assert.Equal(completed, reads);
        Assert.Equal(1, source.Reads);

        clock.Advance(TimeSpan.FromMinutes(1));
        agreement = agreement with { Revoked = true };
        using var stop = new CancellationTokenSource();
        var running = job.RunAsync(TimeSpan.FromDays(1), result =>
        {
            Assert.Equal(DirectoryAutomationOutcome.Revoked, result.Outcome);
            Assert.Equal(new SharingDirectoryAttempt(clock.GetUtcNow(), "revoked"), Read()!.LastAttempt);
            stop.Cancel();
        }, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunOnceAsync(stop.Token));
        Assert.Equal("revoked", Read()!.LastAttempt!.Outcome);
        Assert.Equal(1, source.Reads);
    }

    [Fact]
    public void SnapshotStatusTracksMemberFreshnessAtTheExclusiveDeadlineAndClockRollback()
    {
        var observed = InitialTime.ToOffset(TimeSpan.FromHours(4));
        var person = new DirectoryPerson(EmployeeId, _employee, null, [], true);
        var update = new ReconcileDirectory(_sourceA, 1, observed, [], [], [new(_sourceA, 1, 1, 1, [person])]);
        foreach (var lifetime in new[] { TimeSpan.FromHours(1), TimeSpan.MaxValue })
        {
            var config = Configuration(_sourceA) with { MaximumAge = lifetime };
            var directory = OrganizationDirectory.Create(config, _ownerA).Apply(update, InitialTime);
            var session = directory.SignIn(_employee, InitialTime)!;
            var until = lifetime == TimeSpan.MaxValue ? DateTimeOffset.MaxValue : InitialTime + lifetime;
            Assert.Equal(until, directory.CurrentUntil(session, InitialTime));

            foreach (var instant in new[] { InitialTime.AddTicks(-1), InitialTime, until.AddTicks(-1), until })
            {
                var view = SharingDirectoryStatus.Read(directory, instant, null)!;
                var isCurrent = directory.Resolve(session, instant) is not null;
                Assert.Null(view.LastAttempt);
                Assert.Equal(instant, view.CheckedAt);
                Assert.Equal(InitialTime, view.Snapshot!.ObservedAt);
                Assert.Equal(TimeSpan.Zero, view.Snapshot.ObservedAt.Offset);
                Assert.Equal(until, view.Snapshot.ValidUntil);
                Assert.Equal(instant < InitialTime ? "unconfirmed" : isCurrent ? "current" : "stale", view.Snapshot.State);
                if (lifetime != TimeSpan.MaxValue && instant == until) Assert.False(isCurrent);
            }
        }
    }

    [Fact]
    public async Task FailedObservationClockCannotMaskAJobResultOrLeaveThePreviousSuccessVisible()
    {
        var clock = new ObservationClock();
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        var monitor = new DirectoryAutomationMonitor(_installation, [job]);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        Assert.NotNull(monitor.LastAttempt(_sourceA));
        clock.Failed = true;
        Assert.Equal(DirectoryAutomationOutcome.Unavailable, (await job.RunOnceAsync()).Outcome);
        Assert.Null(monitor.LastAttempt(_sourceA));
    }

    private sealed class ObservationClock : TimeProvider
    {
        public bool Failed { get; set; }
        public override DateTimeOffset GetUtcNow() => Failed ? throw new InvalidOperationException() : InitialTime;
    }
}
