using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TransferHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.TransferHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task TransferRecoverySealingAnIndexCannotMissAnAttemptThatCommitsWhileItWaits() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var target = await CreateTransferTargetAsync(opening);
            await using var blocker = await opening.Databases.CreateDbContextAsync(ct);
            await using var reservation = await blocker.Database.BeginTransactionAsync(ct);
            Assert.Equal(1, await target.ReserveAsync(blocker, Guid.NewGuid(), ct: ct));
            // The sender holds the open registration until its reservation commits.
            await opening.Withdraw();
            var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
            progress.BackendAfter = "";
            var scan = new MemberOpeningRecovery(opening.Databases)
                .SealMissingAsync(progress, opening.Pin.GrantId, 64, ct);
            try
            {
                await WaitForActivationLockAsync(blocker, 1, ct, scan);
                Assert.False(scan.IsCompleted);
            }
            finally { await reservation.CommitAsync(ct); }

            // An older snapshot must be abandoned. A second pass closes
            // the index and sees the first sender's pending handoff.
            var stale = await scan.WaitAsync(ct);
            Assert.True(stale is null, $"Reservation wait produced {stale?.Items.Single().Registration} with {stale?.Items.Single().Transfers}.");
            var item = Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items);
            Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Closed, item.Registration);
            Assert.Equal(TransferHistory.Pending, item.Transfers);
        });

    [Fact]
    public Task TransferRecoveryDoesNotInferCoverageOnThePreviousSchemaOrAfterUpgrade() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(ConsumerIndexMigration, ct);
            Assert.Equal(ConsumerIndexMigration, (await db.Database.GetAppliedMigrationsAsync(ct)).Last());
            var handle = MintIntentHandle();
            await WriteConsumerIndexOpeningAsync(opening, handle, Guid.NewGuid());
            await opening.Withdraw();

            async Task VerifyUnknownAsync()
            {
                var page = await SealOpeningEvidenceAsync(opening, ct: ct);
                var item = Assert.Single(page.Items);
                Assert.Equal(handle, item.Handle);
                Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Closed, item.Registration);
                Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Blocked, item.Receiver);
                Assert.Equal(TransferHistory.Unknown, item.Transfers);
            }

            await VerifyUnknownAsync();
            await UpgradeMemberFixtureAsync(db, ct);
            Assert.Empty(await db.Set<MemberTransferCoverage>().ToListAsync(ct));
            await VerifyUnknownAsync();
        }, initialMigration: TransferMigration);

    [Fact]
    public Task TransferRecoveryTreatsADisputedBackendOnAnotherPageAsUnknown() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var first = new SessionId(1.ToString("x32"));
            var disputed = new SessionId(2.ToString("x32"));
            Assert.True(await opening.BackendAsync(handle, first, ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var original = await db.Set<MemberBackendIntent>().AsNoTracking().SingleAsync(ct);
            // A shape-valid historical reservation can disagree with the service
            // approved for this activation. Its attempt still belongs in the total.
            db.Add(new MemberBackendIntent
            {
                Handle = handle, SessionId = disputed.Value, ExecutionBinding = Guid.NewGuid(),
                Transport = original.Transport, PublisherNodeId = original.PublisherNodeId,
                DefinitionDigest = original.DefinitionDigest, CreatedAt = original.CreatedAt
            });
            await db.SaveChangesAsync(ct);
            var id = await db.Set<MemberReceiverStop>().Select(s => s.ReceiverId).SingleAsync(ct);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                VALUES ({Guid.NewGuid()}, {handle}, {id}, {disputed.Value}, statement_timestamp())
                """, ct));
            await opening.Withdraw();
            Assert.Equal(MemberOpeningRecovery.OpeningHistory.Unknown,
                (await InspectOpeningHistoryAsync(opening, ct)).History);
            var page = await SealOpeningEvidenceAsync(opening, limit: 1, ct: ct);
            var item = Assert.Single(page.Items);
            Assert.Equal(first.Value, item.Backend?.SessionId);
            Assert.Equal(TransferHistory.Unknown, item.Transfers);
            var last = await SealOpeningEvidenceAsync(opening, limit: 1,
                checkpoint: Assert.IsType<string>(page.Checkpoint), ct: ct);
            var disputedItem = Assert.Single(last.Items);
            Assert.Equal(disputed.Value, disputedItem.DisputedSessionId);
            Assert.Equal(TransferHistory.Unknown, disputedItem.Transfers);
            Assert.Null(last.Next);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task TransferRecoveryCountsAllAttemptsAcrossChildrenAfterRestart() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var empty = MintIntentHandle();
            var legacy = MintIntentHandle();
            var original = await ReserveReceiverAsync(opening, handle, ct);
            var first = SessionId.New();
            var second = SessionId.New();
            // An exact backend may predate receiver startup. Its queued reply
            // can be withheld by the receiver and still have a known outcome.
            Assert.True(await opening.BackendAsync(handle, second, ct));
            opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
            Assert.True(await original.StartAsync(ct));
            Assert.True(await opening.BackendAsync(handle, first, ct));
            Assert.True(await original.AdmitFrameAsync(first.Value, ct));
            Assert.False(await original.AdmitFrameAsync(second.Value, ct));
            await ReserveReceiverAsync(opening, empty, ct);
            Assert.True(await opening.HandleAsync(legacy, ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var receiver = await db.Set<MemberReceiverStop>().Where(s => s.Handle == handle)
                .Select(s => s.ReceiverId).SingleAsync(ct);
            async Task<Guid> ReserveAsync(SessionId session)
            {
                var id = Guid.NewGuid();
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                    VALUES ({id}, {handle}, {receiver}, {session.Value}, statement_timestamp())
                    """, ct));
                return id;
            }
            var returned = await ReserveAsync(first);
            var withheld = await ReserveAsync(second);
            await ClaimAsync(returned);
            await FinishAsync(returned, false);
            await original.ConfirmAsync(ct);
            await opening.Withdraw();

            async Task CheckPassAsync(TransferHistory expected)
            {
                var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
                var snapshot = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
                    .ReadAsync(progress.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId, ct: ct));
                Assert.Equal(4, snapshot.Items.Count);
                var children = snapshot.Items.Where(i => i.Handle == handle).ToList();
                Assert.Equal(2, children.Count);
                Assert.All(children, item =>
                {
                    Assert.Equal(expected, item.Transfers);
                    Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, item.Receiver);
                    Assert.Equal(MemberOpeningRecovery.ResponseHistory.NoWrites, item.ResponseWrites);
                });
                Assert.Equal(TransferHistory.NoTransfers, snapshot.Items.Single(i => i.Handle == empty).Transfers);
                Assert.Equal(TransferHistory.Unknown, snapshot.Items.Single(i => i.Handle == legacy).Transfers);

                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                using var measurements = new RecoveryMeasurements(name: "korat.member.recovery.transfer.handles");
                var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
                var registry = RecoveryRegistry();
                var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                    method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                        ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
                using var worker = RecoveryWorkerHost(opening.Databases, clock, _ => registry, _ => peer,
                    (_, _) => throw new InvalidOperationException("No upstream session."));
                await worker.StartAsync(ct);
                try
                {
                    await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                    await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                    await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                    measurements.AssertOutcomes("no_transfers",
                        expected == TransferHistory.Pending ? "pending" : "all_settled", "unknown");
                }
                finally { await worker.StopAsync(ct); }
            }

            await CheckPassAsync(TransferHistory.Pending);
            await ClaimAsync(withheld);
            await CheckPassAsync(TransferHistory.Pending);
            // Pause a fresh recovery scan at the ledger query. Finishing the
            // withheld callback now must only change the next snapshot.
            await using (var finish = await db.Database.BeginTransactionAsync(ct))
            {
                await db.Database.ExecuteSqlRawAsync(
                    """LOCK TABLE "MemberTransferAttempts" IN ACCESS EXCLUSIVE MODE""", ct);
                var scan = SealOpeningEvidenceAsync(opening, ct: ct);
                try
                {
                    await WaitForActivationLockAsync(db, 1, ct, scan);
                    await FinishAsync(withheld, true);
                }
                finally { await finish.CommitAsync(ct); }
                var observed = (await scan).Items.Where(i => i.Handle == handle).ToArray();
                Assert.Equal(2, observed.Length);
                Assert.All(observed, item => Assert.Equal(TransferHistory.Pending, item.Transfers));
            }
            await CheckPassAsync(TransferHistory.AllSettled);
            await CheckPassAsync(TransferHistory.AllSettled);
            Assert.Equal(2L, await db.Set<MemberTransferCoverage>().Where(c => c.Handle == handle)
                .Select(c => c.AttemptCount).SingleAsync(ct));
            Assert.Equal(1, await db.Set<MemberTransferAttempt>().CountAsync(a => a.Withheld, ct));
            await AssertRestartStillPendingAsync(opening);

            async Task ClaimAsync(Guid id) =>
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberTransferAttempts" SET "ClaimedAt" = statement_timestamp()
                    WHERE "AttemptId" = {id} AND "ClaimedAt" IS NULL
                    """, ct));
            async Task FinishAsync(Guid id, bool withhold) =>
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    UPDATE "MemberTransferAttempts" SET "FinishedAt" = statement_timestamp(), "Withheld" = {withhold}
                    WHERE "AttemptId" = {id} AND "FinishedAt" IS NULL
                    """, ct));
        });
}
