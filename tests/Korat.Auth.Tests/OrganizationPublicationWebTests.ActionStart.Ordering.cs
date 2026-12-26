using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionStartReservationAndPolicyEditSerializeAtCommit(bool editFirst)
    {
        var gate = new ActionStartCommitBarrier(editFirst);
        var contender = new ActionStartContender();
        return WithEmployeeListStatusAsync(seed => WithQueuedConnectionAsync(seed, async (source, queue) =>
        {
            var card = source.Card;
            var ct = source.Token;
            var dispatch = QueuedOffer(await QueuedTicketAsync(source), 401);
            var editor = editFirst ? card.WriterServices : card.ReaderServices;
            var sender = editFirst ? card.ReaderServices : card.WriterServices;
            var review = await ReviewActionPolicyAsync(card, editor, ct: ct);
            var change = new MemberActionChange(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []);
            var reservation = Guid.NewGuid();
            await using var scope = sender.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            await using var observer = await OpenActionPolicyDatabaseAsync(card.ReaderServices);
            var previous = await ReadActionPolicyRecordAsync(observer, card);
            var audits = await ActionPolicyAuditsAsync(observer);
            Assert.Equal(dispatch.PolicyRevision, previous.Revision);
            gate.Target = editFirst ? change.OperationId : dispatch.AttemptId;

            Task<MemberStartPermit?> ReserveAsync() => store.ReserveActionStartAsync(dispatch, reservation, ct);
            Task<MemberActionSaved> SaveAsync() => SaveActionPolicyAsync(card, editor, change, ct: ct);
            Task<bool> BlockedAsync(int holder, int waiter) => observer.Database.SqlQuery<bool>($"""
                SELECT {holder} = ANY(pg_blocking_pids({waiter})) AS "Value"
                """).SingleAsync(ct);
            MemberActionSaved? saved = null;
            async Task EditAsync()
            {
                if (editFirst) saved = await SaveAsync();
                else await AssertActionPolicyRejectionAsync(SharingFailure.Busy, SaveAsync);
            }

            Task<MemberStartPermit?>? reserve = null;
            Task? edit = null;
            try
            {
                Task first = editFirst ? (edit = EditAsync()) : (reserve = ReserveAsync());
                await Task.WhenAny(first, gate.Entered.Task).WaitAsync(ct);
                Assert.False(first.IsCompleted);
                var pid = await gate.Entered.Task.WaitAsync(ct);
                Assert.False(await BlockedAsync(pid, pid));
                Assert.Equal(previous.Revision, (await ReadActionPolicyRecordAsync(observer, card)).Revision);
                Assert.False(await observer.Set<MemberActionStart>().AnyAsync(s => s.AttemptId == dispatch.AttemptId, ct));

                // Release as soon as PostgreSQL reports the second transaction waiting on the first.
                contender.Capture.Value = true;
                Task second = editFirst ? (reserve = ReserveAsync()) : (edit = EditAsync());
                contender.Capture.Value = false;
                while (contender.Pid == 0 || !await BlockedAsync(pid, contender.Pid))
                {
                    Assert.False(second.IsCompleted);
                    await Task.Delay(10, ct);
                }
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                gate.Release.TrySetResult();
                await Task.WhenAll(edit ?? Task.CompletedTask, reserve ?? Task.CompletedTask).WaitAsync(ct);
            }

            if (editFirst)
            {
                Assert.Null(await reserve!);
                Assert.False(await observer.Set<MemberActionStart>().AnyAsync(s => s.AttemptId == dispatch.AttemptId ||
                    s.SessionId == dispatch.Evidence.SessionId && s.RequestId == dispatch.RequestId, ct));
            }
            else
            {
                var permit = Assert.IsType<MemberStartPermit>(await reserve!);
                Assert.True(await store.ActionStartCurrentAsync(permit, false, ct));
                Assert.Equivalent(previous, await ReadActionPolicyRecordAsync(observer, card), strict: true);
                Assert.False(await observer.Set<MemberActionDecisionReceipt>().AnyAsync(r => r.OperationId == change.OperationId, ct));
                Assert.Equal(audits.Select(a => a.Seq), (await ActionPolicyAuditsAsync(observer)).Select(a => a.Seq));
                Assert.True(await store.FinishActionStartAsync(dispatch, reservation, "skipped", ct));
                saved = await SaveAsync();
            }

            Assert.NotNull(saved);
            Assert.False(saved.Replayed);
            Assert.NotEqual(previous.Revision, saved.Revision);
            Assert.Equal(saved.Revision, (await ReadActionPolicyRecordAsync(observer, card)).Revision);
            await AssertActionPolicyReceiptAsync(observer, card, change, saved.Revision);
            var after = await ActionPolicyAuditsAsync(observer);
            Assert.Equal(audits.Select(a => a.Seq), after.Take(audits.Length).Select(a => a.Seq));
            AssertActionPolicyAudit(card, change, saved.Revision, Assert.Single(after.Skip(audits.Length)));
            queue.AssertReceived(source);
        }), reviewSeconds: 3600, restrictedEnrollment: true, writerInterceptor: gate, pause: contender);
    }

    // The owner may open several transactions before locking the activation.
    // Track only transactions in the competing operation, including across awaits.
    private sealed class ActionStartContender : DbTransactionInterceptor
    {
        internal readonly AsyncLocal<bool> Capture = new();
        internal volatile int Pid;

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (Capture.Value) Pid = Assert.IsType<NpgsqlConnection>(connection).ProcessID;
            return new(result);
        }
    }

    private sealed class ActionStartCommitBarrier(bool editFirst) : DbTransactionInterceptor
    {
        internal Guid Target { get; set; }
        internal readonly TaskCompletionSource<int> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = NewStopSignal();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Target == Guid.Empty || eventData.Context is not { } db) return result;
            var selected = editFirst
                ? db.ChangeTracker.Entries<MemberActionDecisionReceipt>().Any(e => e.Entity.OperationId == Target)
                : db.ChangeTracker.Entries<MemberActionStart>().Any(e => e.Entity.AttemptId == Target);
            if (selected && Entered.TrySetResult(Assert.IsType<NpgsqlConnection>(transaction.Connection).ProcessID))
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }
}
