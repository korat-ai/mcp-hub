using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task AutomationExpiryAndUnavailablePreserveFreshnessAndTenantState() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var otherImporter = await CreateAsync(repository, _sourceB, _ownerB);
        var departments = DepartmentTree();
        var otherDepartments = DepartmentTree();
        var engineer = new ExportUser(EmployeeId, _employee, "engineering");
        var colleague = new ExportUser(ColleagueId, _colleague, "operations");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId, ColleagueId]) };
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), [engineer, colleague], departments, groups);
        var initialOther = ExportFor(_sourceB, 1, clock.GetUtcNow(), [engineer, colleague], otherDepartments, groups);
        var operation = Guid.NewGuid();
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddMinutes(30));
        var exports = new ContinuityExportSource(_sourceA, Approved(operation, initial));
        var job = new DirectoryAutomationJob(importer, target.Installation, policy, exports, clock);
        var first = await job.RunOnceAsync();
        Assert.Equal(DirectoryAutomationOutcome.Completed, first.Outcome);
        Assert.Equal(2L, first.PolicyRevision);
        await ApplyAsync(otherImporter, Guid.NewGuid(), initialOther);

        var owner = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _ownerA));
        var employee = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var otherColleague = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceB.Organization, _colleague));
        await repository.AcknowledgeAsync(Assert.Single(await repository.PendingAsync(_sourceA.Organization)));
        var localOperation = Guid.NewGuid();
        await repository.ApplyAsync(localOperation, new SetAdministrator(owner, employee.User, employee.Generation, true));
        var originalPending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();
        Assert.Equal(localOperation, Assert.Single(originalPending).OperationId);
        var original = await CaptureAsync(factory, _sourceA);
        var originalOther = await CaptureAsync(factory, _sourceB);

        clock.Advance(TimeSpan.FromMinutes(20));
        var replay = await job.RunOnceAsync();
        Assert.Equal(first, replay);
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(originalPending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.Equal(2, exports.ReadCount);

        // Reusing the same observation under a new operation ID may record a receipt,
        // but that receipt must not represent a refresh or a new invalidation.
        var repeatedObservation = Guid.NewGuid();
        exports.Current = Approved(repeatedObservation, initial);
        var noOp = await job.RunOnceAsync();
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 3), noOp);
        await using (var db = factory.CreateDbContext())
        {
            var receipt = await db.Set<DirectoryReceipt>().SingleAsync(r =>
                r.OrganizationId == _sourceA.Organization.Value && r.OperationId == repeatedObservation);
            Assert.False(receipt.InvalidationPending);
            Assert.Equal(3, receipt.PolicyRevision);
        }
        Assert.Equal(originalPending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        original = await CaptureAsync(factory, _sourceA);

        clock.Advance(TimeSpan.FromMinutes(10));
        var refresh = ExportFor(_sourceA, 2, clock.GetUtcNow(), [engineer, colleague], departments, groups);
        exports.Current = Approved(Guid.NewGuid(), refresh);
        Assert.Equal(DirectoryAutomationOutcome.Expired, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(3, exports.ReadCount);
        policy.Set(DirectoryAutomationState.Unavailable, clock.GetUtcNow().AddHours(1));
        Assert.Equal(DirectoryAutomationOutcome.Unavailable, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(3, exports.ReadCount);

        // A source outage under a valid agreement also cannot extend freshness or consume receipts.
        policy.Set(DirectoryAutomationState.Enabled, clock.GetUtcNow().AddHours(1));
        exports.Unavailable = true;
        Assert.Equal(DirectoryAutomationOutcome.SourceUnavailable, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(4, exports.ReadCount);
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(originalPending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.Equal(originalOther, await CaptureAsync(factory, _sourceB));
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employee)).Administrator);

        // Reconcile B independently before A's original snapshot reaches its strict age limit.
        clock.Advance(TimeSpan.FromMinutes(29));
        var refreshedOther = ExportFor(_sourceB, 2, clock.GetUtcNow(), [engineer, colleague], otherDepartments, groups);
        await ApplyAsync(otherImporter, Guid.NewGuid(), refreshedOther);
        var otherAfterRefresh = await CaptureAsync(factory, _sourceB);
        Assert.NotNull(await repository.ResolveAsync(employee));
        Assert.NotNull(await repository.ResolveAsync(otherColleague));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await repository.ResolveAsync(employee));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(owner)).Administrator);
        Assert.NotNull(await repository.ResolveAsync(otherColleague));
        Assert.NotNull(await repository.SignInAsync(_sourceB.Organization, _employee));
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(originalPending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.Equal(otherAfterRefresh, await CaptureAsync(factory, _sourceB));
        await AssertPersonalAccountAsync(factory);
    });

    [SkippableFact]
    public Task AutomationRenewalPreservesManualSuspensionAndReconciliation() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var colleague = new ExportUser(ColleagueId, _colleague, "operations");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId, ColleagueId]) };
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee, colleague], departments, groups);
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddMinutes(5));
        var exports = new ContinuityExportSource(_sourceA, Approved(Guid.NewGuid(), initial));
        var job = new DirectoryAutomationJob(importer, target.Installation, policy, exports, clock);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);

        var owner = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _ownerA));
        var oldSession = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var colleagueSession = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _colleague));
        await repository.ApplyAsync(Guid.NewGuid(), new SetAdministrator(owner, oldSession.User, oldSession.Generation, true));
        var priorMember = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(oldSession));
        Assert.True(priorMember.Administrator);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(DirectoryAutomationOutcome.Expired, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(1, exports.ReadCount);
        Assert.NotNull(await repository.ResolveAsync(oldSession));
        var administrationId = Guid.NewGuid();
        await repository.ApplyAsync(administrationId,
            new SetAdministrator(owner, colleagueSession.User, colleagueSession.Generation, true));
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(colleagueSession)).Administrator);
        var suspensionId = Guid.NewGuid();
        var suspension = new SuspendDirectoryObject(_sourceA, 2, EmployeeId);
        var suspensionRevision = await importer.SuspendAsync(suspensionId, suspension);
        Assert.Null(await repository.ResolveAsync(oldSession));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.ResolveAsync(colleagueSession));
        Assert.Equal(suspensionRevision, await importer.SuspendAsync(suspensionId, suspension));

        clock.Advance(TimeSpan.FromMinutes(55));
        Assert.Null(await repository.ResolveAsync(colleagueSession));
        var removal = ExportFor(_sourceA, 3, clock.GetUtcNow(), [colleague], departments,
            [new("everyone", [ColleagueId])]);
        removal = removal with { Manifest = removal.Manifest with { RemovedObjectIds = [EmployeeId] } };
        var removalId = Guid.NewGuid();
        var removalRevision = await ApplyAsync(importer, removalId, removal);
        Assert.Null(await repository.ResolveAsync(oldSession));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.ResolveAsync(colleagueSession));
        Assert.Equal(removalRevision, await ApplyAsync(importer, removalId, removal));
        var beforeRenewal = await CaptureAsync(factory, _sourceA);
        Assert.Equal(DirectoryAutomationOutcome.Expired, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(beforeRenewal, await CaptureAsync(factory, _sourceA));

        policy.Set(DirectoryAutomationState.Enabled, clock.GetUtcNow().AddHours(1));
        // An automatic replay of the manually committed operation is only a receipt lookup.
        exports.Current = Approved(removalId, removal);
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, removalRevision), await job.RunOnceAsync());
        Assert.Equal(beforeRenewal, await CaptureAsync(factory, _sourceA));

        clock.Advance(TimeSpan.FromMinutes(1));
        var rejoin = ExportFor(_sourceA, 4, clock.GetUtcNow(), [employee, colleague], departments, groups);
        var rejoinId = Guid.NewGuid();
        exports.Current = Approved(rejoinId, rejoin);
        var resumed = await job.RunOnceAsync();
        Assert.Equal(DirectoryAutomationOutcome.Completed, resumed.Outcome);
        Assert.Equal(removalRevision + 1, resumed.PolicyRevision);

        var newSession = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var newMember = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(newSession));
        Assert.True(newSession.Generation > oldSession.Generation);
        Assert.False(newMember.Administrator);
        Assert.True(newMember.DepartmentGeneration > priorMember.DepartmentGeneration);
        Assert.Equal(priorMember.GroupGenerations.Keys.Order(), newMember.GroupGenerations.Keys.Order());
        Assert.All(newMember.GroupGenerations, edge => Assert.True(edge.Value > priorMember.GroupGenerations[edge.Key]));
        Assert.Null(await repository.ResolveAsync(oldSession));
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(colleagueSession)).Administrator);
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(owner)).Administrator);

        var pending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();
        Assert.Single(pending, invalidation => invalidation.OperationId == administrationId);
        Assert.Single(pending, invalidation => invalidation.OperationId == suspensionId);
        Assert.Single(pending, invalidation => invalidation.OperationId == removalId);
        Assert.Single(pending, invalidation => invalidation.OperationId == rejoinId);
        var afterRenewal = await CaptureAsync(factory, _sourceA);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(resumed, await job.RunOnceAsync());
        Assert.Equal(afterRenewal, await CaptureAsync(factory, _sourceA));
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        await AssertPersonalAccountAsync(factory);

    });

    [SkippableFact]
    public Task AutomationConflictRechecksAgreementBeforeRetry() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId]) };
        await ApplyAsync(importer, Guid.NewGuid(),
            ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee], departments, groups));

        var owner = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _ownerA));
        var session = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        clock.Advance(TimeSpan.FromMinutes(5));
        var next = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }], departments, groups);
        var operation = Guid.NewGuid();
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddHours(1));
        var exports = new ContinuityExportSource(_sourceA, Approved(operation, next));
        var pause = new PauseFirstSave();
        var conflicts = new ObserveConcurrencyConflicts();
        var competingRepo = new EfOrganizationDirectory(factory.WithInterceptor(pause).WithInterceptor(conflicts), clock);
        var competing = new ScimDirectoryImporter(competingRepo, Configuration(_sourceA));
        var job = new DirectoryAutomationJob(competing, target.Installation, policy, exports, clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var blockedWrite = job.RunOnceAsync(deadline.Token);
        string? committed = null;
        DirectoryInvalidation[]? pending = null;
        try
        {
            await pause.Entered.WaitAsync(deadline.Token);
            await repository.ApplyAsync(Guid.NewGuid(), new SetLocalSuspension(owner, session.User, session.Generation, true), deadline.Token);
            policy.Set(DirectoryAutomationState.Enabled, clock.GetUtcNow());
            committed = await CaptureAsync(factory, _sourceA);
            pending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();
        }
        finally
        {
            pause.Release();
        }

        Assert.Equal(DirectoryAutomationOutcome.Expired, (await blockedWrite).Outcome);
        Assert.Equal(1, conflicts.Count);
        Assert.Equal(1, exports.ReadCount);
        Assert.Equal(committed, await CaptureAsync(factory, _sourceA));
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.DoesNotContain(await repository.PendingAsync(_sourceA.Organization), receipt => receipt.OperationId == operation);
        Assert.Null(await repository.ResolveAsync(session));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.ResolveAsync(owner));
    });

    [SkippableFact]
    public Task AutomationConcurrentJobsWithSameOperationCommitOnce() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId]) };
        await ApplyAsync(importer, Guid.NewGuid(),
            ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee], departments, groups));
        await repository.AcknowledgeAsync(Assert.Single(await repository.PendingAsync(_sourceA.Organization)));

        clock.Advance(TimeSpan.FromMinutes(5));
        var next = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }], departments, groups);
        var operation = Guid.NewGuid();
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddHours(1));
        var exports = new ContinuityExportSource(_sourceA, Approved(operation, next));
        var pause = new PauseFirstSave();
        var competingRepo = new EfOrganizationDirectory(factory.WithInterceptor(pause), clock);
        var competing = new ScimDirectoryImporter(competingRepo, Configuration(_sourceA));
        var first = new DirectoryAutomationJob(competing, target.Installation, policy, exports, clock);
        var second = new DirectoryAutomationJob(importer, target.Installation, policy, exports, clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var blocked = first.RunOnceAsync(deadline.Token);
        string? committed = null;
        DirectoryAutomationResult? winner = null;
        try
        {
            await pause.Entered.WaitAsync(deadline.Token);
            winner = await second.RunOnceAsync(deadline.Token);
            Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 3), winner);
            committed = await CaptureAsync(factory, _sourceA);
        }
        finally
        {
            pause.Release();
        }

        Assert.Equal(winner, await blocked);
        Assert.Equal(2, exports.ReadCount);
        Assert.Equal(committed, await CaptureAsync(factory, _sourceA));
        var pending = Assert.Single(await repository.PendingAsync(_sourceA.Organization));
        Assert.Equal(operation, pending.OperationId);
        Assert.Equal(3, pending.PolicyRevision);
        var session = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Equal(departments[2].Id, Assert.IsType<OrganizationMember>(await repository.ResolveAsync(session)).Department);
    });

    [SkippableFact]
    public Task AutomationFailedWriteLeavesManualRecoveryAndPendingIntact() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId]) };
        await ApplyAsync(importer, Guid.NewGuid(),
            ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee], departments, groups));
        var original = await CaptureAsync(factory, _sourceA);
        var pending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();

        clock.Advance(TimeSpan.FromMinutes(5));
        var missing = new ExportUser("not-provisioned", new(UserId.New(), Issuer, "not-provisioned"), "operations");
        var invalid = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }, missing],
            departments, [new("everyone", [EmployeeId, missing.ObjectId])]);
        var operation = Guid.NewGuid();
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddHours(1));
        var exports = new ContinuityExportSource(_sourceA, Approved(operation, invalid));
        var job = new DirectoryAutomationJob(importer, target.Installation, policy, exports, clock);

        Assert.Equal(DirectoryAutomationOutcome.WriteUnconfirmed, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(1, exports.ReadCount);
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, missing.Identity));
        var session = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Equal(departments[1].Id, Assert.IsType<OrganizationMember>(await repository.ResolveAsync(session)).Department);

        policy.Set(DirectoryAutomationState.Unavailable, clock.GetUtcNow().AddHours(1));
        var corrected = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }], departments, groups);
        Assert.Equal(3, await ApplyAsync(importer, operation, corrected));
        Assert.Equal(departments[2].Id, Assert.IsType<OrganizationMember>(await repository.ResolveAsync(session)).Department);
        Assert.Single(await repository.PendingAsync(_sourceA.Organization), receipt => receipt.OperationId == operation);
    });

    private static ApprovedDirectoryExport Approved(Guid operation, Export export) =>
        new(operation, export.Manifest, export.UserPages, export.GroupPages);

    private sealed class ContinuityPolicy(DirectoryAutomationTarget target, DateTimeOffset validUntil) : IDirectoryAutomationPolicy
    {
        private DirectoryAutomationDecision _decision = new(target, DirectoryAutomationState.Enabled, validUntil);

        public void Set(DirectoryAutomationState state, DateTimeOffset until) =>
            Volatile.Write(ref _decision, new DirectoryAutomationDecision(target, state, until));

        public DirectoryAutomationDecision Evaluate(DirectoryAutomationTarget requested)
        {
            Assert.Equal(target, requested);
            return Volatile.Read(ref _decision);
        }
    }

    private sealed class ContinuityExportSource(DirectorySource expected, ApprovedDirectoryExport current) : IApprovedDirectoryExportSource
    {
        private int _reads;
        public ApprovedDirectoryExport Current { get; set; } = current;
        public bool Unavailable { get; set; }
        public int ReadCount => Volatile.Read(ref _reads);

        public Task<ApprovedDirectoryExport?> ReadAsync(DirectorySource source, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(expected, source);
            Interlocked.Increment(ref _reads);
            return Unavailable
                ? Task.FromException<ApprovedDirectoryExport?>(new IOException("Synthetic outage."))
                : Task.FromResult<ApprovedDirectoryExport?>(Current);
        }
    }

    private sealed class ObserveConcurrencyConflicts : SaveChangesInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
            ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}
