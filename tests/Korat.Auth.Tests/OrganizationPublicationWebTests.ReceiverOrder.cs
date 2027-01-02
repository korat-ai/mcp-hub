using System.Data.Common;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReceiverStartAndWithdrawalWaitForEachOtherBeforeRecovery(bool withdrawFirst)
    {
        var pause = new ServiceOpeningCommitPause();
        var start = new ReceiverStartPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = limit.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var stops = observer.Set<MemberReceiverStop>().AsNoTracking();
            pause.Matches = db => db.ChangeTracker.Entries<MemberActivation>()
                .Any(a => a.Entity.Id == opening.Pin.ActivationId && a.Entity.RevokedAt != null);

            Task? withdrawing = null;
            Task<bool>? starting = null;
            try
            {
                try
                {
                    if (withdrawFirst)
                    {
                        withdrawing = opening.Withdraw();
                        await pause.WaitForWriteAsync(withdrawing, ct);
                        starting = receiver.StartAsync(ct);
                        await WaitForActivationLockAsync(observer, 1, ct, starting);
                    }
                    else
                    {
                        starting = receiver.StartAsync(ct);
                        await start.Written.Task.WaitAsync(ct);
                        withdrawing = opening.Withdraw();
                        await WaitForActivationLockAsync(observer, 1, ct, withdrawing);
                    }
                    Assert.False(starting.IsCompleted);
                    Assert.False(withdrawing.IsCompleted);
                    Assert.Null((await stops.SingleAsync(ct)).StartedAt);
                }
                finally
                {
                    pause.Release();
                    start.Release.TrySetResult();
                }
                await withdrawing.WaitAsync(ct);
                // A serializable conflict is a definite rollback. Like a
                // declined start, it cannot be retried by this registration.
                try { Assert.Equal(!withdrawFirst, await starting.WaitAsync(ct)); }
                catch (Exception ex) when (withdrawFirst && ex.GetBaseException() is
                    PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }) { }
            }
            catch
            {
                await limit.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(withdrawing ?? Task.CompletedTask,
                    starting ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            Assert.False(await receiver.StartAsync(ct));
            var before = Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items);
            Assert.Equal(handle, before.Handle);
            Assert.Equal(withdrawFirst ? ReceiverHistory.Blocked : ReceiverHistory.Started, before.Receiver);
            await receiver.ConfirmAsync(ct);
            Assert.Equal(withdrawFirst ? ReceiverHistory.Blocked : ReceiverHistory.Drained,
                (await ReceiverSnapshotAsync(opening, ct))[handle]);
            await AssertRestartStillPendingAsync(opening);
        }, withdrawFirst ? pause : start);
    }

    [Fact]
    public Task ReceiverStartRollsBackAfterExpiryWhileItsWriteIsUncommitted()
    {
        var pause = new ReceiverStartPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            var owner = await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var activation = await observer.Set<MemberActivation>().SingleAsync(a => a.Id == opening.Pin.ActivationId, ct);
            var deadline = new[] { activation.ExpiresAt, activation.PathExpiresAt }.Min();
            Assert.True(opening.Clock.Now < deadline);
            var starting = owner.StartAsync(ct);
            try
            {
                await pause.Written.Task.WaitAsync(ct);
                opening.Clock.Now = deadline;
            }
            finally { pause.Release.TrySetResult(); }
            Assert.False(await starting.WaitAsync(ct));
            Assert.False(await owner.StartAsync(ct));
            await owner.ConfirmAsync(ct);
            var stop = await observer.Set<MemberReceiverStop>().AsNoTracking().SingleAsync(ct);
            Assert.Null(stop.StartedAt);
            Assert.Null(stop.BlockedAt);
            Assert.Null(stop.DrainedAt);
        }, pause, datedAccess: true);
    }

    private sealed class ReceiverStartPause : DbCommandInterceptor
    {
        internal readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && command.CommandText.StartsWith("UPDATE \"MemberReceiverStops\"", StringComparison.Ordinal)
                && command.CommandText.Contains("SET \"StartedAt\"", StringComparison.Ordinal)
                && Written.TrySetResult())
            {
                Assert.NotNull(command.Transaction);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }
}
