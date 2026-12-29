using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record RecoveryReady(int Pid, string Database, Guid Attempt) : IExitCheckpoint;
    private static string RecoveryReadyFile(string stage) => $"recovery-exit.{stage}.ready";

    private static async Task CheckRecoveryExitAsync()
    {
        foreach (var stage in new[] { "pending", "skipped" })
        {
            var (ready, before) = await CheckProcessExitAsync<RecoveryReady, WithdrawalStart>(
                RecoveryReadyFile(stage), ["recovery-exit", stage],
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, stage, db, resumed: false, ct));

            // No recovery host exists until the original process has exited.
            var code = await WithTestChildAsync(["recovery-resume", stage], async (child, exit) =>
            {
                Assert.NotEqual(ready.Pid, child.Id);
                await exit.WaitAsync(TimeSpan.FromSeconds(45));
                return child.ExitCode;
            });
            Assert.Equal(0, code);
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, stage, db, resumed: true, ct));
            Assert.Equal(before, after);
            Signal($"recovery-exit.{stage}", stage == "pending" ? "confirmation-required" : "completed-once");
        }
    }

    private sealed record WithdrawalStart(StartHistory History, DateTimeOffset Revoked)
    {
        public override string ToString() => nameof(WithdrawalStart);
    }

    private static async Task<WithdrawalStart> ReadWithdrawalStartAsync(RecoveryReady ready, string stage,
        KoratDbContext db, bool resumed, CancellationToken ct)
    {
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(ready.Attempt, start.AttemptId);
        Assert.NotEqual(Guid.Empty, start.ReservationId);
        Assert.Equal(stage, start.State);
        Assert.Equal(stage == "skipped", start.FinishedAt.HasValue);
        Assert.False(await db.Set<MemberActionOutput>().AnyAsync(ct));
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
        Assert.Equal((start.ActivationId, start.GrantId), (activation.Id, activation.GrantId));
        Assert.NotNull(activation.RevokedAt);
        var observation = await db.Set<MemberInvalidationObservation>().AsNoTracking().SingleOrDefaultAsync(ct);

        if (resumed && stage == "skipped")
        {
            await AssertInvalidationCompletionAsync(db, activation.Id, ct);
            Assert.Null(observation);
        }
        else
        {
            await ReadPendingCompletionAsync(db, ct);
            var task = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((start.OrganizationId, activation.Id), (task.OrganizationId, task.ActivationId));
            Assert.Null(task.ClaimId);
            if (resumed)
            {
                var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
                Assert.Equal((task.OrganizationId, task.DueAt), (schedule.OrganizationId, schedule.DueAt));
                Assert.NotNull(observation);
                Assert.Equal((task.OrganizationId, task.ActivationId, "confirmation", false),
                    (observation.OrganizationId, observation.ActivationId, observation.Reason, observation.HistoryIncomplete));
                Assert.InRange(task.DueAt - observation.CheckedAt, TimeSpan.FromHours(1), TimeSpan.FromMinutes(61));
            }
            else Assert.Null(observation);
        }

        return new(ReadStartHistory(start), activation.RevokedAt.Value);
    }
}
