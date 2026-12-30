using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record ReceiverExitReady(int Pid, string Database, Guid Organization, Guid Activation,
        string Handle, Guid Receiver) : IExitCheckpoint;

    private static string ReceiverReadyFile(string stage) => $"receiver-exit.{stage}.ready";

    private static async Task CheckReceiverExitAsync()
    {
        foreach (var stage in new[] { "before", "after", "open-index" })
        {
            var (ready, original) = await CheckProcessExitAsync<ReceiverExitReady, (DateTimeOffset, DateTimeOffset?)>(
                ReceiverReadyFile(stage), ["receiver-exit", stage],
                (item, db, _, ct) => ReadReceiverExitAsync(item, db, stage, resumed: false, ct));

            await CheckReceiverResumeAsync(ready, stage);
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, _, ct) => ReadReceiverExitAsync(item, db, stage, resumed: true, ct));
            Assert.Equal(original, after);
            Signal($"receiver-exit.{stage}", stage switch
            {
                "before" => "confirmation-required",
                "after" => "completed-once",
                "open-index" => "recovery-closed-index-confirmation-required",
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            });
        }
        await CheckReceiverNeighborsAsync();
        Signal("receiver-exit.neighbors", "fresh-replies-original-pending");
    }

    // Only a new process with an empty registry gets to try completing the withdrawal.
    private static Task CheckReceiverResumeAsync(ReceiverExitReady ready, string stage) =>
        WithTestChildAsync(["receiver-resume", stage], async (child, exit) =>
        {
            Assert.NotEqual(ready.Pid, child.Id);
            await exit.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, child.ExitCode);
            return child.ExitCode;
        });

    private static async Task<(DateTimeOffset, DateTimeOffset?)> ReadReceiverExitAsync(
        ReceiverExitReady ready, KoratDbContext db, string stage, bool resumed, CancellationToken ct)
    {
        var neighbors = stage == "neighbors";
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
        Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(b => !neighbors || b.Handle == ready.Handle, ct));
        Assert.False(await db.Set<MemberResponseWrite>().AnyAsync(ct));
        Assert.False(await db.Set<MemberTransferAttempt>().AnyAsync(ct));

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
                var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
                Assert.Equal((ready.Organization, work.DueAt), (schedule.OrganizationId, schedule.DueAt));
                Assert.InRange(work.DueAt - check.CheckedAt, TimeSpan.FromHours(1), TimeSpan.FromMinutes(61));
            }
        }
        return (receiver.StartedAt.Value, receiver.DrainedAt);
    }
}
