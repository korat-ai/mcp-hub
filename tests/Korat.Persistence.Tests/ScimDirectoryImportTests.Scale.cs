using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests(ITestOutputHelper scaleOutput)
{
    [SkippableFact]
    public Task Postgres_TwentyThousandEmployeesMoveWithoutDuplicatingAccounts() => WithPostgresAsync(async factory =>
    {
        const int count = 20_000;
        const int pageSize = 500;
        const int teams = 100;
        const string issuer = "https://directory.example.invalid";
        const string enterprise = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";
        var source = new DirectorySource(OrganizationId.New(), Guid.NewGuid());
        var config = new DirectoryConfiguration(source, issuer, TimeSpan.FromHours(1));
        var owner = new LinkedIdentity(UserId.New(), issuer, "local-owner");
        var links = Enumerable.Range(0, count).Select(i =>
            new ScimAccountLink($"e{i}", new LinkedIdentity(UserId.New(), issuer, $"subject-{i}"))).ToImmutableArray();
        var departments = Enumerable.Range(0, teams)
            .Select(i => new ScimDepartment($"d{i}", Guid.NewGuid(), null)).ToImmutableArray();
        var groupIds = Enumerable.Range(0, teams).Select(i => $"g{i}").ToImmutableArray();
        var now = DateTimeOffset.UtcNow;
        await using (var db = factory.CreateDbContext())
        {
            db.Users.AddRange(links.Select(a => a.Identity).Append(owner).Select(person => new User
            {
                Id = person.User, Status = UserStatus.Active, CreatedAt = now, IsAdmin = false,
                PrimaryEmail = person.Subject + "@example.invalid"
            }));
            await db.SaveChangesAsync();
        }

        var directory = new EfOrganizationDirectory(factory, TimeProvider.System);
        await directory.CreateAsync(Guid.NewGuid(), config, owner);
        var importer = new ScimDirectoryImporter(directory, config);
        static ReadOnlyMemory<byte> Page(int start, int total, object[] resources) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
                startIndex = start, totalResults = total, itemsPerPage = resources.Length, Resources = resources
            });
        static string Digest(ReadOnlyMemory<byte> page) => Convert.ToHexString(SHA256.HashData(page.Span));
        async Task<long> Transfer(int shift)
        {
            var pages = Enumerable.Range(0, count).Chunk(pageSize).Select(chunk => Page(chunk[0] + 1, count,
                chunk.Select(i => new Dictionary<string, object>
                {
                    ["schemas"] = new[] { "urn:ietf:params:scim:schemas:core:2.0:User", enterprise },
                    ["id"] = links[i].ObjectId, ["userName"] = $"example-{i}", ["active"] = true,
                    [enterprise] = new { department = departments[(i + shift) % teams].Value }
                }).ToArray<object>())).ToArray();
            var groups = Page(1, teams, Enumerable.Range(0, teams).Select(team => new
            {
                schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:Group" },
                id = groupIds[team], displayName = $"Team {team}",
                members = Enumerable.Range(0, count / teams).Select(j =>
                    new { type = "User", value = links[j * teams + (team - shift + teams) % teams].ObjectId })
            }).ToArray<object>());
            var manifest = new ScimExportManifest(source, shift + 1, DateTimeOffset.UtcNow,
                [.. pages.Select(Digest)], [Digest(groups)], links, departments, groupIds, []);
            var started = Stopwatch.GetTimestamp();
            var revision = await importer.ApplyAsync(Guid.NewGuid(), manifest, pages, [groups]);
            scaleOutput.WriteLine($"Import {shift + 1} users={count} userPages={pages.Length} groups={teams} " +
                $"bytes={pages.Sum(p => p.Length) + groups.Length} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
            return revision;
        }

        Assert.Equal(2, await Transfer(0));
        var original = Assert.IsType<OrganizationSession>(await directory.SignInAsync(source.Organization, links[0].Identity));
        var first = Assert.IsType<OrganizationMember>(await directory.ResolveAsync(original));
        Assert.Equal(departments[0].Id, first.Department);
        Assert.Contains(ScimDirectoryImporter.GroupId(source, groupIds[0]), first.GroupGenerations.Keys);

        Assert.Equal(3, await Transfer(1));
        var moved = Assert.IsType<OrganizationMember>(await directory.ResolveAsync(original));
        Assert.Equal(departments[1].Id, moved.Department);
        Assert.True(moved.DepartmentGeneration > first.DepartmentGeneration);
        await using var verify = factory.CreateDbContext();
        var row = await verify.Set<OrganizationRecord>().AsNoTracking().Include(x => x.Members)
            .SingleAsync(x => x.Id == source.Organization.Value);
        var stored = EfOrganizationDirectory.Restore(row);
        Assert.Equal(count + 1, stored.Members.Count);
        Assert.True(stored.Members[owner.User].Administrator);
        for (var i = 0; i < count; i++)
        {
            var team = (i + 1) % teams;
            var person = stored.Members[links[i].Identity.User];
            Assert.True(person.IsActive);
            Assert.False(person.Administrator);
            Assert.Equal(links[i].ObjectId, person.ObjectId);
            Assert.Equal(departments[team].Id, person.Department);
            var edge = Assert.Single(person.GroupGenerations);
            Assert.Equal(ScimDirectoryImporter.GroupId(source, groupIds[team]), edge.Key);
            Assert.Equal(3, edge.Value);
        }
        Assert.Equal(count + 1, await verify.Users.CountAsync());
        Assert.False(await verify.Grants.AnyAsync());
        Assert.False(await verify.AgentClients.AnyAsync());
        Assert.Equal(2, await verify.Set<DirectoryReceipt>().CountAsync(r => r.InvalidationPending));
    });
}
