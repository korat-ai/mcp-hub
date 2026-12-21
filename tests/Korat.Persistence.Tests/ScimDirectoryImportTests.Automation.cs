using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    private readonly Guid _installation = Guid.NewGuid();

    private sealed class Policy(Func<DirectoryAutomationTarget, DirectoryAutomationDecision> evaluate)
        : IDirectoryAutomationPolicy
    {
        public DirectoryAutomationDecision Evaluate(DirectoryAutomationTarget target) => evaluate(target);
    }

    private sealed class Source(Func<DirectorySource, CancellationToken, Task<ApprovedDirectoryExport?>> read)
        : IApprovedDirectoryExportSource
    {
        public int Reads { get; private set; }
        public Task<ApprovedDirectoryExport?> ReadAsync(DirectorySource source, CancellationToken ct)
        {
            Reads++;
            return read(source, ct);
        }
    }

    private HostedDirectoryAgreement Agreement => new(new(_sourceA, _installation),
        InitialTime.AddHours(-1), InitialTime.AddDays(2), InitialTime, InitialTime.AddHours(1), true, false);

    [Fact]
    public async Task ActiveScheduleRejectsOneOffRunsEvenBetweenTicksAndReleasesAfterStopping()
    {
        var clock = new Clock(InitialTime);
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        using var stop = new CancellationTokenSource();
        var first = new TaskCompletionSource<DirectoryAutomationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = job.RunAsync(TimeSpan.FromDays(1), result => first.TrySetResult(result), stop.Token);
        try
        {
            Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await first.Task.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            Assert.Equal(DirectoryAutomationOutcome.Busy, (await job.RunOnceAsync()).Outcome);
            Assert.Equal(new DirectoryAttempt(InitialTime, DirectoryAutomationOutcome.NoChanges), job.LastAttempt);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                job.RunAsync(TimeSpan.FromDays(1), _ => { }, stop.Token));
            Assert.Equal(1, source.Reads);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(2, source.Reads);
    }

    [Fact]
    public async Task HostedAgreementMustCoverTheBoundInstallationSourceFeatureAndInstant()
    {
        var clock = new Clock(InitialTime);
        var valid = Agreement;
        HostedDirectoryAgreement? active = null;
        var policy = new HostedDirectoryAutomationPolicy(_ => active, clock);
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        var cases = new (HostedDirectoryAgreement? Agreement, DirectoryAutomationOutcome Outcome)[]
        {
            (null, DirectoryAutomationOutcome.Unavailable),
            (valid with { Revoked = true }, DirectoryAutomationOutcome.Revoked),
            (valid with { Included = false }, DirectoryAutomationOutcome.NotIncluded),
            (valid with { ConfirmedAt = default }, DirectoryAutomationOutcome.Unavailable),
            (valid with { StartsAt = default }, DirectoryAutomationOutcome.Unavailable),
            (valid with { StartsAt = valid.EndsAt }, DirectoryAutomationOutcome.Unavailable),
            (valid with { ConfirmedAt = InitialTime.AddTicks(1) }, DirectoryAutomationOutcome.Unavailable),
            (valid with { ConfirmedAt = InitialTime.AddHours(-1), ConfirmedUntil = InitialTime }, DirectoryAutomationOutcome.Unavailable),
            (valid with { StartsAt = InitialTime.AddTicks(1) }, DirectoryAutomationOutcome.NotYetActive),
            (valid with { EndsAt = InitialTime }, DirectoryAutomationOutcome.Expired),
            (valid with { Target = new(_sourceA, Guid.NewGuid()) }, DirectoryAutomationOutcome.Unavailable),
            (valid with { Target = new(_sourceA with { Organization = _sourceB.Organization }, _installation) }, DirectoryAutomationOutcome.Unavailable),
            (valid with { Target = new(_sourceA with { Connector = _sourceB.Connector }, _installation) }, DirectoryAutomationOutcome.Unavailable)
        };
        foreach (var item in cases)
        {
            active = item.Agreement;
            Assert.Equal(new DirectoryAutomationResult(item.Outcome), await job.RunOnceAsync());
        }
        Assert.Equal(0, source.Reads);
        active = valid with { StartsAt = InitialTime };
        Assert.Equal(valid.ConfirmedUntil, policy.Evaluate(valid.Target).ValidUntil);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        active = active with { EndsAt = InitialTime.AddTicks(1) };
        Assert.Equal(active.EndsAt, policy.Evaluate(valid.Target).ValidUntil);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(DirectoryAutomationOutcome.Expired, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(2, source.Reads);
    }

    [Fact]
    public async Task UnboundHostedPolicyAndFutureApprovalCannotStartAnImport()
    {
        var clock = new Clock(InitialTime);
        var invalid = new HostedDirectoryAutomationPolicy(t => Agreement with { Target = t }, clock);
        foreach (var target in new[]
        {
            new DirectoryAutomationTarget(_sourceA, Guid.Empty),
            new DirectoryAutomationTarget(_sourceA with { Connector = Guid.Empty }, _installation),
            new DirectoryAutomationTarget(_sourceA with { Organization = default }, _installation)
        })
            Assert.Equal(DirectoryAutomationState.Unavailable, invalid.Evaluate(target).State);

        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var hosted = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var active = hosted.Evaluate(Agreement.Target);
        Assert.Equal(InitialTime, active.ValidFrom);
        clock.Advance(-TimeSpan.FromTicks(1));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, new Policy(_ => active), source, clock);
        Assert.Equal(DirectoryAutomationOutcome.NotYetActive, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(0, source.Reads);
    }

    [SkippableFact]
    public Task ConfirmedConflictRejectsAnObsoleteExportWithoutStoppingTheSchedule() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var manual = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var initial = ExportFor(_sourceA, 1, InitialTime, [employee], departments, []);
        await ApplyAsync(manual, Guid.NewGuid(), initial);
        var first = ExportFor(_sourceA, 2, InitialTime,
            [employee, new(ColleagueId, _colleague, "operations")], departments, []);
        var incoming = ExportFor(_sourceA, 3, InitialTime, [employee], departments, []);

        var pause = new PauseFirstSave();
        var conflicts = new ObserveConcurrencyConflicts();
        var racing = new EfOrganizationDirectory(factory.WithInterceptor(pause).WithInterceptor(conflicts), clock);
        var importer = new ScimDirectoryImporter(racing, Configuration(_sourceA));
        var readCount = 0;
        var next = new TaskCompletionSource<ApprovedDirectoryExport?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source((_, ct) => ++readCount == 1
            ? Task.FromResult<ApprovedDirectoryExport?>(Approved(Guid.NewGuid(), incoming)) : next.Task.WaitAsync(ct));
        var job = new DirectoryAutomationJob(importer, _installation,
            new HostedDirectoryAutomationPolicy(_ => Agreement, clock), source, clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var observed = new TaskCompletionSource<DirectoryAutomationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new List<DirectoryAutomationOutcome>();
        var running = job.RunAsync(TimeSpan.FromMilliseconds(10), result =>
        {
            results.Add(result.Outcome);
            if (!observed.TrySetResult(result.Outcome)) stop.Cancel();
        }, stop.Token);
        string committed;
        try
        {
            await pause.Entered.WaitAsync(stop.Token);
            await ApplyAsync(manual, Guid.NewGuid(), first);
            committed = await CaptureAsync(factory, _sourceA);
        }
        finally
        {
            pause.Release();
        }
        var outcome = await observed.Task.WaitAsync(stop.Token);
        Assert.Equal(1, conflicts.Count);
        Assert.Equal(DirectoryAutomationOutcome.InvalidExport, outcome);
        Assert.Equal(committed, await CaptureAsync(factory, _sourceA));
        var fresh = ExportFor(_sourceA, 4, InitialTime,
            [employee with { Department = "operations" }, new(ColleagueId, _colleague, "operations")], departments, []);
        next.SetResult(Approved(Guid.NewGuid(), fresh));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal([DirectoryAutomationOutcome.InvalidExport, DirectoryAutomationOutcome.Completed], results);
        var session = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Equal(departments[2].Id, (await repository.ResolveAsync(session))!.Department);
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _colleague));
    });

    [Fact]
    public async Task InvalidPolicyCannotStartAReadOrLeakProviderDetails()
    {
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var clock = new Clock(InitialTime);
        var enabled = new DirectoryAutomationDecision(Agreement.Target, DirectoryAutomationState.Enabled, InitialTime.AddDays(1));
        foreach (var invalid in new Policy[]
        {
            new(_ => throw new InvalidOperationException("private provider data")),
            new(_ => null!),
            new(_ => enabled with { ValidUntil = default }),
            new(_ => enabled with { State = (DirectoryAutomationState)999 }),
            new(_ => enabled with { Target = new(_sourceB, _installation) })
        })
        {
            var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, invalid, source, clock);
            Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Unavailable), await job.RunOnceAsync());
        }
        Assert.Throws<ArgumentException>(() =>
            new DirectoryAutomationJob(UnconnectedImporter(), Guid.Empty, new Policy(_ => enabled), source, clock));
        Assert.Equal(0, source.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthorizationIsRecheckedWhenReadReturnsEvenWithoutAnExport(bool empty)
    {
        var clock = new Clock(InitialTime);
        var read = ApprovedRead();
        var policy = new Policy(t => new(t, DirectoryAutomationState.Enabled, InitialTime.AddSeconds(5)));
        var source = new Source((_, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return Task.FromResult<ApprovedDirectoryExport?>(empty ? null :
                new(Guid.NewGuid(), read.Manifest, read.UserPages, read.GroupPages));
        });
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Expired), await job.RunOnceAsync());
        Assert.Equal(1, source.Reads);
    }

    [Fact]
    public async Task UnavailableSourceAndBadInputAreSeparateFromAnUnconfirmedWrite()
    {
        var clock = new Clock(InitialTime);
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var read = ApprovedRead();
        var valid = new ApprovedDirectoryExport(Guid.NewGuid(), read.Manifest, read.UserPages, read.GroupPages);
        ApprovedDirectoryExport? current = null;
        var source = new Source((_, _) => current is null
            ? throw new IOException("private connector details")
            : Task.FromResult<ApprovedDirectoryExport?>(current));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.SourceUnavailable), await job.RunOnceAsync());
        foreach (var bad in new[]
        {
            valid with { Manifest = valid.Manifest with { Source = _sourceB } },
            valid with { OperationId = Guid.Empty },
            valid with { Manifest = valid.Manifest with { ObservedAt = default } },
            valid with { GroupPages = [] }
        })
        {
            current = bad;
            Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.InvalidExport), await job.RunOnceAsync());
        }
        current = valid;
        var outcomes = new List<DirectoryAutomationResult>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await job.RunAsync(TimeSpan.FromDays(1), outcomes.Add, stop.Token);
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.WriteUnconfirmed), Assert.Single(outcomes));
    }

    [Fact]
    public async Task TimedJobRechecksAfterRenewalAndStopsAfterUncertainWrite()
    {
        var clock = new Clock(InitialTime);
        var read = ApprovedRead();
        var valid = new ApprovedDirectoryExport(Guid.NewGuid(), read.Manifest, read.UserPages, read.GroupPages);
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(valid));
        var agreement = Agreement with { EndsAt = InitialTime };
        var policy = new HostedDirectoryAutomationPolicy(_ => agreement, clock);
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        var observed = new List<DirectoryAutomationOutcome>();
        var monitor = new DirectoryAutomationMonitor(_installation, [job]);
        var directory = OrganizationDirectory.Create(Configuration(_sourceA), _ownerA);
        var reported = new List<string>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await job.RunAsync(TimeSpan.FromMilliseconds(10), result =>
        {
            observed.Add(result.Outcome);
            reported.Add(SharingDirectoryStatus.Read(directory, clock.GetUtcNow(), monitor)!.LastAttempt!.Outcome);
            agreement = Agreement;
        }, deadline.Token);
        Assert.Equal([DirectoryAutomationOutcome.Expired, DirectoryAutomationOutcome.WriteUnconfirmed], observed);
        Assert.Equal(["expired", "writeUnconfirmed"], reported);
        Assert.Equal("writeUnconfirmed", SharingDirectoryStatus.Read(directory, clock.GetUtcNow(), monitor)!.LastAttempt!.Outcome);
        Assert.Equal(1, source.Reads);
    }

    [Fact]
    public async Task CancellationDuringSubscriptionReadTakesPrecedenceOverAProviderFailure()
    {
        foreach (var cancelAt in new[] { 1, 2 })
        {
            using var stop = new CancellationTokenSource();
            var clock = new Clock(InitialTime);
            var calls = 0;
            var policy = new HostedDirectoryAutomationPolicy(_ =>
            {
                if (++calls != cancelAt) return Agreement;
                stop.Cancel();
                throw new IOException("synthetic policy detail");
            }, clock);
            var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
            var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
            await AssertCleanCancellationAsync(job, stop.Token);
            Assert.Equal(cancelAt - 1, source.Reads);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringReadSuppressesConnectorErrors(bool cancellation)
    {
        using var stop = new CancellationTokenSource();
        var clock = new Clock(InitialTime);
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var source = new Source((_, ct) =>
        {
            stop.Cancel();
            if (cancellation) throw new OperationCanceledException("synthetic cancellation detail", ct);
            throw new IOException("synthetic read detail");
        });
        await AssertCleanCancellationAsync(
            new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock), stop.Token);
    }

    private static async Task AssertCleanCancellationAsync(DirectoryAutomationJob job, CancellationToken ct)
    {
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunOnceAsync(ct));
        Assert.Equal(ct, error.CancellationToken);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("synthetic", error.Message);
    }

    private sealed class CancelOnWrite(CancellationTokenSource stop) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            stop.Cancel();
            throw new IOException("synthetic database detail");
        }
    }

    [SkippableFact]
    public Task CancellationDuringSaveDoesNotExposeStorageErrors() => WithPostgresAsync(async factory =>
    {
        using var stop = new CancellationTokenSource();
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var repository = new EfOrganizationDirectory(factory, clock);
        await CreateAsync(repository, _sourceA, _ownerA);
        var before = await CaptureAsync(factory, _sourceA);
        var writing = new EfOrganizationDirectory(factory.WithInterceptor(new CancelOnWrite(stop)), clock);
        var importer = new ScimDirectoryImporter(writing, Configuration(_sourceA));
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var read = ApprovedRead();
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(
            new(Guid.NewGuid(), read.Manifest, read.UserPages, read.GroupPages)));
        await AssertCleanCancellationAsync(new DirectoryAutomationJob(importer, _installation, policy, source, clock), stop.Token);
        Assert.Equal(before, await CaptureAsync(factory, _sourceA));
    });

    [Fact]
    public async Task CallerCancellationReleasesTheJobAndAnOverlappingRunDoesNotStartAnotherRead()
    {
        var clock = new Clock(InitialTime);
        var policy = new HostedDirectoryAutomationPolicy(_ => Agreement, clock);
        var started = new TaskCompletionSource<DirectorySource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(async (org, ct) =>
        {
            if (started.TrySetResult(org))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var job = new DirectoryAutomationJob(UnconnectedImporter(), _installation, policy, source, clock);
        var running = job.RunOnceAsync(stop.Token);
        Assert.Equal(_sourceA, await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(DirectoryAutomationOutcome.Busy, (await job.RunOnceAsync()).Outcome);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunOnceAsync(stop.Token));
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(2, source.Reads);
    }
}
