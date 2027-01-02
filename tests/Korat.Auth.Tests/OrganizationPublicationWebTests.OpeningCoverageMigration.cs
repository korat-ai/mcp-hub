using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string OpeningCoverageMigration = "20261216092700_AddMemberOpeningCoverage";
    private const string OpeningCoverageGuard = "MemberOpeningCoverageMonotone";

    private static Task<int> InsertCountedHandleAsync(KoratDbContext db, MemberActivation activation, string handle,
        Guid? version = null, CancellationToken ct = default) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberHandleIntents"
                ("Handle", "ActivationId", "GrantId", "ActivationVersion", "Stamp", "ConsumerId", "CreatedAt")
            VALUES ({handle}, {activation.Id}, {activation.GrantId}, {version ?? activation.Version},
                    repeat('A', 64), 'synthetic', statement_timestamp())
            ON CONFLICT DO NOTHING
            """, ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningCoverageMigrationNeverBackfillsAnEarlierActivation(bool opened) =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            var active = await db.Set<MemberActivation>().SingleAsync();
            if (opened) Assert.True(await opening.HandleAsync(MintIntentHandle()));
            await migrator.MigrateAsync(OpeningCoverageMigration);
            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "MemberActivations" SELECT * FROM "MemberActivations" ON CONFLICT DO NOTHING
                """));
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () => db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberOpeningCoverages" ("ActivationId", "GrantId", "ActivationVersion", "HandleCount")
                VALUES ({active.Id}, {active.GrantId}, {active.Version}, 0)
                """));
            Assert.True(await opening.HandleAsync(MintIntentHandle()));
            Assert.Empty(await db.Set<MemberOpeningCoverage>().ToListAsync());
            await migrator.MigrateAsync(TransferMigration);
            Assert.DoesNotContain(OpeningCoverageMigration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(1, await InsertCountedHandleAsync(db, active, MintIntentHandle()));
            await migrator.MigrateAsync(OpeningCoverageMigration);
            Assert.Empty(await db.Set<MemberOpeningCoverage>().ToListAsync());
            Assert.Equal(opened ? 3 : 2, await db.Set<MemberHandleIntent>().CountAsync());
        }, initialMigration: TransferMigration);

    [Fact]
    public Task OpeningCoverageMigrationPinsIssuanceAndCountsOnlyInsertedHandles() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            var coverage = db.Set<MemberOpeningCoverage>().AsNoTracking();
            async Task PreserveAsync(long expected)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    db.GetService<IMigrator>().MigrateAsync(TransferMigration));
                Assert.Contains("Preserve member opening coverage", error.MessageText);
                Assert.Contains(OpeningCoverageMigration, await db.Database.GetAppliedMigrationsAsync());
                var row = await coverage.SingleAsync();
                Assert.Equal((activation.Id, activation.GrantId, activation.Version, expected),
                    (row.ActivationId, row.GrantId, row.ActivationVersion, row.HandleCount));
                Assert.Equal(expected, await db.Set<MemberHandleIntent>().LongCountAsync());
            }

            await PreserveAsync(0);
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.ActivationId, Guid.NewGuid())));
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.GrantId, "other")));
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.ActivationVersion, Guid.NewGuid())));
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.HandleCount, 1L)));
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () => coverage.ExecuteDeleteAsync());
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                db.Database.ExecuteSqlRawAsync("""TRUNCATE "MemberOpeningCoverages" """));

            var handle = MintIntentHandle();
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, await InsertCountedHandleAsync(db, activation, handle));
                Assert.Equal(1L, (await coverage.SingleAsync()).HandleCount);
                await tx.RollbackAsync();
            }
            await PreserveAsync(0);
            // The rejected rollback already committed the later owner migration's Down.
            await AddOwnerColumnsForMemberFixtureAsync(db);
            Assert.True(await opening.HandleAsync(handle));
            Assert.Equal(0, await InsertCountedHandleAsync(db, activation, handle));
            Assert.Equal(1, await InsertCountedHandleAsync(db, activation, MintIntentHandle(), Guid.NewGuid()));
            await opening.Withdraw();
            Assert.NotEqual(activation.Version, (await db.Set<MemberActivation>().AsNoTracking().SingleAsync()).Version);
            await AssertResponseConstraintAsync(OpeningCoverageGuard, () =>
                coverage.ExecuteUpdateAsync(s => s.SetProperty(c => c.HandleCount, 0L)));
            await PreserveAsync(2);
        }, datedAccess: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task OpeningCoverageMigrationCountsConcurrentWritersAfterConflictResolution(bool retry, bool rollback) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            await using var first = await opening.Databases.CreateDbContextAsync(ct);
            await using var second = await opening.Databases.CreateDbContextAsync(ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var activation = await observer.Set<MemberActivation>().SingleAsync(ct);
            var handle = MintIntentHandle();
            await using var tx = await first.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            Assert.Equal(1, await InsertCountedHandleAsync(first, activation, handle, ct: ct));
            var waiting = InsertCountedHandleAsync(second, activation, retry ? handle : MintIntentHandle(), ct: ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, waiting);
                var pid = ((NpgsqlConnection)first.Database.GetDbConnection()).ProcessID;
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, pid, ct));
                Assert.Equal(0L, await observer.Set<MemberOpeningCoverage>().Select(c => c.HandleCount).SingleAsync(ct));
                if (rollback) await tx.RollbackAsync(ct);
                else await tx.CommitAsync(ct);
            }
            catch
            {
                await limit.CancelAsync();
                await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }
            Assert.Equal(retry && !rollback ? 0 : 1, await waiting);
            var inserted = await observer.Set<MemberHandleIntent>().LongCountAsync(ct);
            Assert.Equal(retry || rollback ? 1L : 2L, inserted);
            Assert.Equal(inserted, await observer.Set<MemberOpeningCoverage>().Select(c => c.HandleCount).SingleAsync(ct));
        });

    [Fact]
    public Task OpeningCoverageMigrationRejectsSimultaneousIssuanceAndOpeningInOneStatement() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, _, _) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var id = Guid.NewGuid();
            var version = Guid.NewGuid();
            await AssertResponseConstraintAsync("MemberOpeningCoverageOrder", () => db.Database.ExecuteSqlAsync($"""
                WITH issued AS (
                    INSERT INTO "MemberActivations" ("Id", "RequestId", "ApprovedVersion", "ConsentRevision",
                        "AuthorizationId", "GrantId", "AssignmentId", "AccountId", "MemberGeneration",
                        "PathExpiresAt", "IssuedAt", "ExpiresAt", "Version")
                    SELECT {id}, "Id", "Version", "ConsentRevision", 'synthetic', 'fixture', "AssignmentId",
                        "EmployeeId", "MemberGeneration", "ExpiresAt", "SubmittedAt", "ExpiresAt", {version}
                    FROM "MemberServiceRequests" WHERE "Id" = {command.RequestId})
                INSERT INTO "MemberHandleIntents"
                    ("Handle", "ActivationId", "GrantId", "ActivationVersion", "Stamp", "ConsumerId", "CreatedAt")
                VALUES ({MintIntentHandle()}, {id}, 'fixture', {version}, repeat('A', 64), 'synthetic', statement_timestamp())
                """));
            Assert.Empty(await db.Set<MemberOpeningCoverage>().ToListAsync());
            Assert.Empty(await db.Set<MemberHandleIntent>().ToListAsync());
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OpeningCoverageMigrationWaitsForIssuanceToCommitOrRollBack(bool commit) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            await using var scope = first.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            await using var observer = await second.GetRequiredService<IDbContextFactory<KoratDbContext>>()
                .CreateDbContextAsync(ct);
            var migrator = db.GetService<IMigrator>();
            // Later rollbacks have their own checks. This one must do its own waiting.
            await migrator.MigrateAsync(BeforeLastingAccessMigration, ct);
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var staged = await StageActivationAsync(scope.ServiceProvider, member, command, ct);
            await writer.SaveChangesAsync(ct);
            await staged.ValidateAsync(ct);
            var witness = await writer.Set<MemberOpeningCoverage>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((staged.Activation.Id, staged.Activation.GrantId, staged.Activation.Version, 0L),
                (witness.ActivationId, witness.GrantId, witness.ActivationVersion, witness.HandleCount));
            Assert.False(await observer.Set<MemberOpeningCoverage>().AnyAsync(ct));

            var rollback = migrator.MigrateAsync(TransferMigration, ct);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, rollback);
                var pid = ((NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID;
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, pid, ct));
                if (commit) await tx.CommitAsync(ct);
                else await tx.RollbackAsync(ct);
            }
            catch
            {
                await limit.CancelAsync();
                await Record.ExceptionAsync(() => rollback.WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }
            if (commit)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => rollback);
                Assert.Contains("Preserve member opening coverage", error.MessageText);
            }
            else
            {
                await rollback;
                Assert.DoesNotContain(OpeningCoverageMigration, await db.Database.GetAppliedMigrationsAsync(ct));
                await migrator.MigrateAsync(OpeningCoverageMigration, ct);
            }
            Assert.Equal(commit, await observer.Set<MemberActivation>().AnyAsync(ct));
            Assert.Equal(commit, await observer.Set<MemberOpeningCoverage>().AnyAsync(ct));
        });

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public Task OpeningCoverageMigrationRollbackPreservesAnIssuanceAfterItsSnapshot(IsolationLevel isolation) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, _) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var rollback = db.GetService<IMigrator>().GenerateScript(OpeningCoverageMigration,
                TransferMigration, MigrationsSqlGenerationOptions.NoTransactions);
            await using (var tx = await db.Database.BeginTransactionAsync(isolation))
            {
                Assert.False(await db.Set<MemberOpeningCoverage>().AnyAsync());
                await CommitActivationAsync(first, member, command);
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(rollback));
                Assert.Contains(isolation == IsolationLevel.ReadCommitted
                    ? "Preserve member opening coverage"
                    : "rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync();
            }
            Assert.Contains(OpeningCoverageMigration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(0L, (await db.Set<MemberOpeningCoverage>().SingleAsync()).HandleCount);
        });
}
