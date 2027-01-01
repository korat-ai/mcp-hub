using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record ReceiverExitReady(int Pid, string Database, Guid Organization, Guid Activation,
        string Handle, Guid Receiver) : IExitCheckpoint;

    private static string ReceiverReadyFile(string stage) => $"receiver-exit.{stage}.ready";
    private static readonly TimeSpan FirstReceiverRetry = TimeSpan.FromMilliseconds(250);

    private static async Task CheckReceiverExitAsync()
    {
        foreach (var stage in new[] { "before", "after", "open-index" })
        {
            var (ready, original) = await CheckProcessExitAsync<ReceiverExitReady, (DateTimeOffset, DateTimeOffset?)>(
                ReceiverReadyFile(stage), ["receiver-exit", stage],
                (item, db, _, ct) => ReadReceiverExitAsync(item, db, stage, resumed: false, ct));

            await CheckReceiverResumeAsync(ready, stage);
            DateTimeOffset? retryDueAt = null;
            if (stage == "open-index")
            {
                retryDueAt = await WaitForReceiverRetryAsync(ready, original);
                await CheckReceiverResumeAsync(ready, stage, retry: true);
            }
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, _, ct) => ReadReceiverExitAsync(item, db, stage, resumed: true, ct, retryDueAt: retryDueAt));
            Assert.Equal(original, after);
            Signal($"receiver-exit.{stage}", stage switch
            {
                "before" => "confirmation-required",
                "after" => "completed-once",
                "open-index" => "rechecked-closed-index-confirmation-required",
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            });
        }
        foreach (var sample in ReceiverNeighborCases)
        {
            await CheckReceiverNeighborsAsync(sample);
            Signal($"receiver-exit.{sample.Stage}", sample.Receipt);
        }
    }

    // The queue uses the PostgreSQL clock. Wait for the actual saved deadline in a read-only
    // connection, without changing either the schedule or the original receiver's evidence.
    private static Task<DateTimeOffset> WaitForReceiverRetryAsync(ReceiverExitReady ready,
        (DateTimeOffset, DateTimeOffset?) original) =>
        ReadExitSnapshotAsync(ready, async (item, db, _, ct) =>
        {
            Assert.Equal(original, await ReadReceiverExitAsync(item, db, "open-index", resumed: true, ct,
                expectedDelay: FirstReceiverRetry));
            var dueAt = await db.Set<MemberInvalidationSchedule>().Select(s => s.DueAt).SingleAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM ({dueAt} - clock_timestamp()))::double precision))
                """, ct);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT clock_timestamp() >= {dueAt} AS "Value"
                """).SingleAsync(ct));
            return dueAt;
        });

    // Only a new process with an empty registry gets to try completing the withdrawal.
    private static Task CheckReceiverResumeAsync(ReceiverExitReady ready, string stage, bool retry = false) =>
        WithTestChildAsync([retry ? "receiver-retry" : "receiver-resume", stage], async (child, exit) =>
        {
            Assert.NotEqual(ready.Pid, child.Id);
            await exit.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, child.ExitCode);
            return child.ExitCode;
        });

    private static async Task<(DateTimeOffset, DateTimeOffset?)> ReadReceiverExitAsync(
        ReceiverExitReady ready, KoratDbContext db, string stage, bool resumed, CancellationToken ct,
        TimeSpan? expectedDelay = null, DateTimeOffset? retryDueAt = null)
    {
        var neighbor = NeighborCase(stage);
        var neighbors = neighbor is not null || IsTransferExit(stage);
        var confirmed = stage == "after";
        var opening = await db.Set<MemberHandleIntent>().AsNoTracking()
            .SingleAsync(h => !neighbors || h.ActivationId == ready.Activation, ct);
        var index = await db.Set<MemberConsumerRegistration>().AsNoTracking()
            .SingleAsync(i => !neighbors || i.Handle == ready.Handle, ct);
        var receiver = await db.Set<MemberReceiverStop>().AsNoTracking()
            .SingleAsync(s => !neighbors || s.Handle == ready.Handle, ct);
        Assert.Equal((ready.Handle, ready.Activation), (opening.Handle, opening.ActivationId));
        Assert.Equal((ready.Handle, ready.Receiver, opening.ConsumerId), (index.Handle, index.ReceiverId, index.ConsumerId));
        Assert.Equal(stage != "open-index" || resumed, index.Closed);
        Assert.Equal((ready.Handle, ready.Receiver), (receiver.Handle, receiver.ReceiverId));
        Assert.NotNull(receiver.StartedAt);
        Assert.Null(receiver.BlockedAt);
        Assert.Equal(confirmed, receiver.DrainedAt.HasValue);
        Assert.False(await db.Set<MemberResponseWrite>().AnyAsync(ct));
        if (!IsTransferExit(stage))
        {
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(b => !neighbors || b.Handle == ready.Handle, ct));
            Assert.False(await db.Set<MemberTransferAttempt>().AnyAsync(ct));
        }

        var check = await db.Set<MemberInvalidationObservation>().AsNoTracking().SingleOrDefaultAsync(ct);
        if (resumed && confirmed)
        {
            await AssertInvalidationCompletionAsync(db, ready.Activation, ct);
            Assert.Null(check);
        }
        else
        {
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == ready.Activation, ct);
            Assert.NotNull(activation.RevokedAt);
            if (neighbor is not null) Assert.Equal(neighbor.Reason, activation.RevocationReason);
            Assert.Null(activation.InvalidationCompletedAt);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));
            var work = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((ready.Organization, ready.Activation), (work.OrganizationId, work.ActivationId));
            Assert.Null(work.ClaimId);
            if (!resumed) Assert.Null(check);
            else
            {
                Assert.NotNull(check);
                Assert.Equal((ready.Organization, ready.Activation, "confirmation", false),
                    (check.OrganizationId, check.ActivationId, check.Reason, check.HistoryIncomplete));
                if (retryDueAt is { } dueAt) Assert.True(check.CheckedAt >= dueAt);
                var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
                Assert.Equal(ready.Organization, schedule.OrganizationId);
                // A short retry can become due between saving the work and rescheduling
                // the organization. The queue then moves the organization to database now.
                if (expectedDelay == FirstReceiverRetry && schedule.DueAt > work.DueAt)
                {
                    var now = await db.Database.SqlQueryRaw<DateTimeOffset>(
                        """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
                    Assert.True(schedule.DueAt <= now);
                }
                else Assert.Equal(work.DueAt, schedule.DueAt);
                var delay = expectedDelay ?? TimeSpan.FromHours(1);
                Assert.InRange(work.DueAt - check.CheckedAt, delay, delay + TimeSpan.FromMinutes(1));
            }
        }
        return (receiver.StartedAt.Value, receiver.DrainedAt);
    }
}
