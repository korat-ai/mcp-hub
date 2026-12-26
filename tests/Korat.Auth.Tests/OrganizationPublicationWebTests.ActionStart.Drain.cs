using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Threading.RateLimiting;
using Korat.Cloud.Gateways;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Observe the very lease used by the FIFO, including after the worker
    // disappears from the proxy's active-consumer dictionary.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_egressLimiter")]
    private static extern ref ConcurrencyLimiter ActionStartLimiter(HttpMcpProxyGrain proxy);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActionStartFailedAcknowledgementsKeepWorkerUntilHttpReturns(bool committed)
    {
        var loss = new LoseStartSettlementReply();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var ct = source.Token;
            var ticket = await QueuedTicketAsync(source);
            var first = QueuedOffer(ticket, 371);
            var next = QueuedOffer(ticket, 372);
            var execution = Assert.IsType<HttpMcpProxyGrain.ConsumerExecution>(queue.Proxy.ObserveExecution(
                new(first.Evidence.SessionId), new(first.Evidence.ConnectionId)));
            Assert.Equal(first.Evidence.Worker.ExecutionId, execution.ExecutionId);
            var notifications = Assert.IsAssignableFrom<Task>(queue.NotificationRead);
            var limiter = ActionStartLimiter(queue.Proxy);
            long Permits() => limiter.GetStatistics()!.CurrentAvailablePermits;
            var initial = Permits();
            var entered = NewStopSignal();
            var cancelled = NewStopSignal();
            var release = NewStopSignal();
            var returned = NewStopSignal();
            queue.HoldResponse = async (id, token) =>
            {
                if (id != first.RequestId) return;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task; // A remote read need not cooperate with request cancellation.
                returned.TrySetResult();
            };

            await using var db = await OpenActionPolicyDatabaseAsync(source.Card.WriterServices);
            var original = db.Set<MemberHttpExecution>().AsNoTracking().Where(row =>
                row.SessionId == first.Evidence.SessionId && row.ExecutionId == execution.ExecutionId);
            // Sequence increments survive both rollbacks. The database is private to this case.
            if (!committed)
                await db.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE synthetic_start_acks;
                CREATE FUNCTION fail_start_ack() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM nextval('synthetic_start_acks');
                    RAISE EXCEPTION 'Synthetic lost start acknowledgement' USING ERRCODE = '23514';
                END; $$;
                CREATE CONSTRAINT TRIGGER fail_start_ack AFTER UPDATE ON "MemberActionStarts"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."RequestId" = 371 AND NEW."State" = 'started')
                    EXECUTE FUNCTION fail_start_ack();
                """, ct);

            Task shutdown;
            try
            {
                var started = queue.ForwardAsync(first);
                await entered.Task.WaitAsync(ct);
                var queued = queue.ForwardAsync(next);
                Assert.Equal(FrameForwardOutcome.Delivered, await started.WaitAsync(ct));
                Assert.Same(cancelled.Task, await Task.WhenAny(cancelled.Task, queued).WaitAsync(ct));
                if (committed)
                    Assert.Equal(new[] { 1, 0 }, loss.Affected);
                else
                    Assert.Equal(2L, await db.Database.SqlQueryRaw<long>(
                        """SELECT last_value AS "Value" FROM synthetic_start_acks""").SingleAsync(ct));
                Assert.False(queued.IsCompleted);
                Assert.False(returned.Task.IsCompleted);
                Assert.Equal(initial - 1, Permits());
                queue.AssertReceived(source, 371);

                shutdown = source.CloseForIdleAsync();
                await notifications.WaitAsync(ct);
                Assert.Equal(FrameForwardOutcome.DeliveryUnknown, await queued.WaitAsync(ct));
                Assert.Null(queue.Proxy.ObserveExecution(execution.SessionId, execution.ConnectionId));
                Assert.Null((await original.SingleAsync(ct)).ConfirmedAt);
                Assert.False(execution.Stopped.IsCompleted);
                Assert.False(shutdown.IsCompleted);
                Assert.False(returned.Task.IsCompleted);
                Assert.Equal(initial - 1, Permits());
            }
            finally { release.TrySetResult(); }

            await shutdown.WaitAsync(ct);
            Assert.True(returned.Task.IsCompletedSuccessfully);
            Assert.True(execution.Stopped.IsCompletedSuccessfully);
            Assert.NotNull((await original.SingleAsync(ct)).ConfirmedAt);
            Assert.Equal(initial, Permits());
            await AssertNeverStartedAsync(source, next);
            queue.AssertReceived(source, 371);
            var pending = await db.Set<MemberActionStart>().AsNoTracking()
                .SingleAsync(row => row.AttemptId == first.AttemptId, ct);
            Assert.Equal(committed ? "started" : "pending", pending.State);
            Assert.Equal(committed, pending.FinishedAt.HasValue);
        }), reviewSeconds: 3600, restrictedEnrollment: true, pause: committed ? loss : null);
    }

    // The first autocommit has actually changed the row when the driver
    // loses the reply. Its identical second write affects zero rows.
    private sealed class LoseStartSettlementReply : DbCommandInterceptor
    {
        internal List<int> Affected { get; } = [];

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("""UPDATE "MemberActionStarts" SET""", StringComparison.Ordinal))
            {
                Affected.Add(result);
                throw new IOException("Synthetic lost settlement reply.");
            }
            return new(result);
        }
    }
}
