using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationSharingWebTests
{
    private static async Task<DirectoryConfiguration> DirectoryConfig(KoratDbContext db, Guid organization)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT ("StateJson" -> 'Configuration')::text AS "Value" FROM "Organizations" WHERE "Id" = {organization}
            """).SingleAsync();
        return JsonSerializer.Deserialize<DirectoryConfiguration>(json)!;
    }

    private static ReconcileDirectory DirectorySnapshot(DirectorySource source, long revision, DateTimeOffset observed,
        ImmutableArray<Department> departments, ImmutableArray<DirectoryGroup> groups, params DirectoryPerson[] people) =>
        new(source, revision, observed, departments, groups, [new DirectoryPage(source, revision, 1, 1, [.. people])]);

    private static void AssertDirectoryPage(JsonElement view, DateTimeOffset observed, DateTimeOffset validUntil,
        int offset, (Guid Id, string? Name)[] departments, (Guid Id, string? Name)[] groups)
    {
        var membership = view.GetProperty("directoryMembership");
        Assert.Equal(new[] { "departmentCount", "departments", "groupCount", "groups", "observedAt", "offset", "validUntil" },
            membership.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(observed, membership.GetProperty("observedAt").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, membership.GetProperty("observedAt").GetDateTimeOffset().Offset);
        Assert.Equal(validUntil, membership.GetProperty("validUntil").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, membership.GetProperty("validUntil").GetDateTimeOffset().Offset);
        Assert.Equal(offset, membership.GetProperty("offset").GetInt32());
        Assert.Equal(departments.Length, membership.GetProperty("departmentCount").GetInt32());
        Assert.Equal(groups.Length, membership.GetProperty("groupCount").GetInt32());
        Assert.Equal(departments.Skip(offset).Take(32), ReadEntries(membership.GetProperty("departments")));
        Assert.Equal(groups.Skip(offset).Take(32), ReadEntries(membership.GetProperty("groups")));

        static IEnumerable<(Guid Id, string? Name)> ReadEntries(JsonElement entries)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                Assert.Equal(new[] { "id", "name" }, entry.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                yield return (entry.GetProperty("id").GetGuid(), entry.GetProperty("name").GetString());
            }
        }
    }

    [Fact]
    public Task MemberDirectoryPagesShowOnlyScopedDirectMembershipInStableOrder() => WithFreshDatabaseAsync(async connection =>
    {
        var clock = new Clock();
        await using var app = await Host(connection, time: clock);
        using var owner = await Login(app, "manager-a");
        using var otherOwner = await Login(app, "manager-b");
        using var employee = await Login(app, "employee-subject");
        var manager = await Overview(owner);
        var other = await Overview(otherOwner);
        var space = await Enable(owner, manager);
        var otherSpace = await Enable(otherOwner, other);
        var organization = space.OrganizationId!.Value;
        var otherOrganization = otherSpace.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var directory = new EfOrganizationDirectory(factory, clock);
        var sharing = new EfOrganizationSharing(factory, clock);
        await using var db = factory.CreateDbContext();
        var config = await DirectoryConfig(db, organization);
        var otherConfig = await DirectoryConfig(db, otherOrganization);
        var org = config.Source.Organization;
        var outsideOrg = otherConfig.Source.Organization;
        var personal = Assert.Single((await Overview(employee)).OwnedSpaces);

        // The department IDs descend along the path, while the group IDs ascend.
        // The export lists both in reverse order and has unrelated entries.
        var pathIds = Enumerable.Range(1, 35).Reverse().Select(i => new Guid($"10000000-0000-0000-0000-{i:D12}")).ToArray();
        var path = pathIds.Select((id, i) => new Department(org, id, i == 0 ? null : pathIds[i - 1])
        {
            DisplayName = i switch
            {
                1 => null, 2 => "dept@example.test", 3 => "external-person-key-a",
                4 => "CN=Staff,OU=Team,DC=example", 5 => actor.Identity.Subject,
                _ => $"Department {i}"
            }
        }).ToArray();
        var departments = path.Reverse().Append(new Department(org, Guid.NewGuid(), null) { DisplayName = "Unrelated department" });
        var groupIds = Enumerable.Range(1, 65).Select(i => new Guid($"20000000-0000-0000-0000-{i:D12}")).ToArray();
        var groups = groupIds.Select((id, i) => new DirectoryGroup(org, id, i switch
        {
            0 => "https://example.test/raw-group-key", 1 => id.ToString(),
            2 or 3 => "Duplicate label", _ => $"Group {65 - i}"
        })).ToArray();
        var exportedGroups = groups.Reverse().Append(new DirectoryGroup(org, Guid.NewGuid(), "Unrelated group"));
        const string objectId = "  external-person-key-a  ";
        var person = new DirectoryPerson(objectId, actor.Identity, pathIds[^1], [.. groupIds.Reverse()], true);
        await directory.ApplyAsync(Guid.NewGuid(), DirectorySnapshot(config.Source, 1, clock.Now,
            [.. departments], [.. exportedGroups], person));

        var outsideDepartment = new Department(outsideOrg, Guid.NewGuid(), null) { DisplayName = "Outside department" };
        const string rawGroupId = "  Outside group  ";
        var outsideGroup = new DirectoryGroup(outsideOrg,
            ScimDirectoryImporter.GroupId(otherConfig.Source, rawGroupId), rawGroupId);
        var outside = new DirectoryPerson("external-person-key-b", actor.Identity, outsideDepartment.Id, [outsideGroup.Id], true);
        await directory.ApplyAsync(Guid.NewGuid(), DirectorySnapshot(otherConfig.Source, 1, clock.Now,
            [outsideDepartment], [outsideGroup], outside));

        var expectedPath = path.Select((d, i) => (d.Id, i is >= 1 and <= 5 ? null : d.DisplayName)).ToArray();
        var expectedGroups = groups.Select((g, i) => (g.Id, i is 0 or 1 ? null : g.Name)).ToArray();
        var first = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        AssertDirectoryPage(first, clock.Now, clock.Now + config.MaximumAge, 0, expectedPath, expectedGroups);
        var version = first.GetProperty("version").GetString();
        foreach (var offset in new[] { 32, 64 })
        {
            var page = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current", directoryOffset: offset);
            AssertDirectoryPage(page, clock.Now, clock.Now + config.MaximumAge, offset, expectedPath, expectedGroups);
            Assert.Equal(version, page.GetProperty("version").GetString());
            Assert.DoesNotContain("Unrelated", page.GetRawText());
            Assert.DoesNotContain("Outside", page.GetRawText());
        }
        var body = first.GetRawText();
        Assert.DoesNotContain(objectId.Trim(), body);
        Assert.DoesNotContain(actor.Identity.Subject, body);
        Assert.DoesNotContain(actor.Identity.Issuer, body);
        Assert.DoesNotContain(config.Source.Connector.ToString(), body);
        Assert.DoesNotContain("example.test", body);
        Assert.DoesNotContain("Unrelated", body);
        Assert.DoesNotContain("Outside", body);
        var outsideView = await ReadAccessView(otherOwner, other.AccountId, otherOrganization, member, false, "current");
        AssertDirectoryPage(outsideView, clock.Now, clock.Now + otherConfig.MaximumAge, 0,
            [(outsideDepartment.Id, outsideDepartment.DisplayName)], [(outsideGroup.Id, null)]);
        Assert.DoesNotContain("external-person-key-b", outsideView.GetRawText());
        Assert.NotEqual(version, outsideView.GetProperty("version").GetString());

        var route = Access(organization, member);
        foreach (var invalidOffset in new[] { -1, 1 })
        {
            using var invalid = await owner.GetAsync($"{route}?accountId={manager.AccountId}&directoryOffset={invalidOffset}");
            Assert.Equal(BadRequest, invalid.StatusCode);
        }
        using var wrongAccount = await owner.GetAsync($"{route}?accountId={other.AccountId}&directoryOffset=32");
        Assert.Equal(Conflict, wrongAccount.StatusCode);
        using var wrongOrganization = await otherOwner.GetAsync($"{route}?accountId={other.AccountId}&directoryOffset=32");
        Assert.Equal(NotFound, wrongOrganization.StatusCode);
        using var memberPage = await employee.GetAsync($"{route}?accountId={member}&directoryOffset=32");
        Assert.Equal(NotFound, memberPage.StatusCode);

        // Seeing directory membership is not a Space assignment or a grant.
        Assert.Null(await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Null(await sharing.ResolveAsync(actor, otherSpace.SpaceId));
        Assert.Empty((await Overview(employee)).Received);
        Assert.Equal(personal, Assert.Single((await Overview(employee)).OwnedSpaces));
        Assert.Empty(await db.Grants.ToArrayAsync());

        var admin = (await directory.SignInAsync(org, (await Actor(app, owner)).Identity))!;
        await directory.ApplyAsync(Guid.NewGuid(), new TransferLocalAdministration(admin, (await Actor(app, otherOwner)).Identity));
        using var formerAdmin = await owner.GetAsync($"{route}?accountId={manager.AccountId}&directoryOffset=32");
        Assert.Equal(NotFound, formerAdmin.StatusCode);
        var nextAdmin = await ReadAccessView(otherOwner, other.AccountId, organization, member, false, "current", directoryOffset: 32);
        AssertDirectoryPage(nextAdmin, clock.Now, clock.Now + config.MaximumAge, 32, expectedPath, expectedGroups);
        Assert.NotEqual(version, nextAdmin.GetProperty("version").GetString());
    });

    [Fact]
    public Task MemberDirectoryNewExportFencesDecisionWithoutChangingEmployeeGeneration() => WithFreshDatabaseAsync(async connection =>
    {
        var clock = new Clock();
        await using var app = await Host(connection, time: clock);
        using var owner = await Login(app, "owner");
        using var otherOwner = await Login(app, "other-owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var other = await Overview(otherOwner);
        var space = await Enable(owner, manager);
        var otherSpace = await Enable(otherOwner, other);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var directory = new EfOrganizationDirectory(factory, clock);
        var sharing = new EfOrganizationSharing(factory, clock);
        await using var db = factory.CreateDbContext();
        var config = await DirectoryConfig(db, organization);
        var org = config.Source.Organization;
        var department = new Department(org, Guid.NewGuid(), null) { DisplayName = "Before" };
        var group = new DirectoryGroup(org, Guid.NewGuid(), "Old group");
        var person = new DirectoryPerson("staff-1", actor.Identity, department.Id, [group.Id], true);
        var observed = clock.Now - config.MaximumAge + TimeSpan.FromMinutes(1);
        var firstExport = DirectorySnapshot(config.Source, 1, observed, [department], [group], person);
        await directory.ApplyAsync(Guid.NewGuid(), firstExport);
        var original = await Assign(sharing, owner, manager.AccountId, space, employee, actor);
        var independent = await Assign(sharing, otherOwner, other.AccountId, otherSpace, employee, actor);
        var personal = Assert.Single((await Overview(employee)).OwnedSpaces);
        var initial = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        AssertDirectoryPage(initial, observed, observed + config.MaximumAge, 0,
            [(department.Id, department.DisplayName)], [(group.Id, group.Name)]);
        var initialVersion = initial.GetProperty("version").GetString();
        var route = Access(organization, member);

        // Even an identical later authoritative read with the same timestamp invalidates a decision.
        var same = DirectorySnapshot(config.Source, 2, observed, [department], [group], person);
        await directory.ApplyAsync(Guid.NewGuid(), same);
        Assert.Equal(original.Member, await directory.SignInAsync(org, actor.Identity));
        var second = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        AssertDirectoryPage(second, observed, observed + config.MaximumAge, 0,
            [(department.Id, department.DisplayName)], [(group.Id, group.Name)]);
        var secondVersion = second.GetProperty("version").GetString();
        Assert.NotEqual(initialVersion, secondVersion);
        await directory.ApplyAsync(Guid.NewGuid(), same); // Exact replay is a no-op.
        Assert.Equal(secondVersion, await ReadAccess(owner, manager.AccountId, organization, member, false, "current"));

        var renamed = department with { DisplayName = "After" };
        var leaf = new Department(org, Guid.NewGuid(), department.Id) { DisplayName = "New team" };
        var replacement = new DirectoryGroup(org, Guid.NewGuid(), "New group");
        await directory.ApplyAsync(Guid.NewGuid(), DirectorySnapshot(config.Source, 3, observed,
            [leaf, renamed], [replacement], person with { Department = leaf.Id, Groups = [replacement.Id] }));
        Assert.Equal(original.Member, await directory.SignInAsync(org, actor.Identity));
        var current = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        var version = current.GetProperty("version").GetString();
        Assert.NotEqual(secondVersion, version);
        AssertDirectoryPage(current, observed, observed + config.MaximumAge, 0,
            [(renamed.Id, renamed.DisplayName), (leaf.Id, leaf.DisplayName)], [(replacement.Id, replacement.Name)]);

        foreach (var obsolete in new[] { initialVersion, secondVersion })
        {
            var decision = new { manager.AccountId, operationId = Guid.NewGuid(), version = obsolete };
            Assert.Equal(Conflict, await Send(owner, route + "/pause", decision));
            Assert.False(await db.Database.SqlQuery<Guid>($"""
                SELECT "OperationId" AS "Value" FROM "DirectoryReceipts"
                WHERE "OrganizationId" = {organization} AND "OperationId" = {decision.operationId}
                """).AnyAsync());
        }
        Assert.Equal(original, await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Equal(independent, await sharing.ResolveAsync(actor, otherSpace.SpaceId));
        Assert.Equal(version, await ReadAccess(owner, manager.AccountId, organization, member, false, "current"));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == "organization.member_access"));

        Assert.Equal(NoContent, await Send(owner, route + "/pause", new { manager.AccountId, operationId = Guid.NewGuid(), version }));
        var paused = await ReadAccessView(owner, manager.AccountId, organization, member, true, "current");
        AssertDirectoryPage(paused, observed, observed + config.MaximumAge, 0,
            [(renamed.Id, renamed.DisplayName), (leaf.Id, leaf.DisplayName)], [(replacement.Id, replacement.Name)]);
        Assert.Null(await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Equal(independent, await sharing.ResolveAsync(actor, otherSpace.SpaceId));
        Assert.Equal(personal, Assert.Single((await Overview(employee)).OwnedSpaces));
        Assert.Equal(NoContent, await Send(owner, route + "/resume",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = paused.GetProperty("version").GetString() }));
        var resumed = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        AssertDirectoryPage(resumed, observed, observed + config.MaximumAge, 0,
            [(renamed.Id, renamed.DisplayName), (leaf.Id, leaf.DisplayName)], [(replacement.Id, replacement.Name)]);
        Assert.Null(await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Equal(independent, await sharing.ResolveAsync(actor, otherSpace.SpaceId));
        Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Action == "organization.member_access"));
        clock.Now += TimeSpan.FromMinutes(1);
        var expired = await ReadAccessView(owner, manager.AccountId, organization, member, false, "stale");
        Assert.NotEqual(resumed.GetProperty("version").GetString(), expired.GetProperty("version").GetString());
        Assert.Equal(independent, await sharing.ResolveAsync(actor, otherSpace.SpaceId));
    });

    [Theory]
    [InlineData("department")]
    [InlineData("parent")]
    [InlineData("group")]
    [InlineData("cycle")]
    [InlineData("foreign-group")]
    [InlineData("missing-revision")]
    [InlineData("missing-digest")]
    [InlineData("suspension")]
    [InlineData("department-generation")]
    [InlineData("group-generation")]
    public Task MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(string broken) => WithFreshDatabaseAsync(async connection =>
    {
        var clock = new Clock();
        await using var app = await Host(connection, time: clock);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var directory = new EfOrganizationDirectory(factory, clock);
        await using var db = factory.CreateDbContext();
        var config = await DirectoryConfig(db, organization);
        var org = config.Source.Organization;
        var root = new Department(org, Guid.NewGuid(), null) { DisplayName = "Root" };
        var leaf = new Department(org, Guid.NewGuid(), root.Id) { DisplayName = "Leaf" };
        var groups = Enumerable.Range(1, 33).Select(i => new DirectoryGroup(org,
            new Guid($"30000000-0000-0000-0000-{i:D12}"), $"Group {i}")).ToArray();
        var person = new DirectoryPerson("staff-1", actor.Identity, leaf.Id, [.. groups.Select(g => g.Id)], true);
        await directory.ApplyAsync(Guid.NewGuid(), DirectorySnapshot(config.Source, 1, clock.Now, [root, leaf], [.. groups], person));
        var before = await ReadAccess(owner, manager.AccountId, organization, member, false, "current");
        var memberRow = broken is "department-generation" or "group-generation";
        var original = memberRow
            ? await db.Database.SqlQuery<string>($"""
                SELECT "MemberJson"::text AS "Value" FROM "OrganizationMembers"
                WHERE "OrganizationId" = {organization} AND "UserId" = {member}
                """).SingleAsync()
            : await db.Database.SqlQuery<string>($"""
                SELECT "StateJson"::text AS "Value" FROM "Organizations" WHERE "Id" = {organization}
                """).SingleAsync();
        // Simulate a damaged stored graph after a successful import; the last group would only be on the second page.
        var state = JsonNode.Parse(original)!;
        switch (broken)
        {
            case "department-generation": state["DepartmentGeneration"] = 0; break;
            case "group-generation": state["GroupGenerations"]![groups[^1].Id.ToString()] = long.MaxValue; break;
            case "missing-revision": state["SnapshotRevision"] = 0; break;
            case "missing-digest": state["SnapshotDigest"] = null; break;
            case "suspension": state["Suspensions"]![person.ObjectId] = 1; break;
            case "department": state["Departments"]!.AsArray().RemoveAt(1); break;
            case "parent": state["Departments"]!.AsArray().RemoveAt(0); break;
            case "group": state["Groups"]!.AsArray().RemoveAt(32); break;
            case "cycle": state["Departments"]![0]!["Parent"] = leaf.Id.ToString(); break;
            case "foreign-group": state["Groups"]![32]!["Organization"]!["Value"] = Guid.NewGuid().ToString(); break;
        }
        var damaged = state.ToJsonString();
        var changed = memberRow
            ? await db.Database.ExecuteSqlAsync($"""
                UPDATE "OrganizationMembers" SET "MemberJson" = {damaged}::jsonb
                WHERE "OrganizationId" = {organization} AND "UserId" = {member}
                """)
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE "Organizations" SET "StateJson" = {damaged}::jsonb WHERE "Id" = {organization}
                """);
        Assert.Equal(1, changed);
        var route = Access(organization, member);
        foreach (var offset in new[] { 0, 32 })
        {
            using var response = await owner.GetAsync($"{route}?accountId={manager.AccountId}&directoryOffset={offset}");
            Assert.Equal(NotFound, response.StatusCode);
            Assert.DoesNotContain("directoryMembership", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(NotFound, await Send(owner, route + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = before }));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == "organization.member_access"));
    });
}
