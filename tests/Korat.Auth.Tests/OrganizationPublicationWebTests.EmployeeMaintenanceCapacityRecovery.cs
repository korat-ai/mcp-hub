using System.Data;
using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Inject a missing reply *after* PostgreSQL commits. Facts checked by the
    // test use another connection. No network client or clock guesses the outcome.
    private sealed class LoseCapacityReply(bool connectionDisposed = false) : DbTransactionInterceptor
    {
        private int _commits;
        private Func<Task>? _afterCommit;
        internal Func<Task>? OnRecoveryStart;

        internal void Arm(int commit, Func<Task> afterCommit)
        {
            _afterCommit = afterCommit;
            _commits = commit;
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            if (_afterCommit is null || Interlocked.Decrement(ref _commits) != 0) return;
            var callback = Interlocked.Exchange(ref _afterCommit, null)!;
            await callback();
            if (connectionDisposed) throw new ObjectDisposedException("synthetic connection");
            throw new IOException("Missing synthetic commit reply.");
        }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData data, DbTransaction result, CancellationToken ct = default)
        {
            if (result.IsolationLevel == IsolationLevel.ReadCommitted && OnRecoveryStart is { } callback)
                await callback().WaitAsync(ct);
            return result;
        }
    }

    [Fact]
    public Task EmployeeMaintenanceCapacityLostBeginReplyRecoversWhenFinishStoreReturns()
    {
        var fault = new LoseCapacityReply();
        return WithEmployeeListStatusAsync(async card =>
        {
            var previous = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var org = previous.OrganizationId;
            Guid lostRevision = default;
            fault.Arm(2, async () =>
            {
                lostRevision = (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Revision;
                Assert.NotEqual(previous.Revision, lostRevision);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, org));
                await card.Db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE public."SyntheticEmployeeObservationSlots" RENAME TO "OfflineObservationSlots"
                    """);
            });

            var result = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Unavailable, result.Status);
            Assert.NotEqual(Guid.Empty, lostRevision);
            Assert.Equal(1, await card.Db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM public."OfflineObservationSlots"
                WHERE "OrganizationId" = {org} AND "AttemptId" = {lostRevision}
                """).SingleAsync());
            await card.Db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE public."OfflineObservationSlots" RENAME TO "SyntheticEmployeeObservationSlots"
                """);
            // The live host recovers without a new request or a supervisor.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (await ActiveEmployeeObservationsAsync(card.Db, org) != 0)
                await Task.Delay(40, deadline.Token);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.CompleteAsync(card.Scope, lostRevision,
                ObserveDefinitions(EmployeeListDefinition), default, allowStreamRetry: true)).Status);
            AssertToolObservationReviewAgeSlots(previous, await ReadToolObservationCompletionAsync(card.Db, card.Scope));
            await AssertCapacityRecoveryAsync(card);
        }, reviewSeconds: 120, maintenance: true, budget: true, capacity: true, writerInterceptor: fault);
    }

    [Fact]
    public Task EmployeeMaintenanceCapacityFinishWaitsForAnUnresolvedSlotCommit() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var org = (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).OrganizationId;
            var attempt = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, attempt.Status);
            var completed = await card.Observer.CompleteAsync(card.Scope, attempt.Revision,
                ObserveDefinitions(EmployeeListDefinition), default);
            Assert.Equal(MemberToolStatus.Current, completed.Status);
            var worker = Assert.IsType<Guid>(card.MaintenanceGate.ObservationWorkerId);
            var activation = card.Scope.Pin.ActivationId;
            // Reproduce the two PostgreSQL versions of a committing Begin on the
            // already verified request. No pages remain. Only the synthetic slot
            // is staged: the real finish still uses its original admission handle.
            Assert.Equal(1, await card.Db.Database.ExecuteSqlAsync($"""
                UPDATE public."SyntheticEmployeeObservationSlots" SET "WorkerId" = NULL, "AttemptId" = NULL,
                    "ActivationId" = NULL, "Revision" = NULL, "StartedAt" = NULL
                WHERE "OrganizationId" = {org} AND "WorkerId" = {worker} AND "AttemptId" = {attempt.Revision}
                """));
            var factory = card.WriterServices.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await using var monitor = await factory.CreateDbContextAsync();
            await using var delayed = await card.Db.Database.BeginTransactionAsync();
            Assert.Equal(1, await card.Db.Database.ExecuteSqlAsync($"""
                UPDATE public."SyntheticEmployeeObservationSlots" SET "WorkerId" = {worker},
                    "ActivationId" = {activation}, "AttemptId" = {attempt.Revision},
                    "Revision" = {attempt.Revision}, "StartedAt" = clock_timestamp()
                WHERE "OrganizationId" = {org} AND "WorkerId" IS NULL
                """));
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(monitor, org));
            var finish = card.Observer.FinishObservationAsync(card.Scope, attempt);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!await card.Db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity a WHERE a.datname = current_database()
                    AND pg_backend_pid() = ANY(pg_blocking_pids(a.pid))) AS "Value"
                """).SingleAsync(limit.Token))
            {
                Assert.False(finish.IsCompleted);
                await Task.Delay(10, limit.Token);
            }
            Assert.False(finish.IsCompleted);
            await delayed.CommitAsync();
            await finish.WaitAsync(limit.Token);
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(monitor, org));
        }, reviewSeconds: 120, maintenance: true, budget: true, capacity: true);

    [Fact]
    public Task EmployeeMaintenanceCapacityLostFinishReplyCannotReleaseReplacement()
    {
        var fault = new LoseCapacityReply(connectionDisposed: true);
        return WithEmployeeListStatusAsync(async card =>
        {
            var previous = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var original = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, original.Status);
            var sibling = card.Scope with { ObserverId = Guid.NewGuid() };
            var installation = card.MaintenanceGate.InstallationId;
            var worker = Guid.NewGuid();
            await RegisterEmployeeWorkerAsync(card.Db, installation, worker);
            await using var peerGate = new MemberToolMaintenanceGate(installation, true, worker);
            await using var scope = card.ReaderServices.CreateAsyncScope();
            await using var peerServices = new ServiceCollection()
                .AddScoped(_ => ActivatorUtilities.CreateInstance<OrganizationPublications>(scope.ServiceProvider, peerGate))
                .AddSingleton<MemberToolObserver>().BuildServiceProvider();
            var peer = peerServices.GetRequiredService<MemberToolObserver>();
            var releases = 0;
            // Independent worker maps force the original retry to inspect the
            // replacement in PostgreSQL rather than short-circuit locally.
            fault.OnRecoveryStart = () => { Interlocked.Increment(ref releases); return Task.CompletedTask; };
            MemberToolReading? replacement = null;
            fault.Arm(1, async () =>
            {
                Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, previous.OrganizationId));
                replacement = await peer.BeginAsync(sibling, default);
            });
            await card.Observer.FinishObservationAsync(card.Scope, original);
            Assert.Equal(2, Volatile.Read(ref releases));
            fault.OnRecoveryStart = null;
            Assert.NotNull(replacement);
            Assert.Equal(MemberToolStatus.Pending, replacement!.Status);
            try
            {
                await card.Observer.FinishObservationAsync(card.Scope, original);
                await peer.FinishObservationAsync(card.Scope, replacement);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, previous.OrganizationId));
                Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.CompleteAsync(card.Scope, original.Revision,
                    ObserveDefinitions(EmployeeListDefinition), default)).Status);
                Assert.Equal(MemberToolStatus.Current, (await peer.CompleteAsync(sibling, replacement.Revision,
                    ObserveDefinitions(EmployeeListDefinition), default)).Status);
            }
            finally { await peer.FinishObservationAsync(sibling, replacement); }
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, previous.OrganizationId));
        }, reviewSeconds: 120, maintenance: true, budget: true, capacity: true, writerInterceptor: fault);
    }

    [Fact]
    public Task EmployeeMaintenanceCapacityShutdownJoinsPendingRecoveryAndRetainsUnconfirmedSlot()
    {
        var fault = new LoseCapacityReply();
        return WithEmployeeListStatusAsync(async card =>
        {
            var previous = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var attempt = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, attempt.Status);
            await card.Db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE public."SyntheticEmployeeObservationSlots" RENAME TO "OfflineObservationSlots"
                """);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tries = 0;
            fault.OnRecoveryStart = () =>
            {
                if (Interlocked.Increment(ref tries) != 3) return Task.CompletedTask;
                started.SetResult();
                return resume.Task;
            };
            try
            {
                await card.Observer.FinishObservationAsync(card.Scope, attempt);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
                var stopped = card.MaintenanceGate.DisposeAsync().AsTask();
                Assert.False(stopped.IsCompleted);
                resume.TrySetResult();
                await stopped.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(3, Volatile.Read(ref tries));
            }
            finally
            {
                resume.TrySetResult();
                fault.OnRecoveryStart = null;
                await card.Db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE public."OfflineObservationSlots" RENAME TO "SyntheticEmployeeObservationSlots"
                    """);
            }
            Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, previous.OrganizationId));
        }, reviewSeconds: 120, maintenance: true, budget: true, capacity: true, writerInterceptor: fault);
    }
}
