using Korat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string StopMigration = "20261215130702_AddMemberPublisherStops";

    [SkippableFact]
    public Task PublisherStopMigrationPreservesOldSessionsWithoutInferringStopsOrLosingResults() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ReceiptMigration);
            await AddLaterSessionColumnAsync(db);
            var (session, _, _) = await AddLocalSessionAsync(db, originalReceipt: true);
            await db.Database.OpenConnectionAsync();
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = migrator.GenerateScript(ReceiptMigration, StopMigration);
                await command.ExecuteNonQueryAsync();
                Assert.False(await db.Set<MemberPublisherStop>().AnyAsync());
                command.CommandText = migrator.GenerateScript(StopMigration, ReceiptMigration);
                await command.ExecuteNonQueryAsync();
            }
            await db.Database.CloseConnectionAsync();
            Assert.Equal(ReceiptMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await migrator.MigrateAsync(StopMigration);
            Assert.False(await db.Set<MemberPublisherStop>().AnyAsync());
            Assert.Equal(session.Id, await db.Sessions.Select(s => s.Id).SingleAsync());
            Assert.False(await db.Set<MemberSessionReceipt>().Select(s => s.Sealed).SingleAsync());

            var store = new EfMetadataRepository(factory);
            var epoch = Guid.NewGuid();
            var lease = Guid.NewGuid();
            Assert.True(await ReserveAsync(store, session, epoch, lease));
            var pending = await db.Set<MemberPublisherStop>().AsNoTracking().SingleAsync();
            Assert.Null(pending.ConfirmedAt);
            await RejectRollbackAsync();
            await RejectAsync(db, """
                UPDATE "MemberPublisherStops" SET "Epoch" = gen_random_uuid(), "ConfirmedAt" = now()
                """, "MemberPublisherStopMonotone");
            await RejectAsync(db, """DELETE FROM "MemberPublisherStops" """, "MemberPublisherStopMonotone");
            Assert.True(await ConfirmAsync(store, session, epoch, lease));
            Assert.False(await ReserveAsync(store, session, epoch, lease));
            await RejectAsync(db, """UPDATE "MemberPublisherStops" SET "ConfirmedAt" = NULL""", "MemberPublisherStopMonotone");
            await RejectAsync(db, """UPDATE "MemberPublisherStops" SET "ConfirmedAt" = now()""", "MemberPublisherStopMonotone");
            await RejectAsync(db, """TRUNCATE "MemberPublisherStops" """, "MemberPublisherStopMonotone");
            await RejectRollbackAsync();
            await using var check = factory.CreateDbContext();
            Assert.Equal(StopMigration, (await check.Database.GetAppliedMigrationsAsync()).Last());
            var terminal = await check.Set<MemberPublisherStop>().SingleAsync();
            Assert.Equal(epoch, terminal.Epoch);
            Assert.Equal(lease, terminal.LeaseId);
            Assert.Equal(pending.ReservedAt, terminal.ReservedAt);
            Assert.NotNull(terminal.ConfirmedAt);

            async Task RejectRollbackAsync()
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(ReceiptMigration));
                Assert.Contains("Preserve member publisher stops", error.MessageText);
            }
        });

    [SkippableFact]
    public Task PublisherStopPinsTheFirstOfferAndConfirmsExactlyOnceAfterWithdrawal() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (session, activation, grant) = await AddLocalSessionAsync(db);
            var store = new EfMetadataRepository(factory);
            var epoch = Guid.NewGuid();
            var lease = Guid.NewGuid();
            Assert.False(await ConfirmAsync(store, session, epoch, lease));
            Assert.False(await ReserveAsync(store, session, Guid.Empty, lease));
            Assert.False(await ReserveAsync(store, session, epoch, Guid.Empty));
            Assert.False(await store.ReservePublisherStopAsync(new(session.Id), ConnectionId.New(), new(session.SpaceId),
                new(session.McpServerId), new(session.PublisherNodeId), epoch, lease));
            Assert.False(await db.Set<MemberPublisherStop>().AnyAsync());

            var otherEpoch = Guid.NewGuid();
            var otherLease = Guid.NewGuid();
            var reservations = await Task.WhenAll(ReserveAsync(store, session, epoch, lease),
                ReserveAsync(store, session, otherEpoch, otherLease));
            Assert.NotEqual(reservations[0], reservations[1]);
            if (reservations[1])
            {
                (epoch, otherEpoch) = (otherEpoch, epoch);
                (lease, otherLease) = (otherLease, lease);
            }
            var pending = await db.Set<MemberPublisherStop>().AsNoTracking().SingleAsync();
            Assert.Equal(epoch, pending.Epoch);
            Assert.Equal(lease, pending.LeaseId);
            Assert.Equal(activation.Id, pending.ActivationId);
            Assert.Equal(activation.Version, pending.ActivationVersion);
            Assert.Equal(grant.Id, pending.GrantId);
            Assert.Equal(session.AgentConnectionId, ConnectionId.AggregatorPrefix + pending.Handle);
            Assert.Null(pending.ConfirmedAt);
            Assert.True(await ReserveAsync(store, session, epoch, lease));
            Assert.False(await ReserveAsync(store, session, epoch, otherLease));
            Assert.False(await ReserveAsync(store, session, otherEpoch, lease));

            Revoke(activation, grant);
            activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.False(await ReserveAsync(store, session, epoch, lease));
            Assert.NotNull(await store.EndSessionAsync(new(session.Id), null, SessionCloseReason.Abandoned));
            Assert.False(await ConfirmAsync(store, session, otherEpoch, lease));
            Assert.False(await ConfirmAsync(store, session, epoch, otherLease));
            Assert.False(await store.ConfirmPublisherStopAsync(new(session.Id), SpaceId.New(),
                new(session.PublisherNodeId), epoch, lease));
            Assert.False(await store.ConfirmPublisherStopAsync(new(session.Id), new(session.SpaceId),
                NodeId.New(), epoch, lease));
            Assert.Null(await db.Set<MemberPublisherStop>().Select(s => s.ConfirmedAt).SingleAsync());
            var receipts = await Task.WhenAll(ConfirmAsync(store, session, epoch, lease),
                ConfirmAsync(store, session, epoch, lease));
            Assert.All(receipts, Assert.True);
            var terminal = await db.Set<MemberPublisherStop>().AsNoTracking().SingleAsync();
            Assert.NotNull(terminal.ConfirmedAt);
            Assert.Equal(pending.ActivationVersion, terminal.ActivationVersion);
            Assert.Equal(pending.ReservedAt, terminal.ReservedAt);
            Assert.True(await ConfirmAsync(store, session, epoch, lease));
            Assert.False(await ConfirmAsync(store, session, otherEpoch, lease));
            await using var check = factory.CreateDbContext();
            Assert.Equal(terminal.ConfirmedAt, await check.Set<MemberPublisherStop>().Select(s => s.ConfirmedAt).SingleAsync());
            Assert.Null((await check.Set<MemberActivation>().SingleAsync()).InvalidationCompletedAt);
            Assert.Equal(activation.Id, (await check.Set<MemberInvalidationProgress>().SingleAsync()).ActivationId);
        });

    [SkippableFact]
    public Task PublisherStopRequiresAnUnsealedLocalMemberOpeningAndItsOriginalGrant() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (session, _, grant) = await AddLocalSessionAsync(db);
            var store = new EfMetadataRepository(factory);
            var epoch = Guid.NewGuid();
            var lease = Guid.NewGuid();
            var owner = new GrantRecord
            {
                Id = GrantId.New().Value, SpaceId = grant.SpaceId, McpServerId = grant.McpServerId,
                ConsumerId = grant.ConsumerId, ApprovedDefinitionDigest = grant.ApprovedDefinitionDigest,
                ApprovedAt = grant.ApprovedAt, ApprovedByUserId = grant.ApprovedByUserId, Status = GrantStatus.Active
            };
            db.Add(owner);
            session.GrantId = owner.Id;
            await db.SaveChangesAsync();
            Assert.False(await ReserveAsync(store, session, epoch, lease));

            session.GrantId = grant.Id;
            var original = session.AgentConnectionId;
            session.AgentConnectionId = ConnectionId.AggregatorPrefix + new string('B', 32);
            await db.SaveChangesAsync();
            Assert.False(await ReserveAsync(store, session, epoch, lease));
            session.AgentConnectionId = original;
            var receipt = await db.Set<MemberSessionReceipt>().SingleAsync();
            receipt.Sealed = true;
            await db.SaveChangesAsync();
            Assert.False(await ReserveAsync(store, session, epoch, lease));

            var http = BackendIntent(new string('A', 32), SessionId.New().Value);
            db.AddRange(http, new MemberSessionReceipt { SessionId = http.SessionId }, new SessionRecord
            {
                Id = http.SessionId, SpaceId = grant.SpaceId, McpServerId = grant.McpServerId,
                GrantId = grant.Id, ConsumerId = grant.ConsumerId, AgentConnectionId = original,
                ClientNodeId = session.ClientNodeId, Status = SessionStatus.Active, StartedAt = Now
            });
            await db.SaveChangesAsync();
            Assert.False(await store.ReservePublisherStopAsync(new(http.SessionId), new(original), new(grant.SpaceId),
                new(grant.McpServerId), new(session.PublisherNodeId), epoch, lease));
            Assert.False(await db.Set<MemberPublisherStop>().AnyAsync());
        });

    [SkippableFact]
    public Task PublisherStopDoesNotReportSuccessWhenCommitFails() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var (session, _, _) = await AddLocalSessionAsync(db);
            var store = new EfMetadataRepository(factory);
            var epoch = Guid.NewGuid();
            var lease = Guid.NewGuid();

            // Reject at COMMIT, after the statement has affected its row.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_stop_commit() RETURNS trigger LANGUAGE plpgsql AS $test$
                BEGIN
                    RAISE EXCEPTION 'synthetic commit failure';
                END
                $test$;
                CREATE CONSTRAINT TRIGGER reject_reservation AFTER INSERT ON "MemberPublisherStops"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_stop_commit();
                CREATE CONSTRAINT TRIGGER reject_confirmation AFTER UPDATE ON "MemberPublisherStops"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_stop_commit();
                """);
            var insert = await Assert.ThrowsAsync<PostgresException>(() => ReserveAsync(store, session, epoch, lease));
            Assert.Equal("synthetic commit failure", insert.MessageText);
            Assert.False(await db.Set<MemberPublisherStop>().AnyAsync());
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER reject_reservation ON "MemberPublisherStops" """);
            Assert.True(await ReserveAsync(store, session, epoch, lease));
            var update = await Assert.ThrowsAsync<PostgresException>(() => ConfirmAsync(store, session, epoch, lease));
            Assert.Equal("synthetic commit failure", update.MessageText);
            Assert.Null(await db.Set<MemberPublisherStop>().Select(s => s.ConfirmedAt).SingleAsync());
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER reject_confirmation ON "MemberPublisherStops" """);
            Assert.True(await ConfirmAsync(store, session, epoch, lease));
        });

    private static Task<bool> ReserveAsync(EfMetadataRepository store, SessionRecord session, Guid epoch, Guid lease) =>
        store.ReservePublisherStopAsync(new(session.Id), new(session.AgentConnectionId), new(session.SpaceId),
            new(session.McpServerId), new(session.PublisherNodeId), epoch, lease);

    private static Task<bool> ConfirmAsync(EfMetadataRepository store, SessionRecord session, Guid epoch, Guid lease) =>
        store.ConfirmPublisherStopAsync(new(session.Id), new(session.SpaceId), new(session.PublisherNodeId), epoch, lease);

    private static async Task<(SessionRecord Session, MemberActivation Activation, GrantRecord Grant)> AddLocalSessionAsync(
        KoratDbContext db, bool originalReceipt = false)
    {
        var backend = BackendIntent(new string('A', 32), SessionId.New().Value, "Stdio", NodeId.New().Value);
        var request = Request("service", local: backend);
        var activation = Activation(request);
        var grant = GrantRow(request, activation);
        var handle = HandleIntent(activation, 'A');
        var session = new SessionRecord
        {
            Id = backend.SessionId, SpaceId = grant.SpaceId, McpServerId = grant.McpServerId,
            ConsumerId = grant.ConsumerId, GrantId = grant.Id, AgentConnectionId = ConnectionId.AggregatorPrefix + handle.Handle,
            PublisherNodeId = backend.PublisherNodeId, ClientNodeId = WellKnownNodeIds.AggregatorSentinelNodeId,
            StartedAt = Now, Status = SessionStatus.Active
        };
        db.AddRange(request, Receipt(request, request.ConsentRevision), Receipt(request, activation.ConsentRevision),
            activation, grant, handle, backend, session);
        if (!originalReceipt) db.Add(new MemberSessionReceipt { SessionId = session.Id });
        await db.SaveChangesAsync();
        if (originalReceipt) await AddOriginalSessionReceiptAsync(db, session.Id);
        return (session, activation, grant);
    }
}
