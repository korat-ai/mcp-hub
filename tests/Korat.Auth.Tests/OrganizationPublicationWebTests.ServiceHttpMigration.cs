using System.Data;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string MemberPublisherStopsMigration = "20261215130702_AddMemberPublisherStops";
    private const string MemberHttpExecutionsMigration = "20261215175826_AddMemberHttpExecutions";

    [Fact]
    public Task ServiceHttpMigrationPreservesAnAdmissionWrittenBeforeCoverageExisted() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberPublisherStopsMigration);
            Assert.DoesNotContain(MemberHttpExecutionsMigration, await db.Database.GetAppliedMigrationsAsync());
            // Today's code uses these columns, which a later migration adds.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "Sessions" ADD "Encrypted" boolean NOT NULL DEFAULT FALSE;
                ALTER TABLE "McpServers" ADD "EncryptedOnly" boolean NOT NULL DEFAULT FALSE;
                """);

            var handle = await InsertPreResponseHandleAsync(opening);
            var id = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, id));
            var request = ReceiverRequest(opening, handle, id);
            request.Status = SessionStatus.Active;
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                var allowed = Assert.IsType<Func<bool>>(await opening.Authority.CheckAsync(db, request, opening: true, default));
                Assert.True(allowed());
                // Write the receipt in its old schema with the matching session in the same transaction.
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed") VALUES ({id.Value}, FALSE)
                    """));
                db.Sessions.Add(PreexistingHttpDispatchSession(opening, request));
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority,
                new MemberHttpCoverage(Enabled: true));
            var original = Assert.IsType<RelaySession>(await store.ReadActiveMemberSessionAsync(request));
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);
            var receipt = db.Set<MemberSessionReceipt>().AsNoTracking().Where(r => r.SessionId == id.Value);
            var upgraded = await receipt.SingleAsync();
            Assert.False(upgraded.Sealed);
            Assert.Null(upgraded.HttpExecutionCount);
            Assert.Empty(await db.Set<MemberHttpExecution>().ToListAsync());

            var active = Assert.IsType<RelaySession>(await store.ReadActiveMemberSessionAsync(request));
            Assert.Equal(original.StartedAt, active.StartedAt);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var reservation = Assert.IsType<HttpExecutionReservation>(await store.ReserveHttpExecutionAsync(
                active.Id, active.AgentConnectionId, target, Guid.NewGuid()));
            Assert.Null(reservation.Binding);
            var rewrite = await Assert.ThrowsAsync<PostgresException>(() => receipt.ExecuteUpdateAsync(set =>
                set.SetProperty(r => r.HttpExecutionCount, 0)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rewrite.SqlState);
            Assert.Equal("MemberHttpCoverageMonotone", rewrite.ConstraintName);
            Assert.Null((await receipt.SingleAsync()).HttpExecutionCount);
            Assert.Empty(await db.Set<MemberHttpExecution>().ToListAsync());

            var closed = Assert.IsType<RelaySession>(await store.EndSessionAsync(id, active, SessionCloseReason.Completed));
            Assert.Equal(SessionStatus.Closed, closed.Status);
            Assert.True((await receipt.SingleAsync()).Sealed);

            await migrator.MigrateAsync(MemberPublisherStopsMigration);
            Assert.DoesNotContain(MemberHttpExecutionsMigration, await db.Database.GetAppliedMigrationsAsync());
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);

            var roundTripped = await receipt.SingleAsync();
            Assert.True(roundTripped.Sealed);
            Assert.Null(roundTripped.HttpExecutionCount);
            Assert.Empty(await db.Set<MemberHttpExecution>().ToListAsync());
            var saved = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value);
            Assert.Equal((closed.Status, closed.CloseReason, closed.StartedAt, closed.EndedAt),
                (saved.Status, saved.CloseReason, saved.StartedAt, saved.EndedAt));
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ServiceHttpMigrationGuardsCoveredEmptyPendingAndConfirmedHistories(bool hasExecution, bool confirmed) =>
        WithApprovedOpeningAsync(async opening =>
        {
            // Exercise the HTTP rollback guard on the schema where it was introduced.
            await using var db = await opening.Databases.CreateDbContextAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberHttpExecutionsMigration);
            var handle = await InsertPreResponseHandleAsync(opening);
            var sessionId = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, sessionId));
            var admitting = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority,
                new MemberHttpCoverage(Enabled: true));
            var session = await ReceiveAsync(Receiver(admitting, sessionId), ReceiverRequest(opening, handle, sessionId));
            var initial = await db.Set<MemberSessionReceipt>().AsNoTracking().SingleAsync(r => r.SessionId == sessionId.Value);
            Assert.False(initial.Sealed);
            Assert.Equal(0, initial.HttpExecutionCount);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var worker = Guid.NewGuid();
            if (hasExecution)
            {
                var target = HttpDispatchTarget.Capture(opening.Target.Server);
                var binding = Assert.IsType<MemberHttpExecutionBinding>((await store.ReserveHttpExecutionAsync(
                    session.Id, session.AgentConnectionId, target, worker))?.Binding);
                if (confirmed)
                    Assert.True(await store.ConfirmHttpExecutionAsync(binding));
            }

            Assert.Equal(SessionStatus.Closed,
                (await store.EndSessionAsync(session.Id, session, SessionCloseReason.Revoked))?.Status);
            var id = session.Id.Value;
            var receipt = db.Set<MemberSessionReceipt>().AsNoTracking().Where(r => r.SessionId == id);
            var executions = db.Set<MemberHttpExecution>().Where(e => e.SessionId == id)
                .Select(e => new { e.ExecutionId, e.ReservedAt, e.ConfirmedAt });
            var before = await executions.ToArrayAsync();
            var count = hasExecution ? 1 : 0;
            Assert.Equal(count, before.Length);
            if (hasExecution)
            {
                var execution = Assert.Single(before);
                Assert.Equal(worker, execution.ExecutionId);
                Assert.Equal(confirmed, execution.ConfirmedAt.HasValue);
            }

            var rewrite = await Assert.ThrowsAsync<PostgresException>(() => receipt.ExecuteUpdateAsync(set =>
                set.SetProperty(r => r.HttpExecutionCount, count + 1)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rewrite.SqlState);
            Assert.Equal("MemberHttpCoverageMonotone", rewrite.ConstraintName);

            async Task AssertRollbackRefusedAsync(int? expectedCount)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(MemberPublisherStopsMigration));
                Assert.Contains("Preserve HTTP execution history and coverage before rollback", error.MessageText);
                Assert.Contains(MemberHttpExecutionsMigration, await db.Database.GetAppliedMigrationsAsync());
                var retained = await receipt.SingleAsync();
                Assert.True(retained.Sealed);
                Assert.Equal(expectedCount, retained.HttpExecutionCount);
                Assert.Equal(before, await executions.ToArrayAsync());
            }

            await AssertRollbackRefusedAsync(count);
            Assert.Equal(1, await receipt.ExecuteUpdateAsync(set => set.SetProperty(r => r.HttpExecutionCount, (int?)null)));
            if (hasExecution)
            {
                await AssertRollbackRefusedAsync(expectedCount: null);
            }
            else
            {
                // An invalidated count is unknown. With no execution records left to preserve, rollback is safe.
                await migrator.MigrateAsync(MemberPublisherStopsMigration);
                Assert.DoesNotContain(MemberHttpExecutionsMigration, await db.Database.GetAppliedMigrationsAsync());
                await migrator.MigrateAsync(MemberHttpExecutionsMigration);
                var retained = await receipt.SingleAsync();
                Assert.True(retained.Sealed);
                Assert.Null(retained.HttpExecutionCount);
                Assert.Empty(await executions.ToArrayAsync());
            }
        }, initialMigration: TransferMigration);
}
