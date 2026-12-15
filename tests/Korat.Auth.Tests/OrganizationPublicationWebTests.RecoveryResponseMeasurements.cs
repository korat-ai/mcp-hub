using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberRecoveryWorkerReportsUncertaintyForAPendingResponseWithoutOtherWork() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle, ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var parent = await db.Set<MemberHandleIntent>().SingleAsync(ct);
            Assert.Equal(1, await InsertResponseAttemptAsync(db, parent, Guid.NewGuid()));
            await opening.Withdraw();

            var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
            using var history = new RecoveryMeasurements(name: "korat.member.recovery.response.handles");
            using var turns = new RecoveryMeasurements();
            var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            var registry = RecoveryRegistry();
            using var worker = RecoveryWorkerHost(opening.Databases, clock, _ => registry, _ => peer,
                (_, _) => throw new InvalidOperationException("No upstream session."));
            await worker.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                history.AssertMeasurements(("pending", 1));
                turns.AssertOutcomes("checkpointed", "checkpointed", "uncertain");
                await AssertRestartStillPendingAsync(opening);
            }
            finally { await worker.StopAsync(ct); }
        });

    [Fact]
    public Task MemberRecoveryWorkerMeasuresResponseHandlesOnlyAfterSavingThePage() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MemberHttpExecutionsMigration, ct);
            await InsertPreResponseHandleAsync(opening);
            await migrator.MigrateAsync(MemberResponseWritesMigration, ct);

            var pending = MintIntentHandle();
            var alsoPending = MintIntentHandle();
            var returned = MintIntentHandle();
            foreach (var handle in new[] { pending, alsoPending, returned, MintIntentHandle() })
                Assert.True(await opening.HandleAsync(handle, ct));
            // The counter observes handles on a page. Multiple backend children and response
            // attempts for one handle must leave its contribution at one.
            Assert.True(await opening.BackendAsync(pending, SessionId.New(), ct));
            Assert.True(await opening.BackendAsync(pending, SessionId.New(), ct));
            var intents = await db.Set<MemberHandleIntent>().AsNoTracking().ToDictionaryAsync(h => h.Handle, ct);
            foreach (var handle in new[] { pending, pending, alsoPending, returned })
                Assert.Equal(1, await InsertResponseAttemptAsync(db, intents[handle], Guid.NewGuid()));
            Assert.Equal(1, await db.Set<MemberResponseWrite>().Where(w => w.Handle == returned)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.ConfirmedAt, w => (DateTimeOffset?)w.ReservedAt), ct));

            await opening.Withdraw();
            var closes = 0;
            var claimReplaced = false;
            async Task<bool> TerminateAsync()
            {
                if (++closes == 1)
                {
                    await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                    claimReplaced = await new MemberInvalidationQueue(opening.Databases)
                        .ClaimAsync(TimeSpan.FromMinutes(1), ct) is not null;
                }
                return true;
            }
            var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    ? TerminateAsync() : throw new NotSupportedException(method.Name));

            using var measurements = new RecoveryMeasurements(throwAfterRecord: true,
                name: "korat.member.recovery.response.handles");
            using var turns = new RecoveryMeasurements();
            var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            var registry = RecoveryRegistry();
            using var worker = RecoveryWorkerHost(opening.Databases, clock, _ => registry, _ => peer,
                (_, _) => throw new InvalidOperationException("Fixture has no backend session."));
            await worker.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
                Assert.True(claimReplaced);
                Assert.Equal(5, closes);
                measurements.AssertMeasurements();
                turns.AssertOutcomes("checkpointed", "checkpointed", "lost_claim");

                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                Assert.Equal(10, closes);
                measurements.AssertMeasurements(("pending", 2), ("returned", 1), ("no_writes", 1), ("unknown", 1));
                turns.AssertOutcomes("checkpointed", "checkpointed", "lost_claim", "uncertain");
            }
            finally { await worker.StopAsync(ct); }
        });
}
