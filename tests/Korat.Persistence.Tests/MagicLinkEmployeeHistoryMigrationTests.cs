using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MagicLinkReturnPathPreservesEmployeeActionAndTransferHistory() =>
        WithPostgresAsync(async factory =>
        {
            const string previous = "20261229205118_AddPublisherConnection";
            const string next = "20261229235206_AddMagicLinkReturnPath";
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(previous);
            var action = await ActionTransfer.CreateAsync(db, 'A');
            await action.PublishAsync(db);
            await action.ProgressAsync(db, "publication", "skipped");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(action.Finish(true)));

            // Read the complete stored rows, including identities, timestamps and outcomes.
            // The EF change tracker would otherwise return the pre-migration objects.
            Task<List<string>> ReadHistoryAsync() => db.Database.SqlQueryRaw<string>("""
                SELECT to_jsonb(s)::text FROM "MemberActionStarts" s
                UNION ALL SELECT to_jsonb(o)::text FROM "MemberActionOutputs" o
                UNION ALL SELECT to_jsonb(t)::text FROM "MemberTransferAttempts" t
                UNION ALL SELECT to_jsonb(c)::text FROM "MemberTransferCoverages" c
                UNION ALL SELECT to_jsonb(l)::text FROM "MemberActionStartCapacity" l
                ORDER BY 1
                """).ToListAsync();

            var before = await ReadHistoryAsync();
            Assert.Equal(5, before.Count);
            foreach (var migration in new[] { next, previous })
            {
                await db.Database.MigrateAsync(migration);
                Assert.Equal(migration, (await db.Database.GetAppliedMigrationsAsync()).Last());
                Assert.Equal(before, await ReadHistoryAsync());
            }
        });
}
