using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    // An invalid read must fail before a context is allocated, even when all JSON is valid.
    private sealed class UnreachableDatabase : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => throw new InvalidOperationException("Unexpected database access.");
    }

    private ScimDirectoryImporter UnconnectedImporter() =>
        new(new EfOrganizationDirectory(new UnreachableDatabase(), new Clock(InitialTime)), Configuration(_sourceA));

    private Export ApprovedRead() => ExportFor(_sourceA, 1, InitialTime,
        [new(EmployeeId, _employee, "engineering"), new(ColleagueId, _colleague, "operations")],
        DepartmentTree(), [new("support", [EmployeeId]), new("operations", [ColleagueId])]);

    [Fact]
    public async Task SourceAndIdentityMappingsAreExplicitAndOneToOne()
    {
        var importer = UnconnectedImporter();
        var read = ApprovedRead();
        var m = read.Manifest;
        var first = m.Accounts[0];
        ScimExportManifest LinkTo(LinkedIdentity identity) =>
            m with { Accounts = [first, new(ColleagueId, identity)] };

        foreach (var invalid in new[]
        {
            m with { Source = _sourceA with { Organization = _sourceB.Organization } },
            m with { Source = _sourceA with { Connector = _sourceB.Connector } },
            m with { Revision = 0 },
            m with { ObservedAt = default },
            m with { Accounts = default },
            m with { Accounts = [first, null!] },
            m with { Accounts = [first, new(EmployeeId, _colleague)] },
            m with { Accounts = [.. m.Accounts, new("unexpected", _ownerA)] },
            LinkTo(_colleague with { User = _employee.User }),
            LinkTo(_colleague with { Subject = _employee.Subject }),
            LinkTo(_colleague with { Issuer = "https://other.invalid" }),
            LinkTo(_colleague with { Subject = " " }),
            LinkTo(_colleague with { User = default }),
            m with { RemovedObjectIds = default },
            m with { RemovedObjectIds = ["previous", "previous"] },
            m with { RemovedObjectIds = [EmployeeId] },
            m with { RemovedObjectIds = ["support"] },
            m with { Departments = default },
            m with { Departments = [] },
            m with { Departments = [.. m.Departments, new("engineering", Guid.NewGuid(), null)] },
            m with { GroupIds = default },
            m with { GroupIds = ["operations"] },
            m with { GroupIds = [.. m.GroupIds, "support"] },
            m with { GroupIds = [.. m.GroupIds, "missing"] },
            m with { GroupIds = [EmployeeId, "operations"] },
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(), read with { Manifest = invalid }));

        var noGroups = ExportFor(_sourceA, 1, InitialTime, [new(EmployeeId, _employee, "engineering")], DepartmentTree(), []);
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(),
            noGroups with { Manifest = noGroups.Manifest with { Accounts = [new("other", _employee)] } }));
        var unknown = ExportFor(_sourceA, 1, InitialTime, [new(EmployeeId, _employee, "engineering")],
            DepartmentTree(), [new("support", [ColleagueId])]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(), unknown));
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.SuspendAsync(Guid.NewGuid(), new(_sourceB, 2, EmployeeId)));
    }

    [Fact]
    public async Task ApprovalBindsOriginalBytesAndOrderingForBothCollections()
    {
        var importer = UnconnectedImporter();
        var read = ApprovedRead();
        var m = read.Manifest;
        // Change semantically insignificant whitespace without changing the data model.
        byte[] changed = [.. read.GroupPages[1].Span, (byte)' '];
        foreach (var invalid in new[]
        {
            read with { Manifest = m with { GroupPageSha256 = default } },
            read with { Manifest = m with { UserPageSha256 = [] } },
            read with { Manifest = m with { UserPageSha256 = [.. m.UserPageSha256.Reverse()] } },
            read with { Manifest = m with { GroupPageSha256 = [.. m.GroupPageSha256.Reverse()] } },
            read with { UserPages = [read.UserPages[0]] },
            read with { GroupPages = [read.GroupPages[0], changed] },
            read with { GroupPages = [] },
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(), invalid));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            importer.ApplyAsync(Guid.NewGuid(), m, read.UserPages, read.GroupPages, cancellation.Token));
    }

    [Fact]
    public async Task ByteBudgetIsSharedByUsersAndGroupsAndCheckedBeforeParsingOversizedInput()
    {
        var importer = UnconnectedImporter();
        var read = ApprovedRead();
        const int max = 4 * 1024 * 1024;
        foreach (var (count, size) in new[] { (1, max + 1), (16, max) })
        {
            // Reuse the caller's buffer. Sixteen full pages fit only if the Users share is ignored.
            ReadOnlyMemory<byte> page = new byte[size];
            var digest = PageDigests([page])[0];
            var export = read with
            {
                GroupPages = Enumerable.Repeat(page, count).ToArray(),
                Manifest = read.Manifest with { GroupPageSha256 = Enumerable.Repeat(digest, count).ToImmutableArray() }
            };
            var rejection = await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(), export));
            Assert.Equal("Invalid directory export size.", rejection.Message);
        }
    }

    [Fact]
    public async Task ExplicitDepartmentDisplayNamesMustBeShortAndSafeBeforeDatabaseAccess()
    {
        var importer = UnconnectedImporter();
        var read = ApprovedRead();
        var departments = read.Manifest.Departments;
        foreach (var invalid in new[] { "", "   ", new string('x', 81), "Dept\nName", "Dept\u0085Name",
                     "Dept\u202eName", "Dept\u200bName", "Dept\u2028Name", "Dept\u2029Name", "Dept\ufffdName",
                     "Dept\ud800Name" })
        {
            var changed = departments.SetItem(0, departments[0] with { DisplayName = invalid });
            await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(importer, Guid.NewGuid(),
                read with { Manifest = read.Manifest with { Departments = changed } }));

            var directory = OrganizationDirectory.Create(Configuration(_sourceA), _ownerA);
            var snapshot = new ReconcileDirectory(_sourceA, 1, InitialTime,
                [new Department(_sourceA.Organization, departments[0].Id, null) { DisplayName = invalid }], [],
                [new(_sourceA, 1, 1, 1, [])]);
            Assert.Throws<ArgumentException>(() => directory.Apply(snapshot, InitialTime));
            Assert.Empty(directory.Departments);
        }
    }

    // Preserve the old records independently so a new property cannot accidentally affect both
    // the expected and actual serialized bytes or the two replay digests.
    private sealed record LegacyScimDepartment(string Value, Guid Id, Guid? Parent);
    private sealed record LegacyDepartment(OrganizationId Organization, Guid Id, Guid? Parent);
    private abstract record LegacyDirectoryChange(OrganizationId Organization);
    private sealed record LegacyReconcileDirectory(
        DirectorySource Source, long Revision, DateTimeOffset ObservedAt,
        LegacyDepartment[] Departments, DirectoryGroup[] Groups, DirectoryPage[] Pages)
        : LegacyDirectoryChange(Source.Organization);

    private static string LegacyDigest(object value) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, value.GetType())));

    [SkippableFact]
    public Task LegacyDepartmentSnapshotAndReceiptReplayAndExplicitRenamePreserveMembership() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var repository = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(repository, _sourceA, _ownerA);
        var departments = DepartmentTree();
        var employee = new ExportUser(EmployeeId, _employee, "engineering");
        var groups = new ExportGroup[] { new("everyone", [EmployeeId]) };
        var read = ExportFor(_sourceA, 1, clock.GetUtcNow(), [employee], departments, groups);
        var m = read.Manifest;
        var legacyManifest = new
        {
            m.Source, m.Revision, m.ObservedAt, m.UserPageSha256, m.GroupPageSha256, m.Accounts,
            Departments = departments.Select(d => new LegacyScimDepartment(d.Value, d.Id, d.Parent)).ToArray(),
            m.GroupIds, m.RemovedObjectIds
        };
        var oldManifestJson = JsonSerializer.Serialize(legacyManifest);
        Assert.Equal(oldManifestJson, JsonSerializer.Serialize(m));
        read = read with { Manifest = JsonSerializer.Deserialize<ScimExportManifest>(oldManifestJson)! };

        var group = ScimDirectoryImporter.GroupId(_sourceA, "everyone");
        var legacySnapshot = new LegacyReconcileDirectory(_sourceA, 1, InitialTime,
            departments.OrderBy(d => d.Id).Select(d => new LegacyDepartment(_sourceA.Organization, d.Id, d.Parent)).ToArray(),
            [new(_sourceA.Organization, group, "everyone")],
            [new(_sourceA, 1, 1, 1, [new(EmployeeId, _employee, departments[1].Id, [group], true)])]);
        var operation = Guid.NewGuid();
        Assert.Equal(2, await ApplyAsync(importer, operation, read));
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Set<OrganizationRecord>().SingleAsync(o => o.Id == _sourceA.Organization.Value);
            using var state = JsonDocument.Parse(row.StateJson);
            Assert.Equal(LegacyDigest(legacySnapshot), state.RootElement.GetProperty("SnapshotDigest").GetString());
            Assert.All(state.RootElement.GetProperty("Departments").EnumerateArray(),
                d => Assert.False(d.TryGetProperty("DisplayName", out _)));
            Assert.All(EfOrganizationDirectory.Restore(row).Departments, d => Assert.Null(d.DisplayName));
            var receipt = await db.Set<DirectoryReceipt>().SingleAsync(r => r.OperationId == operation);
            Assert.Equal(LegacyDigest(new { configuration = Configuration(_sourceA), change = (object)legacySnapshot,
                approvedRemovals = Array.Empty<string>() }), receipt.IntentDigest);
        }
        var evidence = await CaptureAsync(factory, _sourceA);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, await ApplyAsync(importer, operation, read));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));
        Assert.Equal(2, await ApplyAsync(importer, Guid.NewGuid(), read));
        Assert.Single(await repository.PendingAsync(_sourceA.Organization));

        var session = Assert.IsType<OrganizationSession>(await repository.SignInAsync(_sourceA.Organization, _employee));
        var prior = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(session));
        var named = new[] { departments[0] with { DisplayName = new string('R', 80) },
            departments[1] with { DisplayName = departments[1].Value }, departments[2] };
        var namedRead = ExportFor(_sourceA, 2, clock.GetUtcNow(), [employee], named, groups);
        Assert.Equal(3, await ApplyAsync(importer, Guid.NewGuid(), namedRead));
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Set<OrganizationRecord>().SingleAsync(o => o.Id == _sourceA.Organization.Value);
            var stored = EfOrganizationDirectory.Restore(row).Departments;
            foreach (var d in named)
                Assert.Equal(d.DisplayName, Assert.Single(stored, item => item.Id == d.Id).DisplayName);
        }
        var conflicting = namedRead with { Manifest = namedRead.Manifest with
            { Departments = namedRead.Manifest.Departments.SetItem(1, named[1] with { DisplayName = "Engineering" }) } };
        evidence = await CaptureAsync(factory, _sourceA);
        await Assert.ThrowsAsync<ArgumentException>(() => ApplyAsync(importer, Guid.NewGuid(), conflicting));
        Assert.Equal(evidence, await CaptureAsync(factory, _sourceA));

        clock.Advance(TimeSpan.FromMinutes(1));
        named[1] = named[1] with { DisplayName = "Инженерная служба" };
        var renamed = ExportFor(_sourceA, 3, clock.GetUtcNow(), [employee], named, groups);
        Assert.Equal(4, await ApplyAsync(importer, Guid.NewGuid(), renamed));
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Set<OrganizationRecord>().SingleAsync(o => o.Id == _sourceA.Organization.Value);
            var restored = EfOrganizationDirectory.Restore(row);
            Assert.Equal(named[1].DisplayName, Assert.Single(restored.Departments, d => d.Id == named[1].Id).DisplayName);
        }
        var after = Assert.IsType<OrganizationMember>(await repository.ResolveAsync(session));
        Assert.Equal(prior.Department, after.Department);
        Assert.Equal(prior.DepartmentGeneration, after.DepartmentGeneration);
        Assert.Equal(prior.Generation, after.Generation);
        Assert.Equal(prior.GroupGenerations.OrderBy(e => e.Key), after.GroupGenerations.OrderBy(e => e.Key));
        Assert.Equal(prior.Administrator, after.Administrator);
        await AssertPersonalAccountAsync(factory);
    });

    [Fact]
    public void GroupIdentityIsScopedToTheOrganizationAndItsConnector()
    {
        // Keep existing assignments readable across upgrades. Expected bytes computed independently
        // with uuid.UUID(bytes=hashlib.sha256(key.encode("utf-8")).digest()[:16]).
        var fixedSource = new DirectorySource(new(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")),
            Guid.Parse("11111111-2222-3333-4444-555555555555"));
        Assert.Equal(Guid.Parse("11f8062e-309d-aee8-2c31-7b19a0f8d666"),
            ScimDirectoryImporter.GroupId(fixedSource, "Кадры / 👥"));

        var id = ScimDirectoryImporter.GroupId(_sourceA, "support");
        Assert.NotEqual(id, ScimDirectoryImporter.GroupId(_sourceA with { Organization = _sourceB.Organization }, "support"));
        Assert.NotEqual(id, ScimDirectoryImporter.GroupId(_sourceA with { Connector = _sourceB.Connector }, "support"));
        Assert.NotEqual(id, ScimDirectoryImporter.GroupId(_sourceA, "Support"));
    }
}
