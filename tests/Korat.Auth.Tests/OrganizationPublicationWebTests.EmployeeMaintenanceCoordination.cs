using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private enum MaintenanceLoss { None, Connection, Lock }

    [Fact]
    public Task EmployeeMaintenanceCoordinationPinsBothWritesAndRejectsLossAfterReservation() =>
        WithEmployeeListStatusAsync(async card =>
        {
            await using var services = card.WriterServices.CreateAsyncScope();
            var original = services.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var slot = await MaintenanceSlotAsync(card);
            async Task ExerciseAsync(MaintenanceLoss loss)
            {
                var probe = new ObservationConnectionProbe(original, card, slot, loss);
                var recorder = ActivatorUtilities.CreateInstance<OrganizationPublications>(services.ServiceProvider, probe);
                var attempt = recorder.ObserveMemberToolsAsync(card.Scope, MemberToolOperation.Begin,
                    Guid.Empty, null, default);
                if (loss != MaintenanceLoss.None)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
                    Assert.Single(probe.WritePids);
                    Assert.Equal(0, probe.ReopensAfterLoss);
                    var head = await card.Db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync();
                    Assert.NotEqual(Guid.Empty, probe.CommittedReservation);
                    Assert.Equal(probe.CommittedReservation, head.Revision);
                }
                else
                {
                    Assert.Equal(MemberToolStatus.Pending, (await attempt).Status);
                    Assert.Equal(2, probe.WritePids.Count);
                    Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
                }
                Assert.Equal(2, probe.BetweenTransactions.Count);
                var pid = Assert.Single(probe.BetweenTransactions.Distinct());
                Assert.All(probe.WritePids, actual => Assert.Equal(pid, actual));
                Assert.Equal(0, card.MaintenanceGate.TrackedActivationCount);
                if (loss == MaintenanceLoss.Connection)
                    await WaitForClosedWriterAsync(card.Db, pid);
                Assert.Equal(0, await CoordinationLockCountAsync(card, slot));
            }

            foreach (var loss in new[] { MaintenanceLoss.Connection, MaintenanceLoss.Lock })
            {
                await ExerciseAsync(MaintenanceLoss.None);
                var pending = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                await ExerciseAsync(loss);
                var afterLoss = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                Assert.Equal((pending.Status, pending.Revision), (afterLoss.Status, afterLoss.Revision));
                AssertToolObservationReviewAgeSlots(pending, afterLoss);
                var stale = await card.Observer.CompleteAsync(card.Scope, pending.Revision,
                    ObserveDefinitions(MaintenanceReplacement), default);
                Assert.Equal(MemberToolStatus.Unavailable, stale.Status);
                var fresh = await BeginMaintenanceListingAsync(card);
                Assert.NotEqual(pending.Revision, fresh);
                Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
                var completed = await card.Observer.CompleteAsync(card.Scope, fresh, ObserveDefinitions(MaintenanceReplacement), default);
                Assert.Equal(MemberToolStatus.Current, completed.Status);
            }
        }, maintenance: true, reviewSeconds: 120);

    // CloseAsync closes the client socket. PostgreSQL can still be tearing down
    // that unpooled backend. Never wait for an arbitrary slot holder to go away.
    private static async Task WaitForClosedWriterAsync(KoratDbContext monitor, int pid)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (await monitor.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_stat_activity
                WHERE datname = current_database() AND pid = {pid}) AS "Value"
            """).SingleAsync(deadline.Token))
            await Task.Delay(5, deadline.Token);
    }

    // Observe the real recorder at the factory boundary before it begins each transaction.
    // The monitor uses the fixture connection. Sample the actual reservation
    // command and the subsequent EF installation on the writer connection.
    private sealed class ObservationConnectionProbe(IDbContextFactory<KoratDbContext> original,
        EmployeeListCard card, int slot, MaintenanceLoss loss) : DbCommandInterceptor, IDbContextFactory<KoratDbContext>
    {
        private int _contexts;
        private NpgsqlConnection? _writer;
        internal List<int> BetweenTransactions { get; } = [];
        internal List<int> WritePids { get; } = [];
        internal Guid CommittedReservation { get; private set; }
        internal int ReopensAfterLoss { get; private set; }

        public KoratDbContext CreateDbContext() => throw new NotSupportedException();

        private void ObserveWrite(DbConnection? writer, DbTransaction? transaction)
        {
            var connection = Assert.IsType<NpgsqlConnection>(writer);
            Assert.False(new NpgsqlConnectionStringBuilder(connection.ConnectionString).Pooling);
            _writer ??= connection;
            Assert.Same(_writer, connection);
            using var command = connection.CreateCommand();
            command.Transaction = Assert.IsType<NpgsqlTransaction>(transaction);
            command.CommandText = "SELECT pg_backend_pid() WHERE current_setting('transaction_isolation') = 'serializable'";
            WritePids.Add(Assert.IsType<int>(command.ExecuteScalar()));
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && (command.CommandText.StartsWith("INSERT INTO \"MemberToolReadHeads\"", StringComparison.Ordinal) ||
                                command.CommandText.StartsWith("UPDATE \"MemberToolReadHeads\"", StringComparison.Ordinal)))
                ObserveWrite(command.Connection, command.Transaction);
            return ValueTask.FromResult(result);
        }

        public async Task<KoratDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            // Context 1 acquires the shared lock. Contexts 2 and 3 reserve and install.
            var step = ++_contexts;
            Assert.InRange(step, 1, 3);
            if (step > 1)
            {
                var idleHolder = await card.Db.Database.SqlQuery<int>($"""
                    SELECT l.pid AS "Value" FROM pg_catalog.pg_locks l
                    JOIN pg_catalog.pg_stat_activity a ON a.pid = l.pid AND a.datid = l.database
                    WHERE a.datname = current_database() AND a.xact_start IS NULL AND a.state = 'idle'
                        AND l.locktype = 'advisory' AND l.granted AND l.mode = 'ShareLock'
                        AND l.classid = {MemberToolMaintenanceSession.KeyNamespace}::oid
                        AND l.objid = {slot}::oid AND l.objsubid = 2
                    """).SingleAsync(cancellationToken);
                BetweenTransactions.Add(idleHolder);
            }
            if (step == 3)
            {
                var head = await card.Db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync(cancellationToken);
                CommittedReservation = head.Revision;
                if (loss != MaintenanceLoss.None)
                {
                    var writer = Assert.IsType<NpgsqlConnection>(_writer);
                    writer.StateChange += (_, state) =>
                    {
                        if (state.CurrentState == System.Data.ConnectionState.Open) ReopensAfterLoss++;
                    };
                    if (loss == MaintenanceLoss.Connection) await writer.CloseAsync();
                    else
                    {
                        // The same open backend is insufficient after losing its shared lock.
                        await using var release = writer.CreateCommand();
                        release.CommandText = "SELECT pg_catalog.pg_advisory_unlock_shared($1, $2)";
                        release.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MemberToolMaintenanceSession.KeyNamespace });
                        release.Parameters.Add(new NpgsqlParameter<int> { TypedValue = slot });
                        Assert.True(Assert.IsType<bool>(await release.ExecuteScalarAsync(cancellationToken)));
                        Assert.Equal(System.Data.ConnectionState.Open, writer.State);
                    }
                }
            }

            if (step == 2)
            {
                var options = card.WriterServices.GetRequiredService<DbContextOptions<KoratDbContext>>();
                return new KoratDbContext(new DbContextOptionsBuilder<KoratDbContext>(options).AddInterceptors(this).Options);
            }
            var db = await original.CreateDbContextAsync(cancellationToken);
            db.SavingChanges += (_, _) => ObserveWrite(db.Database.GetDbConnection(),
                db.Database.CurrentTransaction!.GetDbTransaction());
            return db;
        }
    }

    [Fact]
    public Task EmployeeMaintenanceCoordinationRejectsMissingSlotsForRecorderAndRetirement() =>
        WithDueObservationAsync(async (card, before) =>
        {
            // Retain the original immutable mapping and replace it with an empty table.
            // Neither a preview nor a write should report a usable candidate without a slot.
            await card.Db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE public."SyntheticEmployeeMaintenanceKeys" RENAME TO "SavedMaintenanceKeys";
                CREATE TABLE public."SyntheticEmployeeMaintenanceKeys" (LIKE public."SavedMaintenanceKeys" INCLUDING ALL);
                """);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.BeginAsync(card.Scope, default)).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                card.Retirement.PreviewAsync(before.OrganizationId, [before.ActivationId], default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => RetireObservationAsync(card, before));
            Assert.Equal(0, card.MaintenanceGate.TrackedActivationCount);
            Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
            var retained = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal((before.Status, before.Revision), (retained.Status, retained.Revision));
            AssertToolObservationReviewAgeSlots(before, retained);

            await card.Db.Database.ExecuteSqlRawAsync("""
                DROP TABLE public."SyntheticEmployeeMaintenanceKeys";
                ALTER TABLE public."SavedMaintenanceKeys" RENAME TO "SyntheticEmployeeMaintenanceKeys";
                """);
            Assert.Equal(1, (await RetireObservationAsync(card, before)).RetiredCount);
        });

    [Fact]
    public Task EmployeeMaintenanceCoordinationCancellationReleasesWaitingRecorder() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var slot = await MaintenanceSlotAsync(card);
            var before = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            using var cancel = new CancellationTokenSource();
            await using (var hold = await card.Db.Database.BeginTransactionAsync())
            {
                await card.Db.Database.ExecuteSqlAsync(
                    $"SELECT pg_catalog.pg_advisory_xact_lock({MemberToolMaintenanceSession.KeyNamespace}, {slot})");
                var waiting = card.Observer.BeginAsync(card.Scope, cancel.Token);
                await WaitForMaintenanceBlockAsync(card.Db, waiting);
                await cancel.CancelAsync();
                Assert.Equal(MemberToolStatus.Unavailable, (await waiting.WaitAsync(TimeSpan.FromSeconds(2))).Status);
                // The holder remains active. The cancelled request has neither a granted nor a waiting lock.
                Assert.Equal(1, await CoordinationLockCountAsync(card, slot));
                Assert.Equal(0, card.MaintenanceGate.TrackedActivationCount);
                await hold.CommitAsync();
            }
            Assert.Equal(0, await CoordinationLockCountAsync(card, slot));
            Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync());
            var retained = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal((before.Status, before.Revision), (retained.Status, retained.Revision));
            await BeginMaintenanceListingAsync(card);
        }, maintenance: true, reviewSeconds: 120);

    private static Task<int> MaintenanceSlotAsync(EmployeeListCard card) =>
        card.Db.Database.SqlQuery<int>($"""
            SELECT "Slot" AS "Value" FROM public."SyntheticEmployeeMaintenanceKeys"
            WHERE "ActivationId" = {card.Scope.Pin.ActivationId} AND "InstallationId" = {card.MaintenanceGate.InstallationId}
            """).SingleAsync();

    private static Task<int> CoordinationLockCountAsync(EmployeeListCard card, int slot) =>
        card.Db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_catalog.pg_locks WHERE locktype = 'advisory'
                AND database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
                AND classid = {MemberToolMaintenanceSession.KeyNamespace}::oid AND objid = {slot}::oid AND objsubid = 2
            """).SingleAsync();
}
