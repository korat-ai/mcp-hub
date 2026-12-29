using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [Fact]
    public void MemberCombinedLatestMigrationTargetMatchesSnapshot()
    {
        using var db = new KoratDbContext(new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql().Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var latestId = db.Database.GetMigrations().Last();
        var latest = migrations.CreateMigration(migrations.Migrations[latestId], db.Database.ProviderName!);
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var target = initializer.Initialize(latest.TargetModel, designTime: true).GetRelationalModel();
        var snapshot = initializer.Initialize(migrations.ModelSnapshot!.Model, designTime: true).GetRelationalModel();
        Assert.False(db.GetService<IMigrationsModelDiffer>().HasDifferences(target, snapshot));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [SkippableFact]
    public Task MemberCombinedUpgradePreservesActionHistoryAndSupportsBothFlags() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(ActionHttpMigration);
            Assert.Equal(ActionHttpMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());

            var completed = await ActionTransfer.CreateAsync(db, 'A');
            await completed.PublishAsync(db);
            await completed.ProgressAsync(db, "publication", "skipped");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(completed.Finish(true)));

            var pending = await ActionTransfer.CreateAsync(db, 'B');
            await pending.PublishAsync(db);

            var http = await ReserveCombinedHttpOutputAsync(db);

            // Use the schema known to pre-upgrade writers, deliberately omitting both new flags.
            await InsertCombinedRowsAsync(db, "legacy-server", "legacy-session");

            await db.Database.MigrateAsync();
            Assert.Equal(db.Database.GetMigrations().ToArray(),
                (await db.Database.GetAppliedMigrationsAsync()).ToArray());

            await using var read = factory.CreateDbContext();
            await http.Route.ProgressAsync(read, "http", "invoked");
            await http.Route.ProgressAsync(read, "http", "returned");
            Assert.Equal(1, await read.Database.ExecuteSqlRawAsync(http.Confirm));
            var completedOutput = await read.Set<MemberActionOutput>().SingleAsync(o => o.AttemptId == completed.Start.AttemptId);
            Assert.Equal(completed.Publication, completedOutput.ReservationId);
            Assert.Equal("publication", completedOutput.Stage);
            Assert.Equal("skipped", completedOutput.State);
            Assert.Equal(Now, completedOutput.FinishedAt);
            var completedTransfer = await read.Set<MemberTransferAttempt>().SingleAsync(t => t.AttemptId == completed.Transfer);
            Assert.Equal(completed.Start.AttemptId, completedTransfer.ActionId);
            Assert.Equal(completed.Publication, completedTransfer.PublicationId);
            Assert.True(completedTransfer.Withheld);
            Assert.NotNull(completedTransfer.ActionFinishId);
            Assert.Equal(Now, completedTransfer.FinishedAt);
            Assert.Equal(1, await read.Set<MemberTransferCoverage>()
                .Where(c => c.Handle == completed.Handle).Select(c => c.AttemptCount).SingleAsync());
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(read,
                completed.Start.ActivationId, completed.Start.GrantId, default));

            // The second action still has a pending publication and can finish after the upgrade.
            Assert.True(await MemberActionStart.HasOutstandingForRemovalAsync(read,
                pending.Start.ActivationId, pending.Start.GrantId, default));
            await pending.ProgressAsync(db, "publication", "skipped");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(pending.Finish(true)));
            Assert.False(await MemberActionStart.HasOutstandingForRemovalAsync(read,
                pending.Start.ActivationId, pending.Start.GrantId, default));

            Assert.False(await read.Set<McpServerRecord>().Where(s => s.Id == "legacy-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.False(await read.Set<SessionRecord>().Where(s => s.Id == "legacy-session")
                .Select(s => s.Encrypted).SingleAsync());

            // Old writers must also be able to insert rows after the upgrade.
            await InsertCombinedRowsAsync(db, "rolling-server", "rolling-session");
            Assert.False(await read.Set<McpServerRecord>().Where(s => s.Id == "rolling-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.False(await read.Set<SessionRecord>().Where(s => s.Id == "rolling-session")
                .Select(s => s.Encrypted).SingleAsync());

            var server = await read.Set<McpServerRecord>().SingleAsync(s => s.Id == "legacy-server");
            var session = await read.Set<SessionRecord>().SingleAsync(s => s.Id == "legacy-session");
            server.EncryptedOnly = true;
            session.Encrypted = true;
            await read.SaveChangesAsync();

            await using var check = factory.CreateDbContext();
            Assert.True(await check.Set<McpServerRecord>().Where(s => s.Id == server.Id)
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.True(await check.Set<SessionRecord>().Where(s => s.Id == session.Id)
                .Select(s => s.Encrypted).SingleAsync());
        });

    [SkippableFact]
    public Task MemberCombinedUpgradeAcceptsOldAndNewPublisherRows() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(WithActionCapacity);
            await InsertLegacyPublisherAsync(db, "existing");

            await db.Database.MigrateAsync();
            await InsertLegacyPublisherAsync(db, "rolling");
            var existing = await db.Nodes.SingleAsync(n => n.Id == "existing");
            Assert.Equal("gateway", existing.CurrentGatewayId);
            Assert.Null(existing.PublisherConnectionId);
            existing.PublisherConnectionId = "resumed";
            await db.SaveChangesAsync();

            await using var check = factory.CreateDbContext();
            Assert.Equal("resumed", (await check.Nodes.SingleAsync(n => n.Id == "existing")).PublisherConnectionId);
            Assert.Null((await check.Nodes.SingleAsync(n => n.Id == "rolling")).PublisherConnectionId);
        });

    private static Task InsertLegacyPublisherAsync(KoratDbContext db, string id) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Nodes" ("Id", "SpaceId", "DisplayName", "DeviceFingerprint", "Status",
                "CreatedAt", "UpdatedAt", "CurrentGatewayId")
            VALUES ({id}, 'space', {id}, '', 0, {Now}, {Now}, 'gateway')
            """);

    [SkippableFact]
    public Task MemberCombinedUpgradePreservesExistingOwnerFlagsWhenAddingEarlierEmployeeMigrations() =>
        CheckEarlierEmployeeMigrationsAsync(hasPublisherConnection: false);

    [SkippableFact]
    public Task MemberCombinedUpgradePreservesExistingPublisherWhenAddingEarlierEmployeeMigrations() =>
        CheckEarlierEmployeeMigrationsAsync(hasPublisherConnection: true);

    private static Task CheckEarlierEmployeeMigrationsAsync(bool hasPublisherConnection) =>
        WithPostgresAsync(async factory =>
        {
            const string common = "20261215175826_AddMemberHttpExecutions";
            const string publisher = "20261229205118_AddPublisherConnection";
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(common);
            var migrations = db.Database.GetMigrations().ToList();

            // These releases reached the owner schema without the intervening employee
            // changes. Replay only the corresponding EF scripts and history entries.
            var migrator = db.GetService<IMigrator>();
            await db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(ActionHttpMigration,
                BeforeActionCapacity, MigrationsSqlGenerationOptions.NoTransactions));
            var expected = migrations.TakeWhile(id => id != common).Append(common).Append(BeforeActionCapacity);
            if (hasPublisherConnection)
            {
                await db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(WithActionCapacity,
                    publisher, MigrationsSqlGenerationOptions.NoTransactions));
                expected = expected.Append(publisher);
                await InsertLegacyPublisherAsync(db, "existing");
                Assert.Equal(1, await db.Nodes.Where(n => n.Id == "existing")
                    .ExecuteUpdateAsync(s => s.SetProperty(n => n.PublisherConnectionId, "active")));
            }
            Assert.Equal(expected, await db.Database.GetAppliedMigrationsAsync());
            await InsertCombinedRowsAsync(db, "existing-server", "existing-session");
            await db.Set<McpServerRecord>().Where(s => s.Id == "existing-server")
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.EncryptedOnly, true));
            await db.Set<SessionRecord>().Where(s => s.Id == "existing-session")
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.Encrypted, true));

            await db.Database.MigrateAsync();
            await using var check = factory.CreateDbContext();
            Assert.Equal(migrations, (await check.Database.GetAppliedMigrationsAsync()).ToList());
            if (hasPublisherConnection)
            {
                var node = await check.Nodes.SingleAsync(n => n.Id == "existing");
                Assert.Equal("gateway", node.CurrentGatewayId);
                Assert.Equal("active", node.PublisherConnectionId);
            }
            Assert.True(await check.Set<McpServerRecord>().Where(s => s.Id == "existing-server")
                .Select(s => s.EncryptedOnly).SingleAsync());
            Assert.True(await check.Set<SessionRecord>().Where(s => s.Id == "existing-session")
                .Select(s => s.Encrypted).SingleAsync());
            var http = await ReserveCombinedHttpOutputAsync(check);
            Assert.True(await check.Set<MemberActionOutput>().AnyAsync(row =>
                row.ReservationId == http.WriteId && row.Stage == "http" && row.State == "pending"));
        });

    private static async Task<HttpOutput> ReserveCombinedHttpOutputAsync(KoratDbContext db)
    {
        var route = await ActionTransfer.CreateAsync(db, 'C');
        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("local")));
        await route.ProgressAsync(db, "local", "invoked");
        await route.ProgressAsync(db, "local", "returned");
        var http = new HttpOutput(route, Guid.NewGuid());
        await http.ReserveAsync(db);
        return http;
    }

    private static async Task InsertCombinedRowsAsync(KoratDbContext db, string serverId, string sessionId)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "McpServers" ("Id", "SpaceId", "DisplayName", "PublisherNodeId", "Transport",
                "LaunchCommand", "LaunchArguments", "Status", "CreatedAt", "UpdatedAt")
            VALUES ({serverId}, 'space', {serverId}, 'publisher', 'Stdio', 'fixture', '', 0, {Now}, {Now});
            INSERT INTO "Sessions" ("Id", "SpaceId", "GrantId", "AgentClientId", "McpServerId",
                "ClientNodeId", "PublisherNodeId", "HomeGatewayId", "Status", "StartedAt",
                "BytesClientToServer", "BytesServerToClient", "LargeTransferWarning", "AgentConnectionId")
            VALUES ({sessionId}, 'space', 'grant', 'consumer', {serverId},
                'client', 'publisher', 'gateway', 'Active', {Now}, 0, 0, FALSE, 'connection');
            """);
    }
}
