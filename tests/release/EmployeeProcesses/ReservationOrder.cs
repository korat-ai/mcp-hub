using System.Data;
using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record HeldReservation(int BackendPid, IsolationLevel? Isolation);

    private sealed class PauseReservation : DbCommandInterceptor
    {
        private Guid _activation;
        private int _attempts;
        internal int Attempts => Volatile.Read(ref _attempts);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<HeldReservation> Held { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Arm(Guid activation) => _activation = activation;
        internal void Release() => _release.TrySetResult();

        private async Task PauseAsync(DbCommand command, CancellationToken ct)
        {
            // EF SaveChanges may use a reader, whereas ExecuteSqlAsync uses a
            // non-query command. Both reach this gate immediately before INSERT.
            if (_activation == Guid.Empty ||
                !command.CommandText.Contains("INSERT INTO \"MemberToolReadHeads\"", StringComparison.Ordinal) ||
                !command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == _activation))
                return;
            Interlocked.Increment(ref _attempts);
            if (Held.TrySetResult(new(((NpgsqlConnection)command.Connection!).ProcessID,
                    command.Transaction?.IsolationLevel)))
                await _release.Task.WaitAsync(ct);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await PauseAsync(command, ct);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            await PauseAsync(command, ct);
            return result;
        }
    }

    private static Task CheckReservationOrderAsync()
    {
        var pause = new PauseReservation();
        return WithWriterPairAsync(sameGrant: false, capacity: true, async pair =>
        {
            var db = pair.Database;
            var services = pair.Setup.Services;
            await BindMaintenanceInstallationAsync(db, services, pair.Organization);
            var first = pair.Remote.NewScope();
            var second = pair.Neighbor.NewScope();
            Assert.NotEqual(first.Pin.AccountId, second.Pin.AccountId);
            Assert.NotEqual(first.Pin.ActivationId, second.Pin.ActivationId);
            Assert.NotEqual(first.SessionId, second.SessionId);
            var observer = services.GetRequiredService<MemberToolObserver>();

            async Task<MemberToolObservation> ConfirmAsync(MemberToolScope scope, Guid organization, Guid prior)
            {
                var stored = await ReadToolObservationCompletionAsync(db, scope);
                Assert.Equal((organization, scope.Pin.GrantId, scope.SessionId, scope.ObserverId),
                    (stored.OrganizationId, stored.GrantId, stored.SessionId, stored.ObserverId));
                Assert.NotEqual(prior, stored.Revision);
                Assert.True(scope.Confirms(stored.Revision));
                Assert.Equal("current", stored.Status);
                Assert.NotNull(stored.SnapshotId);
                var reading = await observer.ReadAsync(scope, default);
                Assert.Equal(MemberToolStatus.Current, reading.Status);
                Assert.Equal(stored.Revision, reading.Revision);
                Assert.Equal(stored.SnapshotId, reading.SnapshotId);
                Assert.NotNull(reading.Snapshot);
                Assert.Equal(new[] { "read_guide", "read_history" }, reading.Snapshot.Names.Order());
                await AssertEmployeeBudgetDecisionAsync(db, scope.Pin.ActivationId, stored.Revision, "saved");
                return stored;
            }

            // Each new backend starts fresh on the same authorized session.
            // Prior snapshots reveal a silently skipped attempt.
            await ReadCapacityCatalogAsync(services, first, pair.Remote.ConnectionId, true);
            var beforeFirst = await ConfirmAsync(first, pair.Organization, Guid.Empty);
            await ReadCapacityCatalogAsync(services, second, pair.Neighbor.ConnectionId, true);
            var beforeSecond = await ConfirmAsync(second, pair.OtherOrganization, Guid.Empty);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());

            pause.Arm(first.Pin.ActivationId);
            var firstListing = ReadCapacityCatalogAsync(services, first, pair.Remote.ConnectionId, true);
            MemberToolObservation completedSecond;
            try
            {
                // In the SELECT-then-INSERT implementation, the first writer
                // has already read the empty heads relation when the gate fires.
                var held = await pause.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(IsolationLevel.Serializable, held.Isolation);
                Assert.False(firstListing.IsCompleted);
                Assert.True(await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_stat_activity
                        WHERE pid = {held.BackendPid} AND datname = current_database()
                          AND state = 'idle in transaction' AND xact_start IS NOT NULL) AS "Value"
                    """).SingleAsync());
                Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());

                await ReadCapacityCatalogAsync(services, second, pair.Neighbor.ConnectionId, true);
                completedSecond = await ConfirmAsync(second, pair.OtherOrganization, beforeSecond.Revision);
                Assert.False(firstListing.IsCompleted);
                Assert.Equal(beforeFirst.Revision, (await ReadToolObservationCompletionAsync(db, first)).Revision);
                Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
            }
            finally
            {
                pause.Release();
                await firstListing;
            }

            await ConfirmAsync(first, pair.Organization, beforeFirst.Revision);
            Assert.Equal(1, pause.Attempts);
            var finalSecond = await ConfirmAsync(second, pair.OtherOrganization, beforeSecond.Revision);
            Assert.Equal(completedSecond.Revision, finalSecond.Revision);
            Assert.Equal(completedSecond.SnapshotId, finalSecond.SnapshotId);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.Organization));
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(db, pair.OtherOrganization));
            await AssertNoHeldSlotAsync(db);
            await AssertNoBudgetLocksAsync(db);
        }, observer: pause);
    }
}
