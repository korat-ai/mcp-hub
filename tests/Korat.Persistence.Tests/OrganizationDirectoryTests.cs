using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Korat.Persistence.Tests;

public sealed class OrganizationDirectoryTests
{
    private const string Issuer = "https://sso.invalid";
    private readonly LinkedIdentity _owner = new(UserId.New(), Issuer, "owner");
    private readonly LinkedIdentity _member = new(UserId.New(), Issuer, "employee");
    private readonly DirectorySource _a = new(OrganizationId.New(), Guid.NewGuid());
    private readonly DirectorySource _b = new(OrganizationId.New(), Guid.NewGuid());
    private readonly Guid _group = Guid.NewGuid();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private ReconcileDirectory Snapshot(DirectorySource source, long revision) =>
        new(source, revision, _now, [], [new(source.Organization, _group, "engineering")],
            [new(source, revision, 1, 1, [new("employee-1", _member, null, [_group], true)])]);

    private async Task SeedPersonalAccountAsync(IDbContextFactory<KoratDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        foreach (var identity in new[] { _owner, _member })
            db.Users.Add(new User
            {
                Id = identity.User, CreatedAt = _now, Status = UserStatus.Active, IsAdmin = false,
                PrimaryEmail = identity.Subject + "@example.invalid"
            });
        db.Spaces.Add(new SpaceRecord
        {
            Id = "personal", OwnerUserId = _member.User.ToString(), DisplayName = "Private",
            IsDefault = true, CreatedAt = _now, UpdatedAt = _now
        });
        db.SpaceMembers.Add(new SpaceMemberRecord
            { SpaceId = "personal", UserId = _member.User.ToString(), Role = SpaceMemberRole.Owner, JoinedAt = _now });
        await db.SaveChangesAsync();
    }

    private async Task AssertPersonalAccountAsync(IDbContextFactory<KoratDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        var personal = await new EfMetadataRepository(factory).GetSpaceAsync(new("personal"));
        Assert.Equal(_member.User, personal!.OwnerUserId);
        var account = await db.Users.SingleAsync(u => u.Id == _member.User);
        Assert.Equal(UserStatus.Active, account.Status);
        Assert.False(account.IsAdmin);
        var space = await db.Spaces.SingleAsync();
        Assert.Equal("personal", space.Id);
        Assert.True(space.IsDefault);
        Assert.Equal(_member.User.ToString(), space.OwnerUserId);
        var owner = await db.SpaceMembers.SingleAsync();
        Assert.Equal(space.Id, owner.SpaceId);
        Assert.Equal(space.OwnerUserId, owner.UserId);
        Assert.Equal(SpaceMemberRole.Owner, owner.Role);
        Assert.False(await db.Grants.AnyAsync());
        Assert.False(await db.AgentClients.AnyAsync());
    }

    private async Task ExerciseAsync(IDbContextFactory<KoratDbContext> factory)
    {
        var repository = new EfOrganizationDirectory(factory, TimeProvider.System);
        foreach (var source in new[] { _a, _b })
        {
            var config = new DirectoryConfiguration(source, Issuer, TimeSpan.FromHours(1));
            var create = Guid.NewGuid();
            Assert.Equal(1, await repository.CreateAsync(create, config, _owner));
            Assert.Equal(1, await repository.CreateAsync(create, config, _owner));
            Assert.Equal(2, await repository.ApplyAsync(Guid.NewGuid(), Snapshot(source, 1)));
        }
        var before = (await repository.SignInAsync(_a.Organization, _member))!;
        var other = (await repository.SignInAsync(_b.Organization, _member))!;
        var owner = (await repository.SignInAsync(_a.Organization, _owner))!;
        Assert.NotNull(before);
        Assert.NotNull(other);
        Assert.Null(await repository.SignInAsync(_a.Organization, _member with { Subject = "owner" }));
        Assert.Single((await repository.ResolveAsync(before))!.GroupGenerations);
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> DeliverAfterAwait(OrganizationSession session)
        {
            await response.Task;
            return await repository.ResolveAsync(session) is not null;
        }
        // The successful ResolveAsync above admitted this synthetic delivery.
        var delivery = DeliverAfterAwait(before);
        Assert.False(delivery.IsCompleted);
        var operation = Guid.NewGuid();
        var suspension = new SuspendDirectoryObject(_a, 3, "employee-1");
        Assert.Equal(3, await repository.ApplyAsync(operation, suspension));
        response.SetResult();
        Assert.False(await delivery);
        var restarted = new EfOrganizationDirectory(factory, TimeProvider.System);
        Assert.Null(await restarted.ResolveAsync(before));
        Assert.NotNull(await restarted.ResolveAsync(other));
        Assert.NotNull(await restarted.ResolveAsync(owner));
        Assert.Equal(3, await restarted.ApplyAsync(operation, suspension));
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.ApplyAsync(operation, Snapshot(_a, 4)));
        Assert.Equal(4, await restarted.ApplyAsync(Guid.NewGuid(), Snapshot(_a, 2)));
        Assert.Null(await restarted.SignInAsync(_a.Organization, _member));
        Assert.Equal(5, await restarted.ApplyAsync(Guid.NewGuid(), Snapshot(_a, 4)));
        Assert.NotNull(await restarted.SignInAsync(_a.Organization, _member));
        Assert.Null(await restarted.ResolveAsync(before));
        Assert.Equal(3, await restarted.ApplyAsync(operation, suspension));
        var pending = await restarted.PendingAsync(_a.Organization);
        Assert.Equal(new long[] { 2, 3, 4, 5 }, pending.Select(p => p.PolicyRevision));
        var work = pending.Single(p => p.OperationId == operation);
        await restarted.AcknowledgeAsync(work);
        await restarted.AcknowledgeAsync(work);
        Assert.DoesNotContain(work, await repository.PendingAsync(_a.Organization));
        Assert.Single(await repository.PendingAsync(_b.Organization));
        var replacement = new LinkedIdentity(UserId.New(), Issuer, "replacement");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new User
            {
                Id = replacement.User, CreatedAt = _now, Status = UserStatus.Active, IsAdmin = false,
                PrimaryEmail = "replacement@example.invalid"
            });
            await db.SaveChangesAsync();
        }
        await restarted.ApplyAsync(Guid.NewGuid(), new TransferLocalAdministration(owner, replacement));
        Assert.Null(await repository.ResolveAsync(owner));
        var transferred = await repository.SignInAsync(_a.Organization, replacement);
        Assert.True((await repository.ResolveAsync(transferred!))!.Administrator);
        Assert.Null(await repository.SignInAsync(_b.Organization, replacement));
        await AssertPersonalAccountAsync(factory);
    }

    [Fact]
    public async Task FreshReaderFencesOldSessionDespitePendingInvalidationAndRejoin()
    {
        using var fixture = new PersistenceTestFixture();
        var factory = fixture.CreateFactory();
        await SeedPersonalAccountAsync(factory);
        await ExerciseAsync(factory);
    }

    [SkippableFact]
    public async Task Postgres_MigrationRollbackAndConcurrentWritesPreservePersonalOwner()
    {
        PostgreSqlContainer? container = null;
        string connection;
        // An explicitly supplied local socket is useful on development machines without Docker.
        // Always create a new, randomly named database. Never migrate the supplied default database.
        if (Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES_SOCKET") is { } socket)
        {
            Assert.True(Path.IsPathFullyQualified(socket));
            connection = new NpgsqlConnectionStringBuilder
                { Host = socket, Database = "postgres", Username = Environment.UserName, Pooling = false }.ConnectionString;
        }
        else
        {
            try
            {
                container = new PostgreSqlBuilder("postgres:16-alpine").Build();
                await container.StartAsync();
            }
            catch (Exception ex)
            {
                if (container != null) await container.DisposeAsync();
                Skip.If(true, $"Docker unavailable ({ex.GetType().Name})");
                return;
            }
            connection = container.GetConnectionString();
        }

        await using var cleanup = container;
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        var name = "directory_" + Guid.NewGuid().ToString("N");
        await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(
                new NpgsqlConnectionStringBuilder(connection) { Database = name, Pooling = false }.ConnectionString).Options;
            var factory = new Factory(options);
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            const string baseline = "20260803135012_AddMcpServerPreviousDefinition";
            await migrator.MigrateAsync(baseline);
            await SeedPersonalAccountAsync(factory);
            await AssertPersonalAccountAsync(factory);
            await migrator.MigrateAsync("20261214061447_AddOrganizationDirectory");
            await ExerciseAsync(factory);
            await VerifyTransactionsAsync(factory);
            await migrator.MigrateAsync(baseline);
            await AssertPersonalAccountAsync(factory);
            Assert.Equal(baseline, (await db.Database.GetAppliedMigrationsAsync()).Last());
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        }
    }

    private async Task VerifyTransactionsAsync(Factory factory)
    {
        var repo = new EfOrganizationDirectory(factory, TimeProvider.System);
        var operation = Guid.NewGuid();
        var invalid = Snapshot(_a, 5) with { Pages = [new(_a, 5, 1, 1,
            [new("missing", new(UserId.New(), Issuer, "missing"), null, [], true)])] };
        await Assert.ThrowsAsync<DbUpdateException>(() => repo.ApplyAsync(operation, invalid));
        Assert.NotNull(await repo.SignInAsync(_a.Organization, _member));
        Assert.DoesNotContain(await repo.PendingAsync(_a.Organization), x => x.OperationId == operation);
        var suspend = new SuspendDirectoryObject(_a, 8, "employee-1");
        var duplicate = Guid.NewGuid();
        await Task.WhenAll(repo.ApplyAsync(duplicate, suspend), repo.ApplyAsync(duplicate, suspend),
            repo.ApplyAsync(Guid.NewGuid(), Snapshot(_a, 7)));
        Assert.Null(await repo.SignInAsync(_a.Organization, _member));
        Assert.Single(await repo.PendingAsync(_a.Organization), x => x.OperationId == duplicate);
        Assert.NotNull(await repo.SignInAsync(_b.Organization, _member));
    }

    private sealed class Factory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
    }
}
