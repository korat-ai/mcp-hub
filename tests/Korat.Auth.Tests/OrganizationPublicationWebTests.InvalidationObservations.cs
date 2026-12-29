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
    private sealed record SavedCheck(Guid OrganizationId, DateTimeOffset CheckedAt, string Reason, bool HistoryIncomplete);

    private static async Task<SavedCheck?> ReadCheckAsync(ApprovedOpening opening, CancellationToken ct)
    {
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<SavedCheck>($"""
            SELECT "OrganizationId", "CheckedAt", "Reason", "HistoryIncomplete" FROM "MemberInvalidationObservations"
            WHERE "ActivationId" = {opening.Pin.ActivationId}
            """).SingleOrDefaultAsync(ct);
    }

    private static async Task<MemberInvalidationRunner.Turn> RunObservationPassAsync(ApprovedOpening opening,
        CancellationToken ct, bool enabled = true, bool slow = false, Func<Task>? betweenPages = null)
    {
        var registry = RecoveryRegistry();
        var peer = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
            method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
        for (var page = 0; page < 5; page++)
        {
            var runner = new MemberInvalidationRunner(new(opening.Databases),
                new(opening.Databases, _ => registry, _ => peer, (_, _) => throw new InvalidOperationException()),
                RecoveryPublications(slow ? opening.ReceiverDatabases : opening.Databases, opening.Clock))
            {
                CompletionEnabled = enabled, RetryDelay = TimeSpan.FromHours(1),
                CompletionTimeout = TimeSpan.FromSeconds(slow ? 1 : 10)
            };
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.True(turn.Saved);
            Assert.Equal(opening.Pin.ActivationId, turn.ActivationId);
            if (turn.PassEnded) return turn;
            if (betweenPages != null) await betweenPages();
        }
        throw new InvalidOperationException("The small fixture did not finish a cleanup pass.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationObservationsOnlyAdvanceOnAnActualCheckAfterRestart(bool databaseDeadline)
    {
        var slow = new SlowOpeningCount(databaseDeadline);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var receiver = await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
            Assert.True(await receiver.StartAsync(ct));
            await opening.Withdraw();
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            Task<DateTimeOffset> Now() => db.Database.SqlQueryRaw<DateTimeOffset>(
                """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
            Task Retry() => MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);

            Assert.Null(await ReadCheckAsync(opening, ct));
            Assert.False((await RunObservationPassAsync(opening, ct, enabled: false)).Completed);
            Assert.Null(await ReadCheckAsync(opening, ct));
            await Retry();
            var before = await Now();
            var first = await RunObservationPassAsync(opening, ct, slow: true,
                betweenPages: async () => Assert.Null(await ReadCheckAsync(opening, ct)));
            Assert.False(first.Completed);
            Assert.Equal(1, slow.Attempts);
            var observed = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal((first.OrganizationId, "timeout"), (observed.OrganizationId, observed.Reason));
            Assert.InRange(observed.CheckedAt, before, await Now());
            Assert.True((await ReadOpeningEvidenceProgressAsync(opening, ct)).DueAt > observed.CheckedAt.AddMinutes(59));

            await Retry();
            Assert.False((await RunObservationPassAsync(opening, ct, enabled: false)).Completed);
            Assert.Equal(observed, await ReadCheckAsync(opening, ct));
            await Retry();
            before = await Now();
            Assert.False((await RunObservationPassAsync(opening, ct,
                betweenPages: async () => Assert.Equal(observed, await ReadCheckAsync(opening, ct)))).Completed);
            var next = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal("confirmation", next.Reason);
            Assert.InRange(next.CheckedAt, before, await Now());
            Assert.True(next.CheckedAt > observed.CheckedAt);

            await receiver.ConfirmAsync(ct);
            await Retry();
            Assert.True((await RunObservationPassAsync(opening, ct)).Completed);
            await AssertInvalidationCompletionAsync(db, opening.Pin.ActivationId, ct);
        }, slow);
    }

    [Fact]
    public Task InvalidationObservationsLegacyCleanupDoesNotBackfillChecksOnUpgrade() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            await db.GetService<IMigrator>().MigrateAsync(OpeningCoverageMigration, ct);
            await opening.Withdraw();
            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            Assert.Null((await ReadOpeningEvidenceProgressAsync(opening, ct)).ClaimId);
            await UpgradeMemberFixtureAsync(db, ct);
            Assert.Null(await ReadCheckAsync(opening, ct));
            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            var check = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal("history", check.Reason);
            Assert.True(check.HistoryIncomplete);
        }, initialMigration: TransferMigration);

    [Theory]
    [InlineData(false, "history")]
    [InlineData(true, "confirmation")]
    public Task InvalidationObservationsRetainKnownHttpHistoryGapsAcrossTimeouts(
        bool coverage, string reason) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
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
            if (coverage)
                Assert.NotNull((await store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId,
                    HttpDispatchTarget.Capture(opening.Target.Server), Guid.NewGuid(), ct))?.Binding);
            await opening.Withdraw();
            await receiver.ConfirmAsync(ct);
            Assert.Equal(SessionStatus.Closed,
                (await store.EndSessionAsync(id, session, SessionCloseReason.Revoked, ct))?.Status);

            // The same timeout can precede and follow a useful observation. It
            // neither establishes a gap nor repairs one discovered in between.
            Assert.False((await RunObservationPassAsync(opening, ct, slow: true)).Completed);
            var first = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal("timeout", first.Reason);
            Assert.False(first.HistoryIncomplete);

            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            var verified = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal(reason, verified.Reason);
            Assert.Equal(!coverage, verified.HistoryIncomplete);

            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            Assert.False((await RunObservationPassAsync(opening, ct, slow: true)).Completed);
            var retry = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal("timeout", retry.Reason);
            Assert.True(retry.CheckedAt > verified.CheckedAt);
            Assert.Equal(!coverage, retry.HistoryIncomplete);
            await AssertRestartStillPendingAsync(opening);
        }, new SlowOpeningCount(databaseDeadline: true));

    [Fact]
    public Task InvalidationObservationsRollBackIfTheLeaseExpiresDuringUpsertAndFenceOldClaims() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var receiver = await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
            Assert.True(await receiver.StartAsync(ct));
            await opening.Withdraw();
            Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
            var before = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
            var queue = new MemberInvalidationQueue(opening.Databases);
            await using var blocker = await opening.Databases.CreateDbContextAsync(ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            await using var gate = await blocker.Database.BeginTransactionAsync(ct);
            await blocker.Database.ExecuteSqlRawAsync(
                """SELECT "ActivationId" FROM "MemberInvalidationObservations" FOR UPDATE""", ct);
            var stale = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromSeconds(2), ct));
            var attempt = queue.SaveAsync(stale, TimeSpan.Zero, ct, MemberInvalidationDecision.History);
            try
            {
                await WaitForActivationLockAsync(observer, 1, ct, attempt);
                await observer.Database.ExecuteSqlAsync($"""
                    SELECT pg_sleep(GREATEST(0, EXTRACT(epoch FROM "DueAt" - clock_timestamp())::double precision))
                    FROM "MemberInvalidationProgress" WHERE "ActivationId" = {stale.ActivationId}
                    """, ct);
                Assert.False(attempt.IsCompleted);
            }
            finally { await gate.CommitAsync(); }
            Assert.False(await attempt);
            Assert.Equal(before, await ReadCheckAsync(opening, ct));
            Assert.Equal(stale.ClaimId, (await ReadOpeningEvidenceProgressAsync(opening, ct)).ClaimId);
            var next = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
            Assert.NotEqual(stale.ClaimId, next.ClaimId);
            Assert.True(await queue.SaveAsync(next, TimeSpan.Zero, ct, MemberInvalidationDecision.Checking));
            var latest = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
            Assert.Equal("checking", latest.Reason);
            Assert.False(await queue.SaveAsync(stale, TimeSpan.Zero, ct, MemberInvalidationDecision.History));
            Assert.Equal(latest, await ReadCheckAsync(opening, ct));
        });
}
