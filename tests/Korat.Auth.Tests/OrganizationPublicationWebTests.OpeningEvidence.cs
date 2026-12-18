using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpeningHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.OpeningHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<MemberOpeningRecovery.OpeningSummary> InspectOpeningHistoryAsync(
        ApprovedOpening opening, CancellationToken ct)
    {
        var pending = await ReadOpeningEvidenceProgressAsync(opening, ct);
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        return await MemberOpeningRecovery.InspectOpeningsAsync(db, pending.OrganizationId, pending.ActivationId,
            opening.Pin.GrantId, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningEvidenceWorkerReportsUnusedOrRecordedOnlyAfterSavingTheGrantPage(bool used) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            if (used)
            {
                var receiver = await ReserveReceiverAsync(opening, handle, ct);
                Assert.True(await receiver.StartAsync(ct));
                await receiver.ConfirmAsync(ct);
            }
            await opening.Withdraw();
            Assert.False(await opening.HandleAsync(MintIntentHandle(), ct));
            var expected = used ? "recorded" : "no_openings";
            using var observations = new RecoveryMeasurements(name: "korat.member.recovery.openings");
            var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            var registry = RecoveryRegistry();
            var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
            using var worker = RecoveryWorkerHost(opening.Databases, clock, _ => registry, _ => peer,
                (_, _) => throw new InvalidOperationException("No backend was started."));
            await worker.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                observations.AssertOutcomes();
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                observations.AssertOutcomes(expected);
                if (used)
                    await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                observations.AssertOutcomes(expected);
                await AssertRestartStillPendingAsync(opening);
            }
            finally { await worker.StopAsync(ct); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningEvidenceNeverInfersCoverageForAPriorApprovalEvenAfterUpgrade(bool opened) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            if (opened) Assert.True(await opening.HandleAsync(handle, ct));
            await opening.Withdraw();
            async Task AssertUnknown()
            {
                var result = await InspectOpeningHistoryAsync(opening, ct);
                Assert.Equal(OpeningHistory.Unknown, result.History);
                Assert.Equal(opened, result.HasHandles);
            }
            await AssertUnknown();
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            await db.GetService<IMigrator>().MigrateAsync(OpeningCoverageMigration, ct);
            await AssertUnknown();
            var fresh = await opening.Reapprove();
            await fresh.Withdraw();
            Assert.Equal(OpeningHistory.NoOpenings, (await InspectOpeningHistoryAsync(fresh, ct)).History);
            await AssertUnknown();
            if (opened)
            {
                // The older entry is still available to the cleanup path.
                var oldPage = await SealOpeningEvidenceAsync(opening, ct: ct);
                Assert.Equal(handle, Assert.Single(oldPage.Items).Handle);
            }
            await AssertRestartStillPendingAsync(opening);
        }, initialMigration: TransferMigration);

    [Fact]
    public Task OpeningEvidenceOwnerRemovalDoesNotRetireAnUnusedGrantOrAReplacement() =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var account = await SignInAsync(writer, "employee");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            async Task<(Guid Publication, ApprovedOpening Opening)> Approve()
            {
                var assignment = await InviteAsync(owner, space, account);
                var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
                var approval = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, account,
                    publication, clock, () => CloseRegisteredAssignmentAsync(owner, assignment));
                return (publication, approval.Opening);
            }
            var original = await Approve();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            await original.Opening.Withdraw();
            Assert.False(await original.Opening.HandleAsync(MintIntentHandle(), ct));
            var closed = await InspectOpeningHistoryAsync(original.Opening, ct);
            Assert.False(closed.HasHandles);
            Assert.Equal(OpeningHistory.AwaitingRetirement, closed.History);

            await WithdrawStaleAsync(owner, original.Publication);
            var replacement = (await Approve()).Opening;
            Assert.NotEqual(original.Opening.Pin.ActivationId, replacement.Pin.ActivationId);
            Assert.True(await replacement.HandleAsync(MintIntentHandle(), ct));
            var retired = await InspectOpeningHistoryAsync(original.Opening, ct);
            Assert.False(retired.HasHandles);
            Assert.Equal(OpeningHistory.NoOpenings, retired.History);
            await AssertRestartStillPendingAsync(original.Opening);
            await using var db = await replacement.Databases.CreateDbContextAsync(ct);
            Assert.False(await db.Set<MemberInvalidationProgress>()
                .AnyAsync(p => p.ActivationId == replacement.Pin.ActivationId, ct));
            Assert.True(await replacement.HandleAsync(MintIntentHandle(), ct));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningEvidenceGrantOnlySessionRulesOutZeroEvenAfterItEnds(bool ended) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var row = InvalidationSession(SessionId.New().Value, opening.Pin, opening.Consumer.Value);
            if (ended)
            {
                row.Status = SessionStatus.Closed;
                row.EndedAt = row.StartedAt;
                row.CloseReason = SessionCloseReason.Revoked;
            }
            db.Sessions.Add(row);
            await db.SaveChangesAsync(ct);
            await opening.Withdraw();
            var summary = await InspectOpeningHistoryAsync(opening, ct);
            Assert.False(summary.HasHandles);
            Assert.Equal(OpeningHistory.Unknown, summary.History);
            var transport = new RestartTransports();
            var first = await transport.NewRunner(opening).RunOnceAsync(ct);
            Assert.Null(Assert.IsType<MemberInvalidationRunner.Turn>(first).Page.Openings);
            var second = Assert.IsType<MemberInvalidationRunner.Turn>(await transport.NewRunner(opening).RunOnceAsync(ct));
            Assert.True(second.Saved && second.PassEnded);
            Assert.Equal(OpeningHistory.Unknown, second.Page.Openings);
            Assert.Equal(ended ? 1 : 0, second.Page.StoredTerminal);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task OpeningEvidenceMissingCurrentTableCannotBeReadAsOldOrEmptyHistory() =>
        WithApprovedOpeningAsync(async opening =>
        {
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "MemberOpeningCoverages" RENAME TO "MissingCoverageFixture" """);
            var failure = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                InspectOpeningHistoryAsync(opening, default));
            Assert.Equal(Npgsql.PostgresErrorCodes.UndefinedTable, failure.SqlState);
            await AssertRestartStillPendingAsync(opening);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningEvidenceRepeatedCountTimeoutStillClosesRegistrationsAndReceivers(bool databaseDeadline)
    {
        var slow = new SlowOpeningCount(databaseDeadline);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            await ReserveReceiverAsync(opening, handle, ct);
            await opening.Withdraw();
            var observed = opening with { Databases = opening.ReceiverDatabases };
            var registry = RecoveryRegistry();
            var slowRunner = new MemberInvalidationRunner(new(observed.Databases),
                new(observed.Databases, _ => registry, _ => throw new InvalidOperationException(),
                    (_, _) => throw new InvalidOperationException()),
                RecoveryPublications(observed.Databases, observed.Clock))
                { PageTimeout = TimeSpan.FromSeconds(2) };
            for (var pass = 1; pass <= 2; pass++)
            {
                var afterRestart = new RestartTransports();
                async Task<MemberInvalidationRunner.Turn> Run() =>
                    Assert.IsType<MemberInvalidationRunner.Turn>(await afterRestart.NewRunner(observed).RunOnceAsync(ct));
                Assert.False((await Run()).Page.Backend);
                var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await slowRunner.RunOnceAsync(ct));
                Assert.Equal(pass, slow.Attempts);
                Assert.True(turn.Saved);
                Assert.Equal(!databaseDeadline, turn.PassEnded);
                Assert.Equal(OpeningHistory.Unknown, turn.Page.Openings);
                var saved = await ReadOpeningEvidenceProgressAsync(opening, ct);
                Assert.Null(saved.BackendThrough);
                Assert.Equal("", saved.BackendAfter);
                if (turn.PassEnded)
                {
                    await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                    Assert.False((await Run()).Page.Backend);
                }
                var recovered = await Run();
                Assert.True(recovered.Saved && recovered.PassEnded);
                Assert.Null(recovered.Page.Openings);
                Assert.Equal(1, recovered.Page.ClosedRegistrations);
                Assert.Equal(1, recovered.Page.BlockedReceivers);
                Assert.Equal(handle, Assert.Single(afterRestart.AggregatorCalls).Handle);
                await AssertRestartStillPendingAsync(opening);
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            }
        }, slow);
    }

    private sealed class SlowOpeningCount(bool databaseDeadline) : DbCommandInterceptor
    {
        public int Attempts { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("COUNT(*) FILTER", StringComparison.Ordinal) &&
                command.CommandText.Contains("FROM \"MemberHandleIntents\" h", StringComparison.Ordinal))
            {
                Attempts++;
                if (databaseDeadline) throw new TimeoutException();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public Task OpeningEvidenceChecksOwnershipInBothDirectionsAndAcrossIndependentApprovals() =>
        WithApprovedOpeningAsync(async original =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var id = SessionId.New();
            var receiver = await ReserveReceiverAsync(original, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            Assert.True(await original.BackendAsync(handle, id, ct));
            await ReceiveAsync(Receiver(original, id), ReceiverRequest(original, handle, id));
            await original.Withdraw();
            Assert.Equal(OpeningHistory.Recorded, (await InspectOpeningHistoryAsync(original, ct)).History);
            var fresh = await original.Reapprove();
            await fresh.Withdraw();
            Assert.Equal(OpeningHistory.NoOpenings, (await InspectOpeningHistoryAsync(fresh, ct)).History);

            // Reproduce a disagreement in an isolated historical copy. Both
            // directions must remain unknown, not just the grant with a row.
            await using var db = await original.Databases.CreateDbContextAsync(ct);
            Assert.Equal(1, await db.Sessions.Where(s => s.Id == id.Value)
                .ExecuteUpdateAsync(update => update.SetProperty(s => s.GrantId, fresh.Pin.GrantId), ct));
            Assert.Equal(OpeningHistory.Unknown, (await InspectOpeningHistoryAsync(original, ct)).History);
            Assert.Equal(OpeningHistory.Unknown, (await InspectOpeningHistoryAsync(fresh, ct)).History);
            await AssertRestartStillPendingAsync(original);
            await AssertRestartStillPendingAsync(fresh);
        });
}
