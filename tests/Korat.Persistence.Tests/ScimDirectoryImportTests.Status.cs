using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task DirectoryStatusUsesRealLocalAuthorityAndExactOrganizationEvenForMatchingNames() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var ownerA = await SeedStatusActorAsync(factory, _ownerA);
        var ownerB = await SeedStatusActorAsync(factory, _ownerB);
        var employee = await SeedStatusActorAsync(factory, _employee);
        var colleague = await SeedStatusActorAsync(factory, _colleague);
        var repository = new EfOrganizationDirectory(factory, clock);
        var a = await EnableNamedDirectoryAsync(factory, clock, ownerA, "Same company");
        var b = await EnableNamedDirectoryAsync(factory, clock, ownerB, "Same company");
        Assert.NotEqual(a.Source.Organization, b.Source.Organization);
        Assert.NotEqual(a.Source.Connector, b.Source.Connector);

        var departments = DepartmentTree();
        const string group = "synthetic-private-group";
        var export = ExportFor(a.Source, 1, InitialTime.AddMinutes(-5), [new(EmployeeId, _employee, "engineering")],
            departments, [new(group, [EmployeeId])]);
        var operation = Guid.NewGuid();
        var exports = new ContinuityExportSource(a.Source, Approved(operation, export));
        var agreement = new ContinuityPolicy(new(a.Source, _installation), InitialTime.AddHours(4));
        var jobA = new DirectoryAutomationJob(new(repository, a), _installation, agreement, exports, clock);
        var sourceB = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var jobB = new DirectoryAutomationJob(new(repository, b), _installation,
            new ContinuityPolicy(new(b.Source, _installation), InitialTime.AddHours(4)), sourceB, clock);
        var monitor = new DirectoryAutomationMonitor(_installation, [jobA, jobB]);
        var sharing = new EfOrganizationSharing(factory, clock, monitor);
        Assert.Null(Assert.Single((await sharing.OverviewAsync(ownerA)).Organizations).Directory);
        Assert.Empty((await sharing.OverviewAsync(employee)).Organizations);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await jobA.RunOnceAsync()).Outcome);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await jobB.RunOnceAsync()).Outcome);

        // An accepted invitation exposes its own Space but never the directory status.
        var aOverview = await sharing.OverviewAsync(ownerA);
        var space = Assert.Single(aOverview.OwnedSpaces);
        var invitation = await sharing.ApplyAsync(ownerA, new InviteAccount(Guid.NewGuid(), space.SpaceId,
            a.Source.Organization.Value, space.BindingId!.Value, employee.Identity.User.Value));
        await sharing.ApplyAsync(employee, new AnswerInvitation(Guid.NewGuid(), invitation.InvitationId!.Value, true));
        Assert.NotNull(await sharing.ResolveAsync(employee, space.SpaceId));
        var employeeOverview = await sharing.OverviewAsync(employee);
        Assert.Equal("accepted", Assert.Single(employeeOverview.Received).Status);
        Assert.Empty(employeeOverview.Organizations);
        var adminSession = Assert.IsType<OrganizationSession>(await repository.SignInAsync(a.Source.Organization, ownerA.Identity));
        var employeeSession = Assert.IsType<OrganizationSession>(await repository.SignInAsync(a.Source.Organization, employee.Identity));
        await repository.ApplyAsync(Guid.NewGuid(), new SetAdministrator(adminSession, employeeSession.User, employeeSession.Generation, true));
        Assert.True(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeSession)).Administrator);
        Assert.Empty((await sharing.OverviewAsync(employee)).Organizations);
        Assert.Empty((await sharing.OverviewAsync(colleague)).Organizations);

        clock.Advance(TimeSpan.FromMinutes(10));
        exports.Unavailable = true;
        Assert.Equal(DirectoryAutomationOutcome.SourceUnavailable, (await jobA.RunOnceAsync()).Outcome);
        var aBefore = await CaptureAsync(factory, a.Source);
        var bBefore = await CaptureAsync(factory, b.Source);
        aOverview = await sharing.OverviewAsync(ownerA);
        var aOrganization = Assert.Single(aOverview.Organizations);
        Assert.Equal(a.Source.Organization.Value, aOrganization.Id);
        Assert.Equal("Same company", aOrganization.Name);
        var statusA = Assert.IsType<SharingDirectoryStatus>(aOrganization.Directory);
        Assert.Equal(clock.GetUtcNow(), statusA.CheckedAt);
        Assert.Equal(new SharingDirectorySnapshot(export.Manifest.ObservedAt, export.Manifest.ObservedAt + a.MaximumAge, "current"), statusA.Snapshot);
        Assert.Equal(new SharingDirectoryAttempt(clock.GetUtcNow(), "sourceUnavailable"), statusA.LastAttempt);
        var bOverview = await sharing.OverviewAsync(ownerB);
        var bOrganization = Assert.Single(bOverview.Organizations);
        Assert.Equal(b.Source.Organization.Value, bOrganization.Id);
        Assert.Equal(aOrganization.Name, bOrganization.Name);
        var statusB = Assert.IsType<SharingDirectoryStatus>(bOrganization.Directory);
        Assert.Equal(statusA.CheckedAt, statusB.CheckedAt);
        Assert.Null(statusB.Snapshot);
        Assert.Equal(new SharingDirectoryAttempt(InitialTime, "noChanges"), statusB.LastAttempt);

        // Allowlist the actual Web JSON shape, including the nested observations. Internal state,
        // manifest/receipt/policy fields and exception messages must not surface as new properties.
        var json = JsonSerializer.SerializeToElement(aOverview, JsonSerializerOptions.Web);
        var organizationJson = Assert.Single(json.GetProperty("organizations").EnumerateArray());
        AssertJsonProperties(organizationJson, "id", "name", "directory");
        var directoryJson = organizationJson.GetProperty("directory");
        AssertJsonProperties(directoryJson, "checkedAt", "snapshot", "lastAttempt");
        AssertJsonProperties(directoryJson.GetProperty("snapshot"), "observedAt", "validUntil", "state");
        AssertJsonProperties(directoryJson.GetProperty("lastAttempt"), "finishedAt", "outcome");
        var serialized = json.GetRawText();
        foreach (var privateValue in new[] { Issuer, EmployeeId, _employee.Subject + "@example.invalid", group,
                     a.Source.Connector.ToString(), b.Source.Organization.Value.ToString(), b.Source.Connector.ToString(),
                     _installation.ToString(), operation.ToString(), ownerA.LoginId.ToString(), ownerA.SessionId.ToString(), "Synthetic outage." })
            Assert.DoesNotContain(privateValue, serialized, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(aBefore, await CaptureAsync(factory, a.Source));
        Assert.Equal(bBefore, await CaptureAsync(factory, b.Source));
        Assert.Equal(2, exports.ReadCount);
        Assert.Equal(1, sourceB.Reads);

        // Authority follows the live local role, even if an old owner's work login and Space remain.
        await repository.ApplyAsync(Guid.NewGuid(), new TransferLocalAdministration(adminSession, colleague.Identity));
        Assert.Empty((await sharing.OverviewAsync(ownerA)).Organizations);
        Assert.Empty((await sharing.OverviewAsync(employee)).Organizations);
        var transferred = Assert.Single((await sharing.OverviewAsync(colleague)).Organizations);
        Assert.Equal(aOrganization.Id, transferred.Id);
        Assert.Equal(statusA, transferred.Directory);
        Assert.Equal(statusB, Assert.Single((await sharing.OverviewAsync(ownerB)).Organizations).Directory);
        Assert.Equal(SharingFailure.Unauthenticated, (await Assert.ThrowsAsync<SharingRejected>(() =>
            sharing.OverviewAsync(colleague with { ProofExpiresAt = clock.GetUtcNow() }))).Reason);
        await using (var db = factory.CreateDbContext())
        {
            var loginSession = await db.AuthSessions.SingleAsync(s => s.Id == colleague.SessionId);
            db.Entry(loginSession).CurrentValues.SetValues(loginSession with { RevokedAt = clock.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        Assert.Equal(SharingFailure.Unauthenticated, (await Assert.ThrowsAsync<SharingRejected>(() =>
            sharing.OverviewAsync(colleague))).Reason);
    });

    [SkippableFact]
    public Task DirectoryStatusKeepsPersistedSnapshotSeparateFromAutomationAcrossExpiryAndRestart() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        await SeedAccountsAsync(factory);
        var owner = await SeedStatusActorAsync(factory, _ownerA);
        var configuration = await EnableNamedDirectoryAsync(factory, clock, owner, "Synthetic manual directory");
        var repository = new EfOrganizationDirectory(factory, clock);
        var importer = new ScimDirectoryImporter(repository, configuration);
        var manual = new EfOrganizationSharing(factory, clock);
        var manualOnly = Assert.Single((await manual.OverviewAsync(owner)).Organizations);
        Assert.Null(manualOnly.Directory);
        Assert.False(JsonSerializer.SerializeToElement(manualOnly, JsonSerializerOptions.Web).TryGetProperty("directory", out _));

        var export = ExportFor(configuration.Source, 1, InitialTime, [new(EmployeeId, _employee, "engineering")],
            DepartmentTree(), [new("everyone", [EmployeeId])]);
        var operation = Guid.NewGuid();
        await ApplyAsync(importer, operation, export);
        var member = Assert.IsType<OrganizationSession>(await repository.SignInAsync(configuration.Source.Organization, _employee));
        var observed = Assert.IsType<SharingDirectoryStatus>(Assert.Single((await manual.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(new SharingDirectorySnapshot(InitialTime, InitialTime + configuration.MaximumAge, "current"), observed.Snapshot);
        Assert.Null(observed.LastAttempt);

        // The same organization ID on an unmatching connector does not make its attempt visible.
        var wrong = configuration with { Source = configuration.Source with { Connector = Guid.NewGuid() } };
        var wrongSource = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var wrongJob = new DirectoryAutomationJob(new(repository, wrong), _installation,
            new ContinuityPolicy(new(wrong.Source, _installation), InitialTime.AddHours(4)), wrongSource, clock);
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await wrongJob.RunOnceAsync()).Outcome);
        var policy = new ContinuityPolicy(new(configuration.Source, _installation), InitialTime.AddHours(4));
        var source = new Source((_, _) => Task.FromResult<ApprovedDirectoryExport?>(null));
        var job = new DirectoryAutomationJob(importer, _installation, policy, source, clock);
        var monitor = new DirectoryAutomationMonitor(_installation, [wrongJob, job]);
        var sharing = new EfOrganizationSharing(factory, clock, monitor);
        Assert.Equal(observed, Assert.Single((await sharing.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(0, source.Reads);

        var before = await CaptureAsync(factory, configuration.Source);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(DirectoryAutomationOutcome.NoChanges, (await job.RunOnceAsync()).Outcome);
        var lastAttempt = new SharingDirectoryAttempt(clock.GetUtcNow(), "noChanges");
        var recent = Assert.IsType<SharingDirectoryStatus>(Assert.Single((await sharing.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(observed.Snapshot, recent.Snapshot);
        Assert.Equal(lastAttempt, recent.LastAttempt);
        Assert.Equal(clock.GetUtcNow(), recent.CheckedAt);
        Assert.NotNull(await repository.ResolveAsync(member));
        // Exact expiry, including a replay of the approved operation, cannot refresh it.
        clock.Advance(TimeSpan.FromMinutes(1));
        await ApplyAsync(importer, operation, export);
        var expired = Assert.IsType<SharingDirectoryStatus>(Assert.Single((await sharing.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(observed.Snapshot! with { State = "stale" }, expired.Snapshot);
        Assert.Equal(lastAttempt, expired.LastAttempt);
        Assert.Equal(clock.GetUtcNow(), expired.CheckedAt);
        Assert.Null(await repository.ResolveAsync(member));
        Assert.Equal(before, await CaptureAsync(factory, configuration.Source));
        Assert.Equal(1, wrongSource.Reads);
        Assert.Equal(1, source.Reads);
        // A new set of job instances loses the process-local attempt, but never the durable snapshot.
        var restartedJob = new DirectoryAutomationJob(importer, _installation, policy, source, clock);
        var restarted = new EfOrganizationSharing(factory, clock, new DirectoryAutomationMonitor(_installation, [restartedJob]));
        var afterRestart = Assert.IsType<SharingDirectoryStatus>(Assert.Single((await restarted.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(expired.Snapshot, afterRestart.Snapshot);
        Assert.Null(afterRestart.LastAttempt);
        Assert.Equal(expired.CheckedAt, afterRestart.CheckedAt);
        // Check a backwards clock without changing stored data or importing a future-dated export.
        clock.Advance(-configuration.MaximumAge - TimeSpan.FromTicks(1));
        var future = Assert.IsType<SharingDirectoryStatus>(Assert.Single((await restarted.OverviewAsync(owner)).Organizations).Directory);
        Assert.Equal(observed.Snapshot! with { State = "unconfirmed" }, future.Snapshot);
        Assert.Null(future.LastAttempt);
        Assert.Equal(clock.GetUtcNow(), future.CheckedAt);
        Assert.Null(await repository.ResolveAsync(member));
        Assert.Equal(before, await CaptureAsync(factory, configuration.Source));
        Assert.Equal(1, source.Reads);
    });

    private static async Task<SharingActor> SeedStatusActorAsync(Factory factory, LinkedIdentity identity)
    {
        var login = Guid.NewGuid();
        var session = Guid.NewGuid();
        await using var db = factory.CreateDbContext();
        db.ExternalLogins.Add(new ExternalLogin
        {
            Id = login, UserId = identity.User, Provider = LoginProvider.KoratSso, ProviderUserId = identity.Subject,
            EmailAtLink = identity.Subject + "@example.invalid", EmailVerified = true, LinkedAt = InitialTime.AddDays(-1)
        });
        db.AuthSessions.Add(new LoginSession
        {
            Id = session, UserId = identity.User, CreatedAt = InitialTime.AddDays(-1), LastUsedAt = InitialTime,
            ExpiresAt = InitialTime.AddDays(1), AbsoluteExpiresAt = InitialTime.AddDays(2)
        });
        await db.SaveChangesAsync();
        return new(identity, login, session, InitialTime.AddHours(12));
    }

    private static async Task<DirectoryConfiguration> EnableNamedDirectoryAsync(Factory factory, Clock clock,
        SharingActor owner, string name)
    {
        var space = Guid.NewGuid().ToString("N");
        await using (var db = factory.CreateDbContext())
        {
            db.Spaces.Add(new SpaceRecord
            {
                Id = space, OwnerUserId = owner.Identity.User.ToString(), DisplayName = "Synthetic team Space",
                CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
            });
            db.SpaceMembers.Add(new SpaceMemberRecord
            {
                SpaceId = space, UserId = owner.Identity.User.ToString(), Role = SpaceMemberRole.Owner, JoinedAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync();
        }
        var sharing = new EfOrganizationSharing(factory, clock);
        var receipt = await sharing.ApplyAsync(owner, new EnableSharing(Guid.NewGuid(), space, null, name));
        var overview = await sharing.OverviewAsync(owner);
        var organization = Assert.Single(overview.Organizations);
        var binding = Assert.Single(overview.OwnedSpaces, item => item.SpaceId == space);
        Assert.Equal(organization.Id, binding.OrganizationId);
        Assert.Equal(receipt.BindingId, binding.BindingId);
        Assert.Equal(name, organization.Name);
        await using var context = factory.CreateDbContext();
        var row = await context.Set<OrganizationRecord>().Include(o => o.Members).SingleAsync(o => o.Id == organization.Id);
        return EfOrganizationDirectory.Restore(row).Configuration;
    }

    private static void AssertJsonProperties(JsonElement element, params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
}
