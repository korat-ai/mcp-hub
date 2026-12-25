using System.Diagnostics;
using System.Text;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    [SkippableFact]
    public Task ActiveDirectoryWriterFixturePreservesObjectIdentityAndDisabledState() => WithPostgresAsync(async factory =>
    {
        // Expected values come from the independent LDAP SDK fixture, not from the .NET reader.
        var anna = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var beatriz = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
        var group = Guid.Parse("fedcba98-7654-3210-abcd-ef0123456789");
        var department = Guid.NewGuid();
        var approval = new AdLdifApproval(Guid.NewGuid(), _sourceA, 1, InitialTime,
            "bb098824bc1e4d06c0fd3909366adf2872a9eeaeef76d13f02b37de472ae2536",
            [new(anna, _employee, true), new(beatriz, _colleague, false)],
            [new("Operación", department, null) { DisplayName = "Operación" }], [new(group, 2)], []);
        var source = new AdLdifExportSource(_sourceA, _ => Task.FromResult<AdLdifApproval?>(approval),
            (_, _) => Task.FromResult(typeof(ScimDirectoryImportTests).Assembly
                .GetManifestResourceStream("DirectoryFixture.approved-ad.ldif")!));
        var export = Assert.IsType<ApprovedDirectoryExport>(await source.ReadAsync(_sourceA, default));
        Assert.Equal(approval.OperationId, export.OperationId);
        Assert.Equal(InitialTime, export.Manifest.ObservedAt);
        Assert.Equal("Operación", Assert.Single(export.Manifest.Departments).DisplayName);
        Assert.Equal(new[] { anna.ToString("D"), beatriz.ToString("D") },
            Assert.Single(ScimPageReader.ReadGroups(export.GroupPages, default)).Members);
        foreach (var page in export.UserPages.Concat(export.GroupPages))
        {
            var text = Encoding.UTF8.GetString(page.Span);
            Assert.DoesNotContain("DC=example", text);
            Assert.DoesNotContain("Beatriz", text);
            Assert.DoesNotContain("Anna", text);
        }

        var directory = new EfOrganizationDirectory(factory, new Clock(InitialTime));
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(directory, _sourceA, _ownerA);
        Assert.Equal(2, await importer.ApplyAsync(export.OperationId, export.Manifest, export.UserPages, export.GroupPages));
        var session = Assert.IsType<OrganizationSession>(await directory.SignInAsync(_sourceA.Organization, _employee));
        var member = Assert.IsType<OrganizationMember>(await directory.ResolveAsync(session));
        Assert.Equal(anna.ToString("D"), member.ObjectId);
        Assert.Equal(department, member.Department);
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Set<OrganizationRecord>().SingleAsync(o => o.Id == _sourceA.Organization.Value);
            Assert.Equal("Operación", Assert.Single(EfOrganizationDirectory.Restore(row).Departments).DisplayName);
        }
        Assert.Equal(ScimDirectoryImporter.GroupId(_sourceA, group.ToString("D")), Assert.Single(member.GroupGenerations).Key);
        Assert.False(member.Administrator);
        Assert.Null(await directory.SignInAsync(_sourceA.Organization, _colleague));
        Assert.Equal(MembershipStatus.Suspended, (await ReadStoredAdMemberAsync(factory, _sourceA, _colleague)).Status);
        await AssertPersonalAccountAsync(factory);
    });

    [Fact]
    public async Task ActiveDirectoryRequiresApprovalBeforeReadingAndDisposesShortReads()
    {
        var user = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,DC=example,DC=test", null);
        var fixture = AdRead(_sourceA, 1, InitialTime, [user], [], []);
        AdLdifApproval? next = null;
        var pollCount = 0;
        var opened = new List<FragmentedExport>();
        using var stop = new CancellationTokenSource();
        var source = new AdLdifExportSource(_sourceA,
            _ => { pollCount++; return Task.FromResult(next); },
            (approval, _) =>
            {
                Assert.Same(next, approval);
                var stream = new FragmentedExport(fixture.Bytes, opened.Count == 1 ? stop : null);
                opened.Add(stream);
                return Task.FromResult<Stream>(stream);
            });

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(_sourceB, default));
        Assert.Equal(0, pollCount);
        Assert.Null(await source.ReadAsync(_sourceA, default));
        foreach (var invalid in new[]
        {
            fixture.Approval with { Source = _sourceB }, fixture.Approval with { OperationId = Guid.Empty },
            fixture.Approval with { Revision = 0 }, fixture.Approval with { ObservedAt = default },
            fixture.Approval with { ContentSha256 = new string('z', 64) }, fixture.Approval with { Accounts = default }
        })
        {
            next = invalid;
            await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(_sourceA, default));
        }
        Assert.Empty(opened);
        next = fixture.Approval;
        var result = Assert.IsType<ApprovedDirectoryExport>(await source.ReadAsync(_sourceA, default));
        Assert.Single(ScimPageReader.ReadUsers(result.UserPages, default));
        Assert.Empty(ScimPageReader.ReadGroups(result.GroupPages, default));
        Assert.False(Assert.Single(opened).CanRead);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(_sourceA, stop.Token));
        Assert.Equal(2, opened.Count);
        Assert.False(opened[1].CanRead);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(_sourceA, stop.Token));
        Assert.Equal(2, opened.Count);
    }

    private sealed class FragmentedExport(byte[] bytes, CancellationTokenSource? interrupt)
        : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var result = base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], ct);
            interrupt?.Cancel();
            return result;
        }
    }

    [Fact]
    public async Task ActiveDirectoryProducerErrorsDoNotExposeProviderDetails()
    {
        const string marker = "synthetic-producer-marker";
        var user = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,DC=example,DC=test", null);
        var fixture = AdRead(_sourceA, 1, InitialTime, [user], [], []);
        Task<AdLdifApproval?> Next(CancellationToken _) => Task.FromResult<AdLdifApproval?>(fixture.Approval);
        Task<Stream> Open(AdLdifApproval _, CancellationToken ct) => throw new IOException(marker);
        var stream = new FailedRead(marker);
        var closing = new FailedClose(fixture.Bytes, marker);
        foreach (var source in new[]
        {
            new AdLdifExportSource(_sourceA, _ => throw new IOException(marker), Open),
            new AdLdifExportSource(_sourceA, Next, Open),
            new AdLdifExportSource(_sourceA, Next, (_, _) => Task.FromResult<Stream>(stream)),
            new AdLdifExportSource(_sourceA, Next, (_, _) => Task.FromResult<Stream>(closing))
        })
        {
            var error = await Assert.ThrowsAsync<IOException>(() => source.ReadAsync(_sourceA, default));
            Assert.DoesNotContain(marker, error.ToString());
            Assert.Null(error.InnerException);
        }
        Assert.False(stream.CanRead);
        Assert.False(closing.CanRead);
        var invalid = new AdLdifExportSource(_sourceA, Next, (_, _) => throw new InvalidDataException(marker));
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => invalid.ReadAsync(_sourceA, default));
        Assert.DoesNotContain(marker, failure.ToString());
        using var stop = new CancellationTokenSource();
        var interrupted = new AdLdifExportSource(_sourceA, Next, (_, _) =>
        {
            stop.Cancel();
            throw new IOException(marker);
        });
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.ReadAsync(_sourceA, stop.Token));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        Assert.DoesNotContain(marker, canceled.ToString());
    }

    private sealed class FailedRead(string message) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException<int>(new IOException(message));
    }

    private sealed class FailedClose(byte[] bytes, string message) : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            throw new IOException(message);
        }
    }

    [SkippableFact]
    public Task ActiveDirectoryEmptySnapshotNeedsExplicitRemovalOfEveryKnownPerson() => WithPostgresAsync(async factory =>
    {
        var clock = new Clock(InitialTime);
        var directory = new EfOrganizationDirectory(factory, clock);
        await SeedAccountsAsync(factory);
        var importer = await CreateAsync(directory, _sourceA, _ownerA);
        var a = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,DC=example,DC=test", null);
        var b = new AdUser(Guid.NewGuid(), _colleague, "CN=Ben,DC=example,DC=test", null, Active: false);
        var initial = AdRead(_sourceA, 1, InitialTime, [a, b], [], []);
        Assert.Equal(2, await ApplyAdReadAsync(importer, initial));
        var before = await CaptureAsync(factory, _sourceA);
        var session = Assert.IsType<OrganizationSession>(await directory.SignInAsync(_sourceA.Organization, _employee));
        clock.Advance(TimeSpan.FromMinutes(1));
        var bytes = "version: 1\n"u8.ToArray();
        var approval = new AdLdifApproval(Guid.NewGuid(), _sourceA, 2, clock.GetUtcNow(), AdDigest(bytes), [], [], [], []);
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAdReadAsync(importer, new(approval, bytes)));
        var partial = approval with { RemovedObjectGuids = [a.ObjectGuid] };
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAdReadAsync(importer, new(partial, bytes)));
        Assert.Equal(before, await CaptureAsync(factory, _sourceA));
        Assert.NotNull(await directory.ResolveAsync(session));

        // Remove just Anna in an intervening observation. Ben is still managed while suspended.
        var remaining = AdRead(_sourceA, 2, clock.GetUtcNow(), [b], [], [], [a.ObjectGuid]);
        Assert.Equal(3, await ApplyAdReadAsync(importer, remaining));
        Assert.Null(await directory.ResolveAsync(session));
        var afterRemoval = await CaptureAsync(factory, _sourceA);
        clock.Advance(TimeSpan.FromMinutes(1));
        var excess = approval with
        {
            OperationId = Guid.NewGuid(), Revision = 3, ObservedAt = clock.GetUtcNow(),
            RemovedObjectGuids = [a.ObjectGuid, b.ObjectGuid]
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAdReadAsync(importer, new(excess, bytes)));
        Assert.Equal(afterRemoval, await CaptureAsync(factory, _sourceA));
        var complete = excess with { RemovedObjectGuids = [b.ObjectGuid] };
        Assert.Equal(4, await ApplyAdReadAsync(importer, new(complete, bytes)));
        var empty = await CaptureAsync(factory, _sourceA);
        Assert.Equal(4, await ApplyAdReadAsync(importer, new(complete, bytes)));
        var unapproved = approval with { OperationId = Guid.NewGuid(), Revision = 4, ObservedAt = clock.GetUtcNow() };
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAdReadAsync(importer, new(unapproved, bytes)));
        Assert.Equal(empty, await CaptureAsync(factory, _sourceA));
        Assert.Equal(MembershipStatus.Removed, (await ReadStoredAdMemberAsync(factory, _sourceA, _employee)).Status);
        Assert.Equal(MembershipStatus.Removed, (await ReadStoredAdMemberAsync(factory, _sourceA, _colleague)).Status);
        Assert.NotNull(await directory.SignInAsync(_sourceA.Organization, _ownerA));
        await AssertPersonalAccountAsync(factory);
    });

    [Fact]
    public async Task ActiveDirectoryStopsAtTheFirstUnapprovedByteOverTheStreamLimit()
    {
        var user = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,DC=example,DC=test", null);
        var fixture = AdRead(_sourceA, 1, InitialTime, [user], [], []);
        var stream = new LongExport();
        var source = new AdLdifExportSource(_sourceA, _ => Task.FromResult<AdLdifApproval?>(fixture.Approval),
            (_, _) => Task.FromResult<Stream>(stream));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(_sourceA, default));
        Assert.Equal(64 * 1024 * 1024 + 1, stream.Delivered);
        Assert.False(stream.CanRead);
    }

    private sealed class LongExport : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public int Delivered { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Assert.InRange(buffer.Length, 1, 64 * 1024 * 1024 + 1 - Delivered);
            buffer.Span.Fill((byte)' ');
            Delivered += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    [Fact]
    public async Task ActiveDirectoryRejectsAmbiguousLinksAndIncompleteMemberships()
    {
        var a = new AdUser(Guid.NewGuid(), _employee, "CN=Anna,DC=example,DC=test", null);
        var b = new AdUser(Guid.NewGuid(), _colleague, "CN=Bea,DC=example,DC=test", null);
        var group = new AdGroup(Guid.NewGuid(), "Read", [a.Dn, b.Dn]);
        var valid = AdRead(_sourceA, 1, InitialTime, [a, b], [], [group]);
        var one = AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Members = [a.Dn] }]);
        foreach (var invalid in new[]
        {
            AdRead(_sourceA, 1, InitialTime, [a, b with { Dn = a.Dn.ToUpperInvariant() }], [], []),
            AdRead(_sourceA, 1, InitialTime, [a, b with { Dn = @"CN=\41nna,DC=example,DC=test" }], [], []),
            AdRead(_sourceA, 1, InitialTime, [a, b with { ObjectGuid = a.ObjectGuid }], [], [group]),
            AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Members = [a.Dn, a.Dn] }]),
            AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Members = ["CN=Read,OU=Groups,DC=example,DC=test"] }]),
            AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Members = [a.Dn.ToUpperInvariant()] }]),
            valid with { Approval = valid.Approval with { RemovedObjectGuids = [a.ObjectGuid] } },
            valid with { Approval = valid.Approval with { Accounts = [valid.Approval.Accounts[0], valid.Approval.Accounts[0]] } },
            // Same group and count, different member. Only the frozen bytes can distinguish the reads.
            one with { Bytes = AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Members = [b.Dn] }]).Bytes },
            valid with { Bytes = AdRead(_sourceA, 1, InitialTime, [a, b], [], [group with { Name = "Write" }]).Bytes }
        })
        {
            var source = new AdLdifExportSource(_sourceA, _ => Task.FromResult<AdLdifApproval?>(invalid.Approval),
                (_, _) => Task.FromResult<Stream>(new MemoryStream(invalid.Bytes, writable: false)));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(_sourceA, default));
            Assert.DoesNotContain("Anna", error.Message);
        }
    }

    [SkippableFact]
    public Task ActiveDirectoryTwentyThousandPeopleAndLargeDirectGroups() => WithPostgresAsync(async factory =>
    {
        const int count = 20_000;
        var users = Enumerable.Range(0, count).Select(i => new AdUser(Guid.NewGuid(),
            new LinkedIdentity(UserId.New(), Issuer, $"ad-person-{i}"), $"CN=Person{i},DC=example,DC=test", "engineering")).ToArray();
        var dns = users.Select(u => u.Dn).ToArray();
        var groups = Enumerable.Range(0, 3).Select(i => new AdGroup(Guid.NewGuid(), $"Team{i}", dns)).ToArray();
        var departments = DepartmentTree();
        var input = AdRead(_sourceA, 1, InitialTime, users, departments, groups);
        var directory = new EfOrganizationDirectory(factory, new Clock(InitialTime));
        await SeedAccountsAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            db.Users.AddRange(users.Select(person => new User
            {
                Id = person.Identity.User, Status = UserStatus.Active, CreatedAt = InitialTime, IsAdmin = false,
                PrimaryEmail = person.Identity.Subject + "@example.invalid"
            }));
            await db.SaveChangesAsync();
        }
        var importer = await CreateAsync(directory, _sourceA, _ownerA);
        var source = new AdLdifExportSource(_sourceA, _ => Task.FromResult<AdLdifApproval?>(input.Approval),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(input.Bytes, writable: false)));
        var timer = Stopwatch.StartNew();
        var export = Assert.IsType<ApprovedDirectoryExport>(await source.ReadAsync(_sourceA, default));
        var convertMs = timer.ElapsedMilliseconds;
        Assert.True(export.UserPages.Count > 1 && export.GroupPages.Count > 1);
        Assert.Equal(2, await importer.ApplyAsync(export.OperationId, export.Manifest, export.UserPages, export.GroupPages));
        timer.Stop();
        scaleOutput.WriteLine($"AD users={count} groups={groups.Length} bytes={input.Bytes.Length} convertMs={convertMs} importMs={timer.ElapsedMilliseconds}");
        await using var verify = factory.CreateDbContext();
        var row = await verify.Set<OrganizationRecord>().AsNoTracking().Include(x => x.Members)
            .SingleAsync(x => x.Id == _sourceA.Organization.Value);
        var stored = EfOrganizationDirectory.Restore(row);
        Assert.Equal(count + 1, stored.Members.Count);
        var expected = groups.Select(g => ScimDirectoryImporter.GroupId(_sourceA, g.ObjectGuid.ToString("D"))).Order().ToArray();
        foreach (var person in users)
        {
            var member = stored.Members[person.Identity.User];
            Assert.True(member.IsActive && !member.Administrator);
            Assert.Equal(person.ObjectGuid.ToString("D"), member.ObjectId);
            Assert.Equal(departments[1].Id, member.Department);
            Assert.Equal(expected, member.GroupGenerations.Keys.Order());
        }
    });
}
