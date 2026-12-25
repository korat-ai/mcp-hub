using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string RemovalHistoryMigration = "20261216115400_AddMemberRemovalHistory";

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public Task RemovalHistoryMigrationKeepsAnObservationCommittedAfterTheRollbackSnapshot(IsolationLevel isolation) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            var receiver = await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
            Assert.True(await receiver.StartAsync(ct));
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var sql = db.GetService<IMigrator>().GenerateScript(RemovalHistoryMigration,
                OpeningCoverageMigration, MigrationsSqlGenerationOptions.NoTransactions);
            await using (var tx = await db.Database.BeginTransactionAsync(isolation, ct))
            {
                // The rollback reader already took a snapshot. A worker now
                // commits a check independently before the DDL lock is taken.
                Assert.False(await db.Set<MemberInvalidationObservation>().AnyAsync(ct));
                var turn = await RunObservationPassAsync(opening, ct);
                Assert.False(turn.Completed);
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
                Assert.Contains(isolation == IsolationLevel.ReadCommitted
                    ? "Preserve member removal observations"
                    : "rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync(ct);
            }
            Assert.Contains(RemovalHistoryMigration, await db.Database.GetAppliedMigrationsAsync(ct));
            Assert.Equal("confirmation", (await ReadCheckAsync(opening, ct))?.Reason);
        });

    [Fact]
    public Task RemovalHistoryMigrationKeepsCommittedCompletionWithoutInventingAnObservation() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await opening.Withdraw();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            Assert.True((await RunObservationPassAsync(opening, ct)).Completed);
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var original = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
            Assert.NotNull(original.InvalidationCompletedAt);
            await db.GetService<IMigrator>().MigrateAsync(RemovalHistoryMigration, ct);
            var upgraded = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(original.InvalidationCompletedAt, upgraded.InvalidationCompletedAt);
            Assert.False(await db.Set<MemberInvalidationObservation>().AnyAsync(ct));
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync(ct));
        }, initialMigration: OpeningCoverageMigration);

    [Fact]
    public Task RemovalHistoryMigrationPreservesOriginalWorkAndDoesNotInventPriorChecks() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrations = db.GetService<IMigrator>();
            var before = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
            var original = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            foreach (var version in new[] { RemovalHistoryMigration, OpeningCoverageMigration, RemovalHistoryMigration })
            {
                await migrations.MigrateAsync(version);
                Assert.Equal(version, (await db.Database.GetAppliedMigrationsAsync()).Last());
                if (version == RemovalHistoryMigration)
                    Assert.Empty(await db.Set<MemberInvalidationObservation>().ToListAsync());
                var after = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync();
                Assert.Equal((before.ActivationId, before.OrganizationId, before.DueAt),
                    (after.ActivationId, after.OrganizationId, after.DueAt));
                var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
                Assert.Equal((original.Id, original.RevokedAt, original.InvalidationCompletedAt),
                    (activation.Id, activation.RevokedAt, activation.InvalidationCompletedAt));
            }
            Assert.False(db.Database.HasPendingModelChanges());
        }, initialMigration: OpeningCoverageMigration);
}
