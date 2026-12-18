using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    public Task InvalidationCompletionUsesDatabaseTimeEvenWhenTheWorkerClockDiffers(int minutes) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            await opening.Withdraw();
            var claim = Assert.IsType<MemberInvalidationProgress>(
                await new MemberInvalidationQueue(opening.Databases).ClaimAsync(TimeSpan.FromMinutes(1), ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            Task<DateTimeOffset> DatabaseNowAsync() => db.Database.SqlQueryRaw<DateTimeOffset>(
                """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
            var before = await DatabaseNowAsync();
            var worker = RecoveryPublications(opening.Databases, new ReviewClock { Now = before.AddMinutes(minutes) });
            Assert.True(await worker.TryCompleteMemberInvalidationAsync(claim, ct));
            var after = await DatabaseNowAsync();
            var row = await db.Set<MemberActivation>().SingleAsync(ct);
            Assert.NotNull(row.RevokedAt);
            Assert.NotNull(row.InvalidationCompletedAt);
            var completed = row.InvalidationCompletedAt.Value;
            var floor = row.RevokedAt.Value;
            Assert.InRange(completed, before < floor ? floor : before, after < floor ? floor : after);
            Assert.False(await worker.TryCompleteMemberInvalidationAsync(claim, ct));
            await db.Entry(row).ReloadAsync(ct);
            Assert.Equal(completed, row.InvalidationCompletedAt);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationCompletionCannotInferZeroAfterUpgradeOrFromAnUnmatchedSession(bool upgrade) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            if (upgrade)
                await db.GetService<IMigrator>().MigrateAsync(OpeningCoverageMigration, ct);
            else
            {
                var row = InvalidationSession(SessionId.New().Value, opening.Pin, opening.Consumer.Value);
                row.Status = SessionStatus.Closed;
                row.EndedAt = row.StartedAt;
                row.CloseReason = SessionCloseReason.Revoked;
                db.Sessions.Add(row);
                await db.SaveChangesAsync(ct);
            }
            await opening.Withdraw();
            var queue = new MemberInvalidationQueue(opening.Databases);
            var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
            var service = RecoveryPublications(opening.Databases, opening.Clock);
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            Assert.False(await db.Set<MemberHandleIntent>().AnyAsync(ct));
            Assert.Equal(!upgrade, await db.Set<MemberOpeningCoverage>().AnyAsync(ct));
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            await AssertRestartStillPendingAsync(opening);
        }, initialMigration: upgrade ? TransferMigration : null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationCompletionRequiresBothCoveredHttpAndTheFinalTransfer(bool coverage) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var id = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, id, ct));
            var session = ReceiverRequest(opening, handle, id);
            session.Status = SessionStatus.Active;
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority, new MemberHttpCoverage(coverage));
            Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(session, ct));
            var transfers = new MemberTransferStore(opening.ReceiverDatabases);
            async Task<MemberTransfer> ReserveAsync() => Assert.IsType<MemberTransfer>(
                await transfers.ReserveAsync(session.AgentConnectionId, id.Value, ct));
            var first = await ReserveAsync();
            var last = await ReserveAsync();
            Assert.True(await transfers.ClaimAsync(first, ct));
            Assert.True(await transfers.FinishAsync(first, MemberTransferOutcome.Returned, ct));
            await opening.Withdraw();
            await receiver.CloseIndexAsync(ct);
            await receiver.ConfirmAsync(ct);
            Assert.Equal(SessionStatus.Closed,
                (await store.EndSessionAsync(id, session, SessionCloseReason.Revoked, ct))?.Status);

            var queue = new MemberInvalidationQueue(opening.Databases);
            var claim = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
            var service = RecoveryPublications(opening.Databases, opening.Clock);
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.True(await transfers.FinishAsync(last, MemberTransferOutcome.NotPublished, ct));
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var receipt = await db.Set<MemberSessionReceipt>().SingleAsync(ct);
            Assert.True(receipt.Sealed);
            Assert.Equal(coverage ? 0 : (int?)null, receipt.HttpExecutionCount);
            Assert.Equal(coverage, await service.TryCompleteMemberInvalidationAsync(claim, ct));
            Assert.Equal(coverage, (await db.Set<MemberActivation>().SingleAsync(ct)).InvalidationCompletedAt.HasValue);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationCompletionDeadlineLeavesSavedCleanupForTheNextWorker(bool databaseDeadline)
    {
        var slow = new SlowOpeningCount(databaseDeadline);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
            await opening.Withdraw();
            var registry = RecoveryRegistry();
            var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
            // Only the decision sees the slow history counter. The normal page
            // can still block an unstarted receiver and close its registration.
            var runner = new MemberInvalidationRunner(new(opening.Databases),
                new(opening.Databases, _ => registry, _ => peer, (_, _) => throw new InvalidOperationException()),
                RecoveryPublications(opening.ReceiverDatabases, opening.Clock))
            {
                CompletionEnabled = true, CompletionTimeout = TimeSpan.FromSeconds(1)
            };
            Assert.False(Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct)).PassEnded);
            Assert.False(Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct)).PassEnded);
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.True(turn.Saved && turn.PassEnded && !turn.Completed);
            Assert.Equal(1, turn.Page.BlockedReceivers);
            Assert.Equal(1, turn.Page.ClosedRegistrations);
            Assert.Equal(1, slow.Attempts);
            Assert.Null((await ReadOpeningEvidenceProgressAsync(opening, ct)).ClaimId);
            await AssertRestartStillPendingAsync(opening);

            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            var claim = Assert.IsType<MemberInvalidationProgress>(
                await new MemberInvalidationQueue(opening.Databases).ClaimAsync(TimeSpan.FromMinutes(1), ct));
            Assert.True(await RecoveryPublications(opening.Databases, opening.Clock)
                .TryCompleteMemberInvalidationAsync(claim, ct));
        }, slow);
    }
}
