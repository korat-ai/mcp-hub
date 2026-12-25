using System.Collections.Concurrent;
using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReceiverRetryConfirmsTheOriginalAfterOneTransientFailure(bool afterUpdate)
    {
        var fault = new ReceiverRetryFault(afterUpdate, failAttempts: 1);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var original = await StartReceiverForRetryAsync(opening, ct);
            var other = await StartReceiverForRetryAsync(opening, ct);
            await opening.Withdraw();
            var firstWriteAt = DateTimeOffset.FromUnixTimeSeconds(opening.Clock.Now.ToUnixTimeSeconds() + 1);
            opening.Clock.Now = firstWriteAt;
            fault.Arm(original, _ =>
            {
                // The receipt must keep the time observed at cleanup, even if the first
                // attempt never reached storage.
                opening.Clock.Now = firstWriteAt.AddSeconds(1);
                throw TransientReceiverFailure();
            });

            await original.ConfirmAsync(ct);

            fault.AssertRetriedWithNewContext();
            Assert.Equal(afterUpdate ? [1, 0] : new[] { 1 }, fault.UpdatedRows);
            Assert.Equal(firstWriteAt, await ReadReceiverDrainAsync(opening, original, ct));
            Assert.Null(await ReadReceiverDrainAsync(opening, other, ct));

            // Keep the interceptor armed. An unrelated receiver must still be able to
            // finish independently without consuming another attempt for the first one.
            await other.ConfirmAsync(ct);
            Assert.Equal(firstWriteAt.AddSeconds(1), await ReadReceiverDrainAsync(opening, other, ct));
            Assert.Equal(firstWriteAt, await ReadReceiverDrainAsync(opening, original, ct));
            fault.AssertRetriedWithNewContext();
        }, fault);
    }

    [Fact]
    public Task ReceiverRetryStopsAfterTheSecondTransientFailure()
    {
        var fault = new ReceiverRetryFault(afterUpdate: false, failAttempts: 2);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var original = await StartReceiverForRetryAsync(opening, ct);
            var failure = TransientReceiverFailure();
            fault.Arm(original, _ => throw failure);

            var observed = await Record.ExceptionAsync(() => original.ConfirmAsync(ct));

            Assert.Same(failure, UnwrapReceiverProviderFailure(observed));
            fault.AssertRetriedWithNewContext();
            Assert.Empty(fault.UpdatedRows);
            Assert.Null(await ReadReceiverDrainAsync(opening, original, ct));
        }, fault);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ReceiverRetryLeavesARejectedConfirmationPending(bool cancel, bool transient)
    {
        var fault = new ReceiverRetryFault(afterUpdate: false, failAttempts: 1);
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var original = await StartReceiverForRetryAsync(opening, timeout.Token);
            var permanent = new NpgsqlException("Synthetic permanent receiver confirmation failure.");
            Assert.False(permanent.IsTransient);
            var failure = transient ? TransientReceiverFailure() : permanent;
            fault.Arm(original, token =>
            {
                if (cancel)
                {
                    caller.Cancel();
                    Assert.True(token.IsCancellationRequested);
                    if (!transient) token.ThrowIfCancellationRequested();
                }
                throw failure;
            });

            if (cancel && !transient)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.ConfirmAsync(caller.Token));
            else
                Assert.Same(failure, UnwrapReceiverProviderFailure(await Record.ExceptionAsync(() =>
                    original.ConfirmAsync(caller.Token))));

            Assert.Single(fault.Attempts);
            Assert.Empty(fault.UpdatedRows);
            Assert.Null(await ReadReceiverDrainAsync(opening, original, timeout.Token));
        }, fault);
    }

    private static Exception? UnwrapReceiverProviderFailure(Exception? error) =>
        error is InvalidOperationException ? error.InnerException : error;

    private static async Task<MemberReceiverReservation> StartReceiverForRetryAsync(ApprovedOpening opening,
        CancellationToken ct)
    {
        var receiver = await ReserveReceiverAsync(opening, MintIntentHandle(), ct);
        Assert.True(await receiver.StartAsync(ct));
        return receiver;
    }

    private static async Task<DateTimeOffset?> ReadReceiverDrainAsync(ApprovedOpening opening,
        MemberReceiverReservation receiver, CancellationToken ct)
    {
        var target = Assert.IsType<MemberTransferTarget>(receiver.TransferTarget);
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        var row = await db.Set<MemberReceiverStop>().AsNoTracking().SingleAsync(s => s.Handle == target.Handle, ct);
        Assert.Equal(target.ReceiverId, row.ReceiverId);
        Assert.NotNull(row.StartedAt);
        return row.DrainedAt;
    }

    private static NpgsqlException TransientReceiverFailure()
    {
        var failure = new NpgsqlException("Synthetic transient receiver confirmation failure.", new IOException());
        Assert.True(failure.IsTransient);
        return failure;
    }

    private sealed class ReceiverRetryFault(bool afterUpdate, int failAttempts) : DbCommandInterceptor
    {
        private MemberTransferTarget? target;
        private Action<CancellationToken>? interrupt;

        internal ConcurrentQueue<DbContext> Attempts { get; } = new();
        internal List<int> UpdatedRows { get; } = [];

        internal void Arm(MemberReceiverReservation receiver, Action<CancellationToken> fail) =>
            Arm(Assert.IsType<MemberTransferTarget>(receiver.TransferTarget), fail);

        internal void Arm(MemberTransferTarget receiver, Action<CancellationToken> fail)
        {
            target = receiver;
            interrupt = fail;
        }

        internal void AssertRetriedWithNewContext()
        {
            var calls = Attempts.ToArray();
            Assert.Equal(2, calls.Length);
            Assert.NotSame(calls[0], calls[1]);
        }

        private bool Matches(DbCommand command)
        {
            if (interrupt is null ||
                !command.CommandText.StartsWith("UPDATE \"MemberReceiverStops\"", StringComparison.Ordinal) ||
                !command.CommandText.Contains("SET \"DrainedAt\"", StringComparison.Ordinal)) return false;

            var receiver = Assert.IsType<MemberTransferTarget>(target);
            var parameters = command.Parameters.Cast<DbParameter>();
            return parameters.Any(p => Equals(p.Value, receiver.Handle)) &&
                parameters.Any(p => Equals(p.Value, receiver.ReceiverId));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Matches(command))
            {
                Attempts.Enqueue(Assert.IsType<KoratDbContext>(eventData.Context));
                if (!afterUpdate && Attempts.Count <= failAttempts) interrupt!(cancellationToken);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Matches(command))
            {
                UpdatedRows.Add(result);
                if (afterUpdate && Attempts.Count <= failAttempts) interrupt!(cancellationToken);
            }
            return ValueTask.FromResult(result);
        }
    }
}
