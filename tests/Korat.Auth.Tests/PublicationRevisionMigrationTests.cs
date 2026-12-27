using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;

namespace Korat.Auth.Tests;

public sealed class PublicationRevisionMigrationTests
{
    private const string Prior = "20261214071153_AddOrganizationSharing";
    private const string Insert = """
        INSERT INTO "McpServers"
            ("Id", "SpaceId", "PublisherNodeId", "DisplayName", "Transport", "LaunchCommand",
             "LaunchArguments", "Status", "CreatedAt", "UpdatedAt")
        VALUES ('one', 'space', 'node', 'Sample', 'Stdio', 'fixture', 'initial', 0, now(), now())
        """;

    private static KoratDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(connection).Options);

    [Fact]
    public Task UpgradeAndRollbackKeepDefinitionsAndInvalidatePreviouslyObservedVersions() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var db = Context(connection);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Prior);
            await db.Database.ExecuteSqlRawAsync(Insert);
            var before = await db.Database.SqlQueryRaw<string>("""SELECT row_to_json(s)::text FROM "McpServers" s""")
                .ToListAsync();

            await migrator.MigrateAsync();
            var original = await PublicationSourceReader.ReadAsync(db, new("space"), new("one"));
            Assert.NotNull(original);
            Assert.Equal("initial", original.Server.LaunchArguments);
            await migrator.MigrateAsync(Prior);
            var after = await db.Database.SqlQueryRaw<string>("""SELECT row_to_json(s)::text FROM "McpServers" s""")
                .ToListAsync();
            Assert.Equal(before, after);
            await migrator.MigrateAsync();
            var recreated = await PublicationSourceReader.ReadAsync(db, new("space"), new("one"));
            Assert.NotNull(recreated);
            Assert.NotEqual(original.Revision, recreated.Revision);
        });

    [Fact]
    public Task SchemaWithoutGenerationCannotSupplyAReviewSource() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var db = Context(connection);
            // EnsureCreated deliberately lacks the migration's database trigger.
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync(Insert);
            Assert.Null(await PublicationSourceReader.ReadAsync(db, new("space"), new("one")));
        });

    [Fact]
    public Task DecisionHoldsTheExpectedSourceUntilCommitAndRejectsStaleReads() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync(Insert);
            var source = await PublicationSourceReader.ReadAsync(db, new("space"), new("one"));
            Assert.NotNull(source);
            Task<PublicationSourceSnapshot?> Pin() => PublicationSourceReader.ReadForDecisionAsync(
                db, source.Server.SpaceId, source.Server.Id, source.Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(Pin);

            await using var writer = Context(connection);
            await using (var decision = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(source.Revision, (await Pin())?.Revision);
                var busy = await Assert.ThrowsAsync<PostgresException>(() =>
                    writer.Database.ExecuteSqlRawAsync("""
                        SELECT "Id" FROM "McpServers" WHERE "Id" = 'one' FOR NO KEY UPDATE NOWAIT
                        """));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, busy.SqlState);
                await decision.CommitAsync();
            }
            await writer.Database.ExecuteSqlRawAsync("""
                UPDATE "McpServers" SET "LaunchArguments" = 'changed' WHERE "Id" = 'one'
                """);
            await using var next = await db.Database.BeginTransactionAsync();
            Assert.Null(await Pin());
            await next.CommitAsync();
        });

    [Fact]
    public Task EveryPersistedColumnHasAnExplicitRevisionRuleForDatabaseWriters() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            await using var sql = new NpgsqlConnection(connection);
            await sql.OpenAsync();
            async Task<Guid> Revision(string statement) =>
                Assert.IsType<Guid>(await new NpgsqlCommand(statement + " RETURNING \"PublicationRevision\"", sql).ExecuteScalarAsync());

            var current = await Revision(Insert);
            Assert.NotEqual(Guid.Empty, current);
            var seen = new HashSet<Guid> { current };
            // Hand-classify every column. A future addition needs a deliberate
            // decision here even if the migration's comparison was overlooked.
            string[] materialText = ["Id", "SpaceId", "PublisherNodeId", "DisplayName", "Transport",
                "LaunchCommand", "LaunchArguments", "RemoteUrl", "AuthMode", "AuthHeaderName",
                "EncryptedSecret", "EncryptedOAuthToken"];
            string[] metadataText = ["PreviousLaunchArguments", "PreviousLaunchCommand", "SecretHint"];
            string[] times = ["CreatedAt", "UpdatedAt", "LastSeenAt", "DefinitionChangedAt"];
            var material = materialText.ToDictionary(field => field, field => $"coalesce(\"{field}\", '') || 'v2'");
            material.Add("Status", "1");
            material.Add("IsAsserted", "false");
            var metadata = metadataText.ToDictionary(field => field, _ => "'changed'");
            foreach (var field in times) metadata.Add(field, "now() + interval '1 hour'");
            metadata.Add("PublicationRevision", "gen_random_uuid()");
            // It does not change what runs, and the source reader checks its current value.
            metadata.Add("EncryptedOnly", "true");

            var columns = await db.Database.SqlQueryRaw<string>("""
                SELECT column_name::text FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = 'McpServers'
                """).ToListAsync();
            Assert.Equal(material.Keys.Concat(metadata.Keys).Order(), columns.Order());

            foreach (var (name, value) in metadata)
                Assert.Equal(current, await Revision($"UPDATE \"McpServers\" SET \"{name}\" = {value}"));
            foreach (var (name, value) in material)
            {
                var next = await Revision($"UPDATE \"McpServers\" SET \"{name}\" = {value}");
                Assert.True(next != Guid.Empty && seen.Add(next), $"Expected a fresh revision after updating {name}.");
                current = next;
            }
            Assert.Equal(current, await Revision("""UPDATE "McpServers" SET "LaunchCommand" = "LaunchCommand" """));
        });
}
