using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<MemberReceiverReservation> ReserveReceiverAsync(
        ApprovedOpening opening, string handle, CancellationToken ct) =>
        Assert.IsType<MemberReceiverReservation>(await Assert.IsAssignableFrom<IMemberReceiverPolicy>(opening.Policy)
            .ReserveReceiverAsync(opening.Pin, opening.Consumer, handle, ct));

    private static async Task<Dictionary<string, ReceiverHistory>> ReceiverSnapshotAsync(
        ApprovedOpening opening, CancellationToken ct)
    {
        var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
        var page = Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
            .ReadAsync(progress.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId, ct: ct));
        Assert.Null(page.Next);
        return page.Items.GroupBy(i => i.Handle).ToDictionary(g => g.Key,
            g => Assert.Single(g.Select(i => i.Receiver).Distinct()));
    }

    [Fact]
    public Task ReceiverRecoverySealsOnlyUnstartedOriginalsAndRetainsAnUncertainStart() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var planned = MintIntentHandle();
            var running = MintIntentHandle();
            var lost = MintIntentHandle();
            var legacy = MintIntentHandle();
            var unstarted = await ReserveReceiverAsync(opening, planned, ct);
            var first = await ReserveReceiverAsync(opening, running, ct);
            var interrupted = await ReserveReceiverAsync(opening, lost, ct);
            Assert.True(await opening.HandleAsync(legacy, ct));
            await unstarted.ConfirmAsync(ct);
            Assert.True(await first.StartAsync(ct));
            Assert.False(await first.StartAsync(ct));
            Assert.True(await interrupted.StartAsync(ct));
            await opening.Withdraw();

            // A read-only restart cannot itself prevent a late registration.
            var before = await ReceiverSnapshotAsync(opening, ct);
            Assert.Equal(ReceiverHistory.Planned, before[planned]);
            Assert.Equal(ReceiverHistory.Started, before[running]);
            Assert.Equal(ReceiverHistory.Started, before[lost]);
            Assert.Equal(ReceiverHistory.Unknown, before[legacy]);

            var pages = new List<MemberSessionInvalidation.Page>();
            await RunRestartPassAsync(opening, new RestartTransports(closeHandle: _ => Task.FromResult(true)),
                turn =>
                {
                    if (turn.Page.AggregatorAttempts > 0) pages.Add(turn.Page);
                    return Task.CompletedTask;
                });
            var page = Assert.Single(pages);
            Assert.Equal(4, page.AggregatorMatches);
            Assert.Equal((1, 2, 0, 1), (page.BlockedReceivers, page.PendingReceivers,
                page.DrainedReceivers, page.UnknownReceivers));
            Assert.Equal(4, page.HandlesWithoutResponses);
            Assert.False(await unstarted.StartAsync(ct));
            await unstarted.ConfirmAsync(ct);
            var blocked = await ReceiverSnapshotAsync(opening, ct);
            Assert.Equal(ReceiverHistory.Blocked, blocked[planned]);
            Assert.Equal(ReceiverHistory.Started, blocked[running]);
            Assert.Equal(ReceiverHistory.Started, blocked[lost]);

            var replacement = await opening.Reapprove();
            var policy = Assert.IsAssignableFrom<IMemberReceiverPolicy>(replacement.Policy);
            Assert.Null(await policy.ReserveReceiverAsync(replacement.Pin, replacement.Consumer, running, ct));
            var newHandle = MintIntentHandle();
            var other = await ReserveReceiverAsync(replacement, newHandle, ct);
            Assert.True(await other.StartAsync(ct));
            await other.ConfirmAsync(ct);
            Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[running]);
            await first.ConfirmAsync(ct);
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var history = db.Set<MemberReceiverStop>().AsNoTracking();
            var drained = await history.SingleAsync(s => s.Handle == running, ct);
            Assert.NotNull(drained.DrainedAt);
            Assert.NotEqual(drained.ReceiverId, (await history.SingleAsync(s => s.Handle == newHandle, ct)).ReceiverId);
            opening.Clock.Now = opening.Clock.Now.AddSeconds(1);
            await first.ConfirmAsync(ct);
            Assert.Equal(drained.DrainedAt, (await history.SingleAsync(s => s.Handle == running, ct)).DrainedAt);
            var after = await ReceiverSnapshotAsync(opening, ct);
            Assert.Equal(ReceiverHistory.Drained, after[running]);
            Assert.Equal(ReceiverHistory.Started, after[lost]);
            Assert.Equal(ReceiverHistory.Blocked, after[planned]);
            Assert.Equal(ReceiverHistory.Unknown, after[legacy]);
            Assert.DoesNotContain(newHandle, after.Keys);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ReceiverRecoveryLostStartReplyCannotInstallRetryOrConfirm()
    {
        var interceptor = new InterruptReceiverStart();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var owner = await ReserveReceiverAsync(opening, handle, ct);
            interceptor.Armed = true;
            await Assert.ThrowsAsync<IOException>(() => owner.StartAsync(ct));
            Assert.False(interceptor.Armed);
            Assert.False(await owner.StartAsync(ct));
            await owner.ConfirmAsync(ct);
            await opening.Withdraw();
            Assert.Equal(ReceiverHistory.Started, Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items).Receiver);
            Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);
            await AssertRestartStillPendingAsync(opening);
        }, interceptor);
    }

    private sealed class InterruptReceiverStart : DbTransactionInterceptor
    {
        internal bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Armed) return Task.CompletedTask;
            Armed = false;
            throw new IOException("Synthetic missing start reply.");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReceiverRecoveryOnlyRecordsTheCommittedAcknowledgement(bool beforeCommit)
    {
        var fault = new ResponseFault();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var owner = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await owner.StartAsync(ct));
            await opening.Withdraw();
            fault.Armed = true;
            await Assert.ThrowsAsync<IOException>(() => owner.ConfirmAsync(ct));
            Assert.Equal(1, fault.Observed);
            fault.Armed = false;
            Assert.Equal(beforeCommit ? ReceiverHistory.Started : ReceiverHistory.Drained,
                (await ReceiverSnapshotAsync(opening, ct))[handle]);
            await AssertRestartStillPendingAsync(opening);
        }, new InterruptReceiverConfirmation(fault, beforeCommit));
    }

    private sealed class InterruptReceiverConfirmation(ResponseFault fault, bool before) : DbCommandInterceptor
    {
        private static bool Matches(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE \"MemberReceiverStops\"", StringComparison.Ordinal) &&
            command.CommandText.Contains("SET \"DrainedAt\"", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (before && Matches(command)) fault.Interrupt();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (!before && result == 1 && Matches(command)) fault.Interrupt();
            return ValueTask.FromResult(result);
        }
    }
}
