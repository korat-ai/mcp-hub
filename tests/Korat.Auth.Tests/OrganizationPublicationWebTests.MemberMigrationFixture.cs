using Korat.Persistence;
using Korat.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string OwnerFlagsMigration = "20261227134743_AddEncryptedConnections";

    // These tests vary the employee schema while running today's publication
    // and session code. Keep its independent owner columns available, using
    // the migration's own DDL without advancing employee migration history.
    private static async Task AddOwnerColumnsForMemberFixtureAsync(KoratDbContext db)
    {
        var before = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.DoesNotContain(OwnerFlagsMigration, before);
        var migration = new AddEncryptedConnections();
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations))
            await db.Database.ExecuteSqlRawAsync(command.CommandText);
        Assert.Equal(before, await db.Database.GetAppliedMigrationsAsync());
    }

    private static async Task UpgradeMemberFixtureAsync(KoratDbContext db, CancellationToken ct = default)
    {
        // Return to the exact historical shape before exercising the full
        // upgrade. No test with non-default owner state may discard that state.
        Assert.DoesNotContain(OwnerFlagsMigration, await db.Database.GetAppliedMigrationsAsync(ct));
        Assert.False(await db.McpServers.AnyAsync(s => s.EncryptedOnly, ct));
        Assert.False(await db.Sessions.AnyAsync(s => s.Encrypted, ct));
        var migration = new AddEncryptedConnections();
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.DownOperations))
            await db.Database.ExecuteSqlRawAsync(command.CommandText, ct);
        await db.Database.MigrateAsync(ct);
        Assert.Contains(OwnerFlagsMigration, await db.Database.GetAppliedMigrationsAsync(ct));
    }
}
