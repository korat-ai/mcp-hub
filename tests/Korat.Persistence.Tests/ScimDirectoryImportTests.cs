using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    private const string Issuer = "https://scim-test.invalid";
    private const string EmployeeId = "employee-1";
    private const string ColleagueId = "colleague-1";
    private const string ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse";
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string EnterpriseSchema = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";
    private static readonly DateTimeOffset InitialTime = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private readonly LinkedIdentity _ownerA = new(UserId.New(), Issuer, "owner-a");
    private readonly LinkedIdentity _ownerB = new(UserId.New(), Issuer, "owner-b");
    private readonly LinkedIdentity _employee = new(UserId.New(), Issuer, "employee");
    private readonly LinkedIdentity _colleague = new(UserId.New(), Issuer, "colleague");
    private readonly DirectorySource _sourceA = new(OrganizationId.New(), Guid.NewGuid());
    private readonly DirectorySource _sourceB = new(OrganizationId.New(), Guid.NewGuid());

    [SkippableFact]
    public Task DepartmentAndGroupChangesAndRejoinAreScopedToOneOrganization() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var a = await CreateAsync(repository, _sourceA, _ownerA);
        var b = await CreateAsync(repository, _sourceB, _ownerB);
        var departmentsA = DepartmentTree();
        var departmentsB = DepartmentTree();
        var engineer = new ExportUser(EmployeeId, _employee, "engineering");
        var colleague = new ExportUser(ColleagueId, _colleague, "engineering");
        var initialGroups = new ExportGroup[] { new("engineering", [EmployeeId, ColleagueId]), new("everyone", [EmployeeId, ColleagueId]) };
        var initialA = ExportFor(_sourceA, 1, clock.GetUtcNow(), [engineer, colleague], departmentsA, initialGroups);
        var initialB = ExportFor(_sourceB, 1, clock.GetUtcNow(), [engineer], departmentsB,
            [new("engineering", [EmployeeId]), new("everyone", [EmployeeId])]);
        Assert.Equal(2, await ApplyAsync(a, Guid.NewGuid(), initialA));
        Assert.Equal(2, await ApplyAsync(b, Guid.NewGuid(), initialB));
        var otherEvidence = await CaptureAsync(factory, _sourceB);

        repository = new EfOrganizationDirectory(factory, clock);
        var ownerA = (await repository.SignInAsync(_sourceA.Organization, _ownerA))!;
        var ownerB = (await repository.SignInAsync(_sourceB.Organization, _ownerB))!;
        var employeeA = (await repository.SignInAsync(_sourceA.Organization, _employee))!;
        var employeeB = (await repository.SignInAsync(_sourceB.Organization, _employee))!;
        var colleagueA = (await repository.SignInAsync(_sourceA.Organization, _colleague))!;
        Assert.NotNull(ownerA);
        Assert.NotNull(ownerB);
        Assert.NotNull(employeeA);
        Assert.NotNull(employeeB);
        Assert.NotNull(colleagueA);
        Assert.Null(await repository.SignInAsync(_sourceB.Organization, _ownerA));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _ownerB));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee with { Subject = "export-employee-1" }));
        var before = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA));
        var other = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeB));
        var firstGroup = ScimDirectoryImporter.GroupId(_sourceA, "engineering");
        var otherGroup = ScimDirectoryImporter.GroupId(_sourceB, "engineering");
        var stable = ScimDirectoryImporter.GroupId(_sourceA, "everyone");
        var newGroup = ScimDirectoryImporter.GroupId(_sourceA, "operations");
        Assert.NotEqual(firstGroup, otherGroup);
        Assert.Equal(departmentsA[1].Id, before.Department);
        Assert.Equal(departmentsB[1].Id, other.Department);
        Assert.Equal(new[] { firstGroup, stable }.Order(), before.GroupGenerations.Keys.Order());
        Assert.Contains(otherGroup, other.GroupGenerations.Keys);
        Assert.DoesNotContain(firstGroup, other.GroupGenerations.Keys);
        await repository.ApplyAsync(Guid.NewGuid(), new SetAdministrator(ownerA, employeeA.User, employeeA.Generation, true));

        clock.Advance(TimeSpan.FromMinutes(5));
        var moved = engineer with { Department = "operations" };
        var movedGroups = new ExportGroup[]
        {
            new("engineering", [ColleagueId]), new("everyone", [EmployeeId, ColleagueId]), new("operations", [EmployeeId])
        };
        var move = ExportFor(_sourceA, 2, clock.GetUtcNow(), [moved, colleague], departmentsA, movedGroups);
        var moveOperation = Guid.NewGuid();
        var moveRevision = await ApplyAsync(a, moveOperation, move);
        var afterMove = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(employeeA));
        Assert.Equal(before.Generation, afterMove.Generation);
        Assert.True(afterMove.Administrator);
        Assert.Equal(departmentsA[2].Id, afterMove.Department);
        Assert.True(afterMove.DepartmentGeneration > before.DepartmentGeneration);
        Assert.DoesNotContain(firstGroup, afterMove.GroupGenerations.Keys);
        Assert.Equal(before.GroupGenerations[stable], afterMove.GroupGenerations[stable]);
        Assert.Equal(moveRevision, afterMove.GroupGenerations[newGroup]);
        var evidence = await CaptureAsync(factory, _sourceA);
        Assert.Equal(moveRevision, await ApplyAsync(a, moveOperation, move));
        var reordered = ExportFor(_sourceA, 2, clock.GetUtcNow(), [colleague, moved], departmentsA.Reverse().ToArray(),
            movedGroups.Reverse().Select(g => g with { Members = g.Members.Reverse().ToArray() }).ToArray());
        Assert.Equal(moveRevision, await ApplyAsync(a, moveOperation, reordered));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));
        await Assert.ThrowsAsync<ArgumentException>(() => ApplyAsync(a, moveOperation, initialA));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));

        var localSuspension = Guid.NewGuid();
        var suspendedGeneration = await repository.ApplyAsync(localSuspension,
            new SetLocalSuspension(ownerA, employeeA.User, employeeA.Generation, true));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Equal(suspendedGeneration, await repository.ApplyAsync(localSuspension,
            new SetLocalSuspension(ownerA, employeeA.User, employeeA.Generation, true)));
        Assert.Equal(suspendedGeneration, await repository.ApplyAsync(Guid.NewGuid(),
            new SetLocalSuspension(ownerA, employeeA.User, suspendedGeneration, true)));
        var next = ExportFor(_sourceA, 3, clock.GetUtcNow(), [moved, colleague], departmentsA, movedGroups);
        await ApplyAsync(a, Guid.NewGuid(), next);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Null(await repository.ResolveAsync(employeeA));
        await repository.ApplyAsync(Guid.NewGuid(), new SetLocalSuspension(ownerA, employeeA.User, suspendedGeneration, false));
        var beforeLeaving = (await repository.SignInAsync(_sourceA.Organization, _employee))!;
        var beforeLeavingMember = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(beforeLeaving));
        Assert.True(beforeLeavingMember.Administrator);

        clock.Advance(TimeSpan.FromMinutes(5));
        var incomplete = ExportFor(_sourceA, 4, clock.GetUtcNow(), [moved, colleague], departmentsA, movedGroups);
        evidence = await CaptureAsync(factory, _sourceA);
        await Assert.ThrowsAsync<InvalidDataException>(() => a.ApplyAsync(Guid.NewGuid(), incomplete.Manifest,
            incomplete.UserPages[..^1], incomplete.GroupPages));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));
        var departure = new SuspendDirectoryObject(_sourceA, 4, EmployeeId);
        var suspension = Guid.NewGuid();
        var suspensionRevision = await a.SuspendAsync(suspension, departure);
        Assert.Null(await repository.ResolveAsync(beforeLeaving));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.ResolveAsync(colleagueA));
        Assert.NotNull(await repository.ResolveAsync(employeeB));
        Assert.Equal(suspensionRevision, await a.SuspendAsync(suspension, departure));

        // A complete page list still needs explicit removal intent for a previously suspended person.
        var remainingGroups = new ExportGroup[] { new("engineering", [ColleagueId]), new("everyone", [ColleagueId]), new("operations", []) };
        var omission = ExportFor(_sourceA, 5, clock.GetUtcNow(), [colleague], departmentsA, remainingGroups);
        evidence = await CaptureAsync(factory, _sourceA);
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(a, Guid.NewGuid(), omission));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));
        var removal = omission with { Manifest = omission.Manifest with { RemovedObjectIds = [EmployeeId] } };
        await ApplyAsync(a, Guid.NewGuid(), removal);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        await using (var db = factory.CreateDbContext())
        {
            var member = await db.Set<OrganizationMemberRecord>().SingleAsync(
                m => m.OrganizationId == _sourceA.Organization.Value && m.UserId == _employee.User);
            Assert.Equal(MembershipStatus.Removed, JsonSerializer.Deserialize<OrganizationMember>(member.MemberJson)!.Status);
        }

        // Rejoin with the same verified link. No old organization session or edge generation survives.
        var rejoin = ExportFor(_sourceA, 6, clock.GetUtcNow(), [moved, colleague], departmentsA, movedGroups);
        var rejoinedRevision = await ApplyAsync(a, Guid.NewGuid(), rejoin);
        var restarted = new EfOrganizationDirectory(factory, clock);
        var renewed = (await restarted.SignInAsync(_sourceA.Organization, _employee))!;
        var rejoined = Assert.IsType<OrganizationMember>(await restarted.ResolveAsync(renewed));
        Assert.False(rejoined.Administrator);
        Assert.False(rejoined.LocallySuspended);
        Assert.Null(await restarted.ResolveAsync(employeeA));
        Assert.Null(await restarted.ResolveAsync(beforeLeaving));
        Assert.True(renewed.Generation > beforeLeaving.Generation);
        Assert.True(rejoined.DepartmentGeneration > beforeLeavingMember.DepartmentGeneration);
        Assert.Equal(departmentsA[2].Id, rejoined.Department);
        Assert.Equal(new[] { stable, newGroup }.Order(), rejoined.GroupGenerations.Keys.Order());
        foreach (var edge in rejoined.GroupGenerations)
            Assert.True(edge.Value > beforeLeavingMember.GroupGenerations[edge.Key]);
        Assert.Equal(rejoinedRevision, await ApplyAsync(a, Guid.NewGuid(), removal));
        Assert.Equal(rejoinedRevision, await a.SuspendAsync(Guid.NewGuid(), departure));
        Assert.NotNull(await restarted.ResolveAsync(renewed));
        Assert.Equal(beforeLeavingMember.Identity, rejoined.Identity);
        var liveOther = Assert.IsType<OrganizationMember>(await restarted.ResolveAsync(employeeB));
        Assert.Equal(other.Generation, liveOther.Generation);
        Assert.Equal(other.DepartmentGeneration, liveOther.DepartmentGeneration);
        Assert.Equal(other.GroupGenerations.OrderBy(x => x.Key), liveOther.GroupGenerations.OrderBy(x => x.Key));
        Assert.Equal(other.Department, liveOther.Department);
        Assert.NotNull(await restarted.ResolveAsync(ownerA));
        Assert.NotNull(await restarted.ResolveAsync(ownerB));
        Assert.NotNull(await restarted.ResolveAsync(colleagueA));
        Assert.Single(await restarted.PendingAsync(_sourceB.Organization));
        Assert.Equal(otherEvidence, await CaptureAsync(factory, _sourceB));
        Assert.Single(await restarted.PendingAsync(_sourceA.Organization), receipt => receipt.OperationId == suspension);
        await AssertPersonalAccountAsync(factory);
    });

    [SkippableFact]
    public Task InterruptedAndRepeatedImportsDoNotExtendFreshnessOrWritePartialState() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var users = new ExportUser[] { new(EmployeeId, _employee, "engineering"), new(ColleagueId, _colleague, "operations") };
        var groups = new ExportGroup[] { new("everyone", [EmployeeId, ColleagueId]), new("engineering", [EmployeeId]) };
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), users, departments, groups);
        Assert.Equal(2, await ApplyAsync(importer, Guid.NewGuid(), initial));
        var session = (await repository.SignInAsync(_sourceA.Organization, _employee))!;
        Assert.NotNull(session);
        var before = await CaptureAsync(factory, _sourceA);
        clock.Advance(TimeSpan.FromMinutes(59));
        var future = ExportFor(_sourceA, 2, clock.GetUtcNow(), users, departments, groups);
        var incompleteOperation = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ApplyAsync(incompleteOperation, future.Manifest,
            future.UserPages, future.GroupPages[..^1]));
        Assert.Equal(before, await CaptureAsync(factory, _sourceA));
        Assert.NotNull(await repository.ResolveAsync(session));
        Assert.Equal(2, await ApplyAsync(importer, Guid.NewGuid(), initial));
        Assert.Single(await repository.PendingAsync(_sourceA.Organization));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await repository.ResolveAsync(session));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _ownerA));

        await ApplyAsync(importer, incompleteOperation, future);
        Assert.NotNull(await repository.ResolveAsync(session));
        Assert.Equal(2, (await repository.PendingAsync(_sourceA.Organization)).Count);
        await AssertPersonalAccountAsync(factory);
    });

    [SkippableFact]
    public Task ReconciliationRechecksOmissionsOnCompareAndSwapAndReceiptsAreIdempotent() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var member = new ExportUser(EmployeeId, _employee, "engineering");
        var other = new ExportUser(ColleagueId, _colleague, "operations");
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), [member], departments, [new("everyone", [EmployeeId])]);
        var initialOperation = Guid.NewGuid();
        var duplicates = await Task.WhenAll(ApplyAsync(importer, initialOperation, initial), ApplyAsync(importer, initialOperation, initial));
        Assert.All(duplicates, revision => Assert.Equal(2, revision));
        Assert.Single(await repository.PendingAsync(_sourceA.Organization));

        // The higher revision was valid against revision 1: there was no colleague to remove.
        // Hold its first commit, insert the colleague with revision 2, then deliver its CAS conflict.
        // A retry which merely reapplies an already-validated snapshot would silently remove the colleague.
        var pause = new PauseFirstSave();
        var competingRepo = new EfOrganizationDirectory(factory.WithInterceptor(pause), clock);
        var competing = new ScimDirectoryImporter(competingRepo, Configuration(_sourceA));
        var higher = ExportFor(_sourceA, 3, clock.GetUtcNow(), [member], departments, [new("everyone", [EmployeeId])]);
        var higherOperation = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var blockedWrite = competing.ApplyAsync(higherOperation, higher.Manifest, higher.UserPages, higher.GroupPages, deadline.Token);
        var lower = ExportFor(_sourceA, 2, clock.GetUtcNow(), [member, other], departments,
            [new("everyone", [EmployeeId, ColleagueId])]);
        string? committed = null;
        try
        {
            await pause.Entered.WaitAsync(deadline.Token);
            Assert.Equal(3, await ApplyAsync(importer, Guid.NewGuid(), lower));
            committed = await CaptureAsync(factory, _sourceA);
        }
        finally
        {
            pause.Release();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => blockedWrite);
        Assert.Equal(committed, await CaptureAsync(factory, _sourceA));
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _colleague));
        Assert.DoesNotContain(await repository.PendingAsync(_sourceA.Organization), receipt => receipt.OperationId == higherOperation);
        Assert.Equal(4, await ApplyAsync(importer, higherOperation,
            higher with { Manifest = higher.Manifest with { RemovedObjectIds = [ColleagueId] } }));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _colleague));
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _employee));
    });

    [SkippableFact]
    public Task CompleteEmptyExportRequiresExactExplicitRemovalOfAllKnownPeople() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var users = new ExportUser[] { new(EmployeeId, _employee, "engineering"), new(ColleagueId, _colleague, "operations", false) };
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), users, departments, [new("everyone", [EmployeeId, ColleagueId])]);
        await ApplyAsync(importer, Guid.NewGuid(), initial);
        var session = (await repository.SignInAsync(_sourceA.Organization, _employee))!;
        var owner = (await repository.SignInAsync(_sourceA.Organization, _ownerA))!;
        Assert.NotNull(session);
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _colleague));
        var before = await CaptureAsync(factory, _sourceA);
        clock.Advance(TimeSpan.FromMinutes(1));
        var empty = ExportFor(_sourceA, 2, clock.GetUtcNow(), [], [], []);
        var partial = empty with { Manifest = empty.Manifest with { RemovedObjectIds = [EmployeeId] } };
        var approved = empty with { Manifest = empty.Manifest with { RemovedObjectIds = [EmployeeId, ColleagueId] } };
        var operation = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, operation, empty));
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, operation, partial));
        Assert.Equal(before, await CaptureAsync(factory, _sourceA));
        Assert.NotNull(await repository.ResolveAsync(session));

        Assert.Equal(3, await ApplyAsync(importer, operation, approved));
        Assert.Null(await repository.ResolveAsync(session));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, _colleague));
        Assert.True((await repository.ResolveAsync(owner))!.Administrator);
        await using (var db = factory.CreateDbContext())
        {
            var removed = await db.Set<OrganizationMemberRecord>().Where(m => m.OrganizationId == _sourceA.Organization.Value && m.ObjectId != null)
                .Select(m => m.MemberJson).ToArrayAsync();
            Assert.Equal(2, removed.Length);
            Assert.All(removed, json => Assert.Equal(MembershipStatus.Removed, JsonSerializer.Deserialize<OrganizationMember>(json)!.Status));
        }
        var after = await CaptureAsync(factory, _sourceA);
        Assert.Equal(3, await ApplyAsync(importer, operation, approved));
        Assert.Equal(after, await CaptureAsync(factory, _sourceA));
        await AssertPersonalAccountAsync(factory);
    });

    [SkippableFact]
    public Task FailedAccountForeignKeyRollsBackMembersWatermarkReceiptAndInvalidation() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var notRegistered = new ExportUser("not-provisioned", new(UserId.New(), Issuer, "not-provisioned"), "operations");
        var departments = DepartmentTree();
        var initial = ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee], departments, [new("everyone", [EmployeeId])]);
        await ApplyAsync(importer, Guid.NewGuid(), initial);
        var before = await CaptureAsync(factory, _sourceA);
        var invalid = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }, notRegistered],
            departments, [new("everyone", [EmployeeId, notRegistered.ObjectId])]);
        var operation = Guid.NewGuid();
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => ApplyAsync(importer, operation, invalid));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
        Assert.Equal(before, await CaptureAsync(factory, _sourceA));
        Assert.NotNull(await repository.SignInAsync(_sourceA.Organization, _employee));
        Assert.Null(await repository.SignInAsync(_sourceA.Organization, notRegistered.Identity));
        var corrected = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee with { Department = "operations" }],
            departments, [new("everyone", [EmployeeId])]);
        Assert.Equal(3, await ApplyAsync(importer, operation, corrected));
    });

    private static DirectoryConfiguration Configuration(DirectorySource source) => new(source, Issuer, TimeSpan.FromHours(1));

    private static async Task<ScimDirectoryImporter> CreateAsync(EfOrganizationDirectory repository, DirectorySource source, LinkedIdentity owner)
    {
        var configuration = Configuration(source);
        Assert.Equal(1, await repository.CreateAsync(Guid.NewGuid(), configuration, owner));
        return new(repository, configuration);
    }

    private static ScimDepartment[] DepartmentTree()
    {
        var root = Guid.NewGuid();
        return [new("company", root, null), new("engineering", Guid.NewGuid(), root), new("operations", Guid.NewGuid(), root)];
    }

    private sealed record ExportUser(string ObjectId, LinkedIdentity Identity, string Department, bool Active = true);
    private sealed record ExportGroup(string ObjectId, string[] Members);
    private sealed record Export(ScimExportManifest Manifest, ReadOnlyMemory<byte>[] UserPages, ReadOnlyMemory<byte>[] GroupPages);

    private static Export ExportFor(DirectorySource source, long revision, DateTimeOffset observedAt, ExportUser[] users,
        ScimDepartment[] departments, ExportGroup[] groups)
    {
        var userPages = PageResources(users.Select(user => (object)new Dictionary<string, object>
        {
            ["schemas"] = new[] { UserSchema, EnterpriseSchema }, ["id"] = user.ObjectId,
            ["userName"] = "export-" + user.ObjectId, ["active"] = user.Active,
            [EnterpriseSchema] = new { department = user.Department }
        }).ToArray());
        var groupPages = PageResources(groups.Select(group => (object)new
        {
            schemas = new[] { GroupSchema }, id = group.ObjectId, displayName = group.ObjectId,
            members = group.Members.Select(id => new { value = id, type = "User" }).ToArray()
        }).ToArray());
        var manifest = new ScimExportManifest(source, revision, observedAt,
            PageDigests(userPages), PageDigests(groupPages), users.Select(u => new ScimAccountLink(u.ObjectId, u.Identity)).ToImmutableArray(),
            departments.ToImmutableArray(), groups.Select(g => g.ObjectId).ToImmutableArray(), []);
        return new(manifest, userPages, groupPages);
    }

    // One resource per page makes the missing-final-page test exercise actual multi-page reads.
    private static ReadOnlyMemory<byte>[] PageResources(object[] resources)
    {
        object[][] pages = resources.Length == 0 ? [[]] : resources.Chunk(1).ToArray();
        return pages.Select((page, index) => (ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemas = new[] { ListSchema }, startIndex = index + 1, itemsPerPage = page.Length,
            totalResults = resources.Length, Resources = page
        })).ToArray();
    }

    private static ImmutableArray<string> PageDigests(ReadOnlyMemory<byte>[] pages) =>
        pages.Select(page => Convert.ToHexString(SHA256.HashData(page.Span))).ToImmutableArray();

    private static Task<long> ApplyAsync(ScimDirectoryImporter importer, Guid operation, Export export) =>
        importer.ApplyAsync(operation, export.Manifest, export.UserPages, export.GroupPages);

    private async Task SeedAccountsAsync(Factory factory)
    {
        await using var db = factory.CreateDbContext();
        foreach (var identity in new[] { _ownerA, _ownerB, _employee, _colleague })
            db.Users.Add(new User
            {
                Id = identity.User, CreatedAt = InitialTime, Status = UserStatus.Active, IsAdmin = false,
                PrimaryEmail = identity.Subject + "@example.invalid"
            });
        db.Spaces.Add(new SpaceRecord
        {
            Id = "personal", OwnerUserId = _employee.User.ToString(), DisplayName = "Private",
            IsDefault = true, CreatedAt = InitialTime, UpdatedAt = InitialTime
        });
        db.SpaceMembers.Add(new SpaceMemberRecord
        {
            SpaceId = "personal", UserId = _employee.User.ToString(), Role = SpaceMemberRole.Owner, JoinedAt = InitialTime
        });
        await db.SaveChangesAsync();
    }

    private async Task AssertPersonalAccountAsync(Factory factory)
    {
        await using var db = factory.CreateDbContext();
        var account = await db.Users.SingleAsync(u => u.Id == _employee.User);
        Assert.Equal(UserStatus.Active, account.Status);
        Assert.False(account.IsAdmin);
        var personal = await new EfMetadataRepository(factory).GetSpaceAsync(new("personal"));
        Assert.Equal(_employee.User, personal!.OwnerUserId);
        var space = await db.Spaces.SingleAsync();
        Assert.True(space.IsDefault);
        var owner = await db.SpaceMembers.SingleAsync();
        Assert.Equal("personal", owner.SpaceId);
        Assert.Equal(_employee.User.ToString(), owner.UserId);
        Assert.Equal(SpaceMemberRole.Owner, owner.Role);
        Assert.Empty(await db.Grants.ToListAsync());
        Assert.Empty(await db.AgentClients.ToListAsync());
    }

    private static async Task<string> CaptureAsync(Factory factory, DirectorySource source)
    {
        await using var db = factory.CreateDbContext();
        var id = source.Organization.Value;
        var state = await db.Set<OrganizationRecord>().Where(o => o.Id == id).Select(o => new { o.PolicyRevision, o.StateJson }).SingleAsync();
        var members = await db.Set<OrganizationMemberRecord>().Where(m => m.OrganizationId == id).OrderBy(m => m.ObjectId).ToArrayAsync();
        var receipts = await db.Set<DirectoryReceipt>().Where(r => r.OrganizationId == id).OrderBy(r => r.OperationId).ToArrayAsync();
        return JsonSerializer.Serialize(new { state, members, receipts });
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private sealed class PauseFirstSave : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;
        public Task Entered => _entered.Task;
        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                _entered.TrySetResult();
                await _released.Task.WaitAsync(ct);
            }
            return result;
        }
    }

    private static async Task WithPostgresAsync(Func<Factory, Task> exercise)
    {
        var socket = Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES_SOCKET");
        Skip.If(string.IsNullOrEmpty(socket), "Explicit local PostgreSQL socket is required.");
        Assert.True(Path.IsPathFullyQualified(socket!));
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = socket, Database = "postgres", Username = Environment.UserName, Pooling = false
        };
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        var name = "scim_directory_" + Guid.NewGuid().ToString("N");
        await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
        try
        {
            connection.Database = name;
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connection.ConnectionString).Options;
            var factory = new Factory(options);
            await using (var db = factory.CreateDbContext())
                await db.Database.MigrateAsync();
            await exercise(factory);
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        }
    }

    private sealed class Factory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
        public Factory WithInterceptor(IInterceptor interceptor) => new(new DbContextOptionsBuilder<KoratDbContext>(options)
            .AddInterceptors(interceptor).Options);
    }
}
