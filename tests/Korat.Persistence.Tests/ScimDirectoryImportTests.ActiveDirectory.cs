using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task ActiveDirectoryLdifMoveAndRejoinPreserveTenantAndStickyLocalState() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var otherImporter = await CreateAsync(repository, _sourceB, _ownerB);
        var departments = DepartmentTree();
        var otherDepartments = DepartmentTree();
        var employee = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,OU=Staff,DC=example,DC=test", "engineering");
        var colleague = new AdUser(Guid.NewGuid(), _colleague, "CN=Ben,OU=Staff,DC=example,DC=test", null);
        var engineering = new AdGroup(Guid.NewGuid(), "Engineering", [employee.Dn, colleague.Dn]);
        var operations = new AdGroup(Guid.NewGuid(), "Operations", []);
        var everyone = new AdGroup(Guid.NewGuid(), "Everyone", [employee.Dn, colleague.Dn]);

        var initial = AdRead(_sourceA, 1, clock.GetUtcNow(), [employee, colleague], departments,
            [engineering, operations, everyone]);
        Assert.Equal(2, await ApplyAdReadAsync(importer, initial));
        var other = AdRead(_sourceB, 1, clock.GetUtcNow(), [employee], otherDepartments,
            [engineering with { Members = [employee.Dn] }]);
        Assert.Equal(2, await ApplyAdReadAsync(otherImporter, other));

        var owner = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _ownerA));
        var ownerB = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceB.Organization, _ownerB));
        var employeeA = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var employeeB = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceB.Organization, _employee));
        var colleagueA = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _colleague));
        var before = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA));
        var otherMember = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeB));
        var otherEvidence = await CaptureAsync(factory, _sourceB);
        var engineeringId = ScimDirectoryImporter.GroupId(_sourceA, engineering.ObjectGuid.ToString("D"));
        var operationsId = ScimDirectoryImporter.GroupId(_sourceA, operations.ObjectGuid.ToString("D"));
        var everyoneId = ScimDirectoryImporter.GroupId(_sourceA, everyone.ObjectGuid.ToString("D"));
        var otherEngineeringId = ScimDirectoryImporter.GroupId(_sourceB, engineering.ObjectGuid.ToString("D"));
        Assert.Equal(employee.ObjectGuid.ToString("D"), before.ObjectId);
        Assert.Equal(_employee, before.Identity);
        Assert.Equal(departments[1].Id, before.Department);
        Assert.Equal(new[] { engineeringId, everyoneId }.Order(), before.GroupGenerations.Keys.Order());
        Assert.Equal(otherDepartments[1].Id, otherMember.Department);
        Assert.Equal(otherEngineeringId, Assert.Single(otherMember.GroupGenerations).Key);
        Assert.NotEqual(engineeringId, otherEngineeringId);
        Assert.Null(Assert.IsType<OrganizationMember>(await repository.ResolveAsync(colleagueA)).Department);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _ownerB));
        Assert.Null(await repository.SignInAsync(_sourceB.Organization, _ownerA));
        await repository.ApplyAsync(Guid.NewGuid(), new SetAdministrator(owner, employeeA.User, employeeA.Generation, true));

        clock.Advance(TimeSpan.FromMinutes(5));
        var moved = employee with { Dn = "CN=Anna Smith,OU=Operations,DC=example,DC=test", Department = "operations" };
        var movedGroups = new AdGroup[]
        {
            engineering with { Members = [colleague.Dn] },
            operations with { Members = [moved.Dn] },
            everyone with { Name = "All Staff", Members = [moved.Dn, colleague.Dn] }
        };
        var current = AdRead(_sourceA, 2, clock.GetUtcNow(), [moved, colleague], departments, movedGroups);
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddHours(2));
        var source = new AdLdifExportSource(_sourceA,
            _ => Task.FromResult<AdLdifApproval?>(current.Approval),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(current.Bytes, writable: false)));
        var job = new DirectoryAutomationJob(importer, target.Installation, policy, source, clock);
        var moveRevision = await ApplyAdReadAsync(importer, current);
        var afterMove = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA));
        Assert.Equal(before.Identity, afterMove.Identity);
        Assert.Equal(before.ObjectId, afterMove.ObjectId);
        Assert.Equal(before.Generation, afterMove.Generation);
        Assert.True(afterMove.Administrator);
        Assert.Equal(departments[2].Id, afterMove.Department);
        Assert.True(afterMove.DepartmentGeneration > before.DepartmentGeneration);
        Assert.Equal(new[] { operationsId, everyoneId }.Order(), afterMove.GroupGenerations.Keys.Order());
        Assert.Equal(before.GroupGenerations[everyoneId], afterMove.GroupGenerations[everyoneId]);
        Assert.Equal(moveRevision, afterMove.GroupGenerations[operationsId]);
        await using (var db = factory.CreateDbContext())
        {
            var organization = await db.Set<OrganizationRecord>().SingleAsync(o => o.Id == _sourceA.Organization.Value);
            var storedGroup = Assert.Single(EfOrganizationDirectory.Restore(organization).Groups, g => g.Id == everyoneId);
            Assert.Equal("All Staff", storedGroup.Name);
        }

        // The job reads the same approval again. Only the receipt can be returned.
        var movedEvidence = await CaptureAsync(factory, _sourceA);
        var movedPending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, moveRevision), await job.RunOnceAsync());
        Assert.Equal(movedEvidence, await CaptureAsync(factory, _sourceA));
        Assert.Equal(movedPending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());

        var localSuspension = Guid.NewGuid();
        var suspendedGeneration = await repository.ApplyAsync(localSuspension,
            new SetLocalSuspension(owner, employeeA.User, employeeA.Generation, true));
        clock.Advance(TimeSpan.FromMinutes(5));
        current = AdRead(_sourceA, 3, clock.GetUtcNow(), [moved, colleague], departments, movedGroups);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Null(await repository.ResolveAsync(employeeA));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        var suspended = await ReadStoredAdMemberAsync(factory, _sourceA, _employee);
        Assert.True(suspended.LocallySuspended);
        Assert.True(suspended.Administrator);
        Assert.Equal(MembershipStatus.Active, suspended.Status);
        Assert.Equal(suspendedGeneration, suspended.Generation);
        Assert.Equal(afterMove.Department, suspended.Department);
        Assert.Equal(afterMove.GroupGenerations.OrderBy(edge => edge.Key), suspended.GroupGenerations.OrderBy(edge => edge.Key));

        clock.Advance(TimeSpan.FromMinutes(5));
        current = AdRead(_sourceA, 4, clock.GetUtcNow(), [moved with { Active = false }, colleague], departments, movedGroups);
        var disableOperation = current.Approval.OperationId;
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        var disabled = await ReadStoredAdMemberAsync(factory, _sourceA, _employee);
        Assert.Equal(MembershipStatus.Suspended, disabled.Status);
        Assert.True(disabled.LocallySuspended);
        Assert.False(disabled.Administrator);
        Assert.Null(disabled.Department);
        Assert.Empty(disabled.GroupGenerations);
        Assert.True(disabled.Generation > suspended.Generation);
        Assert.NotNull(await repository.ResolveAsync(employeeB));
        Assert.NotNull(await repository.ResolveAsync(colleagueA));

        clock.Advance(TimeSpan.FromMinutes(5));
        current = AdRead(_sourceA, 5, clock.GetUtcNow(), [colleague], departments,
            [movedGroups[0], movedGroups[1] with { Members = [] }, movedGroups[2] with { Members = [colleague.Dn] }],
            [employee.ObjectGuid]);
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(MembershipStatus.Removed, (await ReadStoredAdMemberAsync(factory, _sourceA, _employee)).Status);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));

        clock.Advance(TimeSpan.FromMinutes(5));
        current = AdRead(_sourceA, 6, clock.GetUtcNow(), [moved, colleague], departments, movedGroups);
        var rejoinOperation = current.Approval.OperationId;
        Assert.Equal(DirectoryAutomationOutcome.Completed, (await job.RunOnceAsync()).Outcome);
        var rejoinedSuspended = await ReadStoredAdMemberAsync(factory, _sourceA, _employee);
        Assert.Equal(MembershipStatus.Active, rejoinedSuspended.Status);
        Assert.True(rejoinedSuspended.LocallySuspended);
        Assert.False(rejoinedSuspended.Administrator);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        await repository.ApplyAsync(Guid.NewGuid(),
            new SetLocalSuspension(owner, employeeA.User, rejoinedSuspended.Generation, false));

        var restarted = new EfOrganizationDirectory(factory, clock);
        var renewed = Assert.IsType<OrganizationSession>(await restarted.SignInAsync(_sourceA.Organization, _employee));
        var rejoined = Assert.IsType<OrganizationMember>(await restarted.ResolveAsync(renewed));
        Assert.Equal(before.Identity, rejoined.Identity);
        Assert.Equal(before.ObjectId, rejoined.ObjectId);
        Assert.True(renewed.Generation > disabled.Generation);
        Assert.False(rejoined.Administrator);
        Assert.False(rejoined.LocallySuspended);
        Assert.Null(await restarted.ResolveAsync(employeeA));
        Assert.Equal(departments[2].Id, rejoined.Department);
        Assert.True(rejoined.DepartmentGeneration > afterMove.DepartmentGeneration);
        Assert.Equal(afterMove.GroupGenerations.Keys.Order(), rejoined.GroupGenerations.Keys.Order());
        Assert.All(rejoined.GroupGenerations, edge => Assert.True(edge.Value > afterMove.GroupGenerations[edge.Key]));
        Assert.NotNull(await restarted.ResolveAsync(colleagueA));
        Assert.NotNull(await restarted.ResolveAsync(owner));
        Assert.NotNull(await restarted.ResolveAsync(ownerB));
        Assert.NotNull(await restarted.ResolveAsync(employeeB));
        Assert.Equal(otherEvidence, await CaptureAsync(factory, _sourceB));
        var pending = await restarted.PendingAsync(_sourceA.Organization);
        Assert.Single(pending, invalidation => invalidation.OperationId == localSuspension);
        Assert.Single(pending, invalidation => invalidation.OperationId == disableOperation);
        Assert.Single(pending, invalidation => invalidation.OperationId == rejoinOperation);
        await AssertPersonalAccountAsync(factory);
    });

    [SkippableFact]
    public Task ActiveDirectoryLdifRejectedReadsPreserveSnapshotAndFreshness() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var otherImporter = await CreateAsync(repository, _sourceB, _ownerB);
        var departments = DepartmentTree();
        var otherDepartments = DepartmentTree();
        var employee = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,OU=Staff,DC=example,DC=test", "engineering");
        var group = new AdGroup(Guid.NewGuid(), "Engineering", [employee.Dn]);
        var initial = AdRead(_sourceA, 1, clock.GetUtcNow(), [employee], departments, [group]);
        Assert.Equal(2, await ApplyAdReadAsync(importer, initial));

        clock.Advance(TimeSpan.FromMinutes(5));
        var latest = AdRead(_sourceA, 2, clock.GetUtcNow(), [employee], departments, [group]);
        var current = latest;
        var target = new DirectoryAutomationTarget(_sourceA, Guid.NewGuid());
        var policy = new ContinuityPolicy(target, clock.GetUtcNow().AddHours(2));
        var source = new AdLdifExportSource(_sourceA,
            _ => Task.FromResult<AdLdifApproval?>(current.Approval),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(current.Bytes, writable: false)));
        var job = new DirectoryAutomationJob(importer, target.Installation, policy, source, clock);
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 3), await job.RunOnceAsync());
        var employeeA = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var original = await CaptureAsync(factory, _sourceA);
        var pending = (await repository.PendingAsync(_sourceA.Organization)).ToArray();

        clock.Advance(TimeSpan.FromMinutes(59));
        var other = AdRead(_sourceB, 1, clock.GetUtcNow(), [employee], otherDepartments, [group]);
        await ApplyAdReadAsync(otherImporter, other);
        var employeeB = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceB.Organization, _employee));
        var otherEvidence = await CaptureAsync(factory, _sourceB);
        current = initial;
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 2), await job.RunOnceAsync());
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());

        // This is an obsolete revision under a fresh operation ID. The repository can
        // record its no-op receipt, but cannot restore the old watermark or memberships.
        var staleOperation = Guid.NewGuid();
        current = initial with { Approval = initial.Approval with { OperationId = staleOperation } };
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 3), await job.RunOnceAsync());
        var staleEvidence = await CaptureAsync(factory, _sourceA);
        using (var before = JsonDocument.Parse(original))
        using (var after = JsonDocument.Parse(staleEvidence))
        {
            Assert.Equal(before.RootElement.GetProperty("state").GetRawText(), after.RootElement.GetProperty("state").GetRawText());
            Assert.Equal(before.RootElement.GetProperty("members").GetRawText(), after.RootElement.GetProperty("members").GetRawText());
        }
        await using (var db = factory.CreateDbContext())
        {
            var receipt = await db.Set<DirectoryReceipt>().SingleAsync(r =>
                r.OrganizationId == _sourceA.Organization.Value && r.OperationId == staleOperation);
            Assert.False(receipt.InvalidationPending);
            Assert.Equal(3L, receipt.PolicyRevision);
        }
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        original = staleEvidence;

        var next = AdRead(_sourceA, 3, clock.GetUtcNow(), [employee with { Department = "operations" }], departments, [group]);
        var changedBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(next.Bytes)
            .Replace("department: operations\n", "department: engineering\n", StringComparison.Ordinal));
        current = next with { Bytes = changedBytes };
        await AssertRejectedReadAsync();

        // Independent approval of the member count and the department's presence must
        // reject incomplete data even when the independent digest matches those bytes.
        var missingMember = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(next.Bytes)
            .Replace("member: " + employee.Dn + "\n", "", StringComparison.Ordinal));
        current = next with { Bytes = missingMember, Approval = next.Approval with { ContentSha256 = AdDigest(missingMember) } };
        await AssertRejectedReadAsync();
        var missingDepartment = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(next.Bytes)
            .Replace("department: operations\n", "", StringComparison.Ordinal));
        current = next with { Bytes = missingDepartment, Approval = next.Approval with { ContentSha256 = AdDigest(missingDepartment) } };
        await AssertRejectedReadAsync();
        current = next with { Approval = next.Approval with { Source = _sourceB } };
        await AssertRejectedReadAsync();

        // A complete export can still be stale at the persistence boundary.
        current = next with { Approval = next.Approval with { ObservedAt = InitialTime } };
        Assert.Equal(DirectoryAutomationOutcome.InvalidExport, (await job.RunOnceAsync()).Outcome);
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
        Assert.NotNull(await repository.ResolveAsync(employeeA));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await repository.ResolveAsync(employeeA));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _ownerA));
        Assert.NotNull(await repository.ResolveAsync(employeeB));
        Assert.Equal(original, await CaptureAsync(factory, _sourceA));
        Assert.Equal(otherEvidence, await CaptureAsync(factory, _sourceB));

        // A valid read using the same operation ID as the rejected attempts can still
        // reconcile the directory and renew the previous session.
        current = next;
        Assert.Equal(new DirectoryAutomationResult(DirectoryAutomationOutcome.Completed, 4), await job.RunOnceAsync());
        var recovered = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA));
        Assert.Equal(departments[2].Id, recovered.Department);
        Assert.Equal(otherEvidence, await CaptureAsync(factory, _sourceB));
        Assert.Single(await repository.PendingAsync(_sourceA.Organization), invalidation => invalidation.OperationId == next.Approval.OperationId);
        await AssertPersonalAccountAsync(factory);

        async Task AssertRejectedReadAsync()
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(_sourceA, CancellationToken.None));
            Assert.Equal(DirectoryAutomationOutcome.SourceUnavailable, (await job.RunOnceAsync()).Outcome);
            Assert.Equal(original, await CaptureAsync(factory, _sourceA));
            Assert.Equal(pending, (await repository.PendingAsync(_sourceA.Organization)).ToArray());
            Assert.Equal(otherEvidence, await CaptureAsync(factory, _sourceB));
            Assert.Equal(departments[1].Id, Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA)).Department);
            Assert.NotNull(await repository.ResolveAsync(employeeB));
        }
    });

    private sealed record AdUser(Guid ObjectGuid, LinkedIdentity Identity, string Dn, string? Department, bool Active = true);
    private sealed record AdGroup(Guid ObjectGuid, string Name, string[] Members);
    private sealed record AdReadFixture(AdLdifApproval Approval, byte[] Bytes);

    private static AdReadFixture AdRead(DirectorySource source, long revision, DateTimeOffset observedAt,
        AdUser[] users, ScimDepartment[] departments, AdGroup[] groups, Guid[]? removals = null)
    {
        var records = new List<string>();
        foreach (var user in users)
        {
            var attributes = new List<string>
            {
                "dn: " + user.Dn, "objectClass: user", "objectGUID:: " + Convert.ToBase64String(user.ObjectGuid.ToByteArray()),
                "userAccountControl: " + (user.Active ? "512" : "514")
            };
            if (user.Department is not null)
                attributes.Add("department: " + user.Department);
            records.Add(string.Join('\n', attributes));
        }
        foreach (var group in groups)
        {
            var attributes = new List<string>
            {
                "dn: CN=" + group.Name + ",OU=Groups,DC=example,DC=test", "objectClass: group",
                "objectGUID:: " + Convert.ToBase64String(group.ObjectGuid.ToByteArray()), "cn: " + group.Name
            };
            attributes.AddRange(group.Members.Select(member => "member: " + member));
            records.Add(string.Join('\n', attributes));
        }
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n\n", records) + "\n");
        var approval = new AdLdifApproval(Guid.NewGuid(), source, revision, observedAt, AdDigest(bytes),
            [.. users.Select(user => new AdLdifAccount(user.ObjectGuid, user.Identity, user.Department is not null))],
            [.. departments], [.. groups.Select(group => new AdLdifGroup(group.ObjectGuid, group.Members.Length))],
            removals is null ? [] : [.. removals]);
        return new(approval, bytes);
    }

    private static string AdDigest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<long> ApplyAdReadAsync(ScimDirectoryImporter importer, AdReadFixture fixture)
    {
        var source = new AdLdifExportSource(fixture.Approval.Source,
            _ => Task.FromResult<AdLdifApproval?>(fixture.Approval),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(fixture.Bytes, writable: false)));
        var export = Assert.IsType<ApprovedDirectoryExport>(await source.ReadAsync(fixture.Approval.Source, CancellationToken.None));
        return await importer.ApplyAsync(export.OperationId, export.Manifest, export.UserPages, export.GroupPages);
    }

    private static async Task<OrganizationMember> ReadStoredAdMemberAsync(Factory factory, DirectorySource source, LinkedIdentity identity)
    {
        await using var db = factory.CreateDbContext();
        var record = await db.Set<OrganizationMemberRecord>().SingleAsync(
            member => member.OrganizationId == source.Organization.Value && member.UserId == identity.User);
        return Assert.IsType<OrganizationMember>(JsonSerializer.Deserialize<OrganizationMember>(record.MemberJson));
    }
}
