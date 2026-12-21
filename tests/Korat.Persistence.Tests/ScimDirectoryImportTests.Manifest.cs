using System.Collections.Immutable;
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
