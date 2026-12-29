using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record RecoveryCase(string State, bool Held)
    {
        public string Name => Held ? $"held-{State}" : State;
        public string ReadyFile => $"recovery-exit.{Name}.ready";
    }

    private static readonly RecoveryCase[] RecoveryCases =
        [new("pending", false), new("skipped", false), new("pending", true), new("skipped", true)];

    private sealed record RecoveryLease(Guid Claim, DateTimeOffset Due);
    private sealed record RecoveryReady(int Pid, string Database, Guid Attempt, RecoveryLease? Lease) : IExitCheckpoint;

    private static async Task CheckRecoveryExitAsync()
    {
        foreach (var sample in RecoveryCases)
        {
            var (ready, before) = await CheckProcessExitAsync<RecoveryReady, WithdrawalStart>(
                sample.ReadyFile, ["recovery-exit", sample.Name],
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, sample, db, resumed: false, ct));

            // No recovery host exists until the original process has exited.
            await WithTestChildAsync(["recovery-resume", sample.Name], async (child, exit) =>
            {
                Assert.NotEqual(ready.Pid, child.Id);
                await exit.WaitAsync(TimeSpan.FromSeconds(45));
                Assert.Equal(0, child.ExitCode);
                return child.ExitCode;
            });
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, _, ct) => ReadWithdrawalStartAsync(item, sample, db, resumed: true, ct));
            Assert.Equal(before, after);
            var result = sample.State == "pending" ? "confirmation-required" : "completed-once";
            Signal($"recovery-exit.{sample.Name}", sample.Held ? "expired-" + result : result);
        }
    }

    private sealed record WithdrawalStart(StartHistory History, DateTimeOffset Revoked)
    {
        public override string ToString() => nameof(WithdrawalStart);
    }

    private static async Task<WithdrawalStart> ReadWithdrawalStartAsync(RecoveryReady ready, RecoveryCase sample,
        KoratDbContext db, bool resumed, CancellationToken ct)
    {
        Assert.Equal(sample.Held, ready.Lease is not null);
        var start = await db.Set<MemberActionStart>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(ready.Attempt, start.AttemptId);
        Assert.NotEqual(Guid.Empty, start.ReservationId);
        Assert.Equal(sample.State, start.State);
        Assert.Equal(sample.State == "skipped", start.FinishedAt.HasValue);
        Assert.False(await db.Set<MemberActionOutput>().AnyAsync(ct));
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
        Assert.Equal((start.ActivationId, start.GrantId), (activation.Id, activation.GrantId));
        Assert.NotNull(activation.RevokedAt);
        var observation = await db.Set<MemberInvalidationObservation>().AsNoTracking().SingleOrDefaultAsync(ct);

        if (resumed && sample.State == "skipped")
        {
            await AssertInvalidationCompletionAsync(db, activation.Id, ct);
            Assert.Null(observation);
        }
        else
        {
            await ReadPendingCompletionAsync(db, ct);
            var task = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal((start.OrganizationId, activation.Id), (task.OrganizationId, task.ActivationId));
            if (!resumed && ready.Lease is { } lease)
            {
                Assert.NotEqual(Guid.Empty, lease.Claim);
                Assert.Equal(lease.Claim, task.ClaimId);
                Assert.Equal(lease.Due, task.DueAt);
            }
            else Assert.Null(task.ClaimId);
            if (resumed || sample.Held)
            {
                var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
                Assert.Equal((task.OrganizationId, task.DueAt), (schedule.OrganizationId, schedule.DueAt));
            }
            if (resumed)
            {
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
