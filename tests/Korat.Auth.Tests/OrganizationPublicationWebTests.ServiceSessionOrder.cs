using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionOrderSerializesActiveWriteWithWithdrawal(bool withdrawFirst)
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var receiver = Receiver(fixture, id);
            var request = ReceiverRequest(fixture, handle, id);
            var activationId = fixture.Pin.ActivationId;
            pause.Matches = withdrawFirst
                ? db => db.ChangeTracker.Entries<MemberActivation>()
                    .Any(a => a.Entity.Id == activationId && a.Entity.RevokedAt != null)
                : db => TracksActiveSessionOrderWrite(db, id);

            await using var observer = await fixture.Databases.CreateDbContextAsync(ct);
            Task? withdrawal = null;
            Task<RelaySession>? receiving = null;
            try
            {
                try
                {
                    Task holder = withdrawFirst
                        ? (withdrawal = fixture.Withdraw())
                        : (receiving = ReceiveAsync(receiver, request));
                    await pause.WaitForWriteAsync(holder, ct);

                    Task waiting = withdrawFirst
                        ? (receiving = ReceiveAsync(receiver, request))
                        : (withdrawal = fixture.Withdraw());
                    await WaitForActivationLockAsync(observer, 1, ct, waiting);
                    Assert.False(waiting.IsCompleted);

                    Assert.False(await observer.Sessions.AnyAsync(s => s.Id == id.Value, ct));
                    Assert.False(await observer.Set<MemberActivation>()
                        .AnyAsync(a => a.Id == activationId && a.RevokedAt != null, ct));
                }
                finally { pause.Release(); }

                await withdrawal!.WaitAsync(ct);
                RelaySession? opened = null;
                var error = await Record.ExceptionAsync(async () =>
                {
                    opened = await receiving!.WaitAsync(ct);
                });
                if (withdrawFirst || error is not null)
                    Assert.IsType<InvalidOperationException>(error);
                else
                    Assert.Equal(id, opened!.Id);

                Assert.Equal(!withdrawFirst, await observer.Sessions.AnyAsync(s => s.Id == id.Value, ct));
                var retired = await observer.Set<MemberActivation>().AsNoTracking()
                    .SingleAsync(a => a.Id == activationId, ct);
                Assert.NotNull(retired.RevokedAt);
                Assert.Null(retired.InvalidationCompletedAt);

                var evidence = Assert.Single((await SealOpeningEvidenceAsync(fixture, ct: ct)).Items);
                Assert.Equal(id.Value, Assert.IsType<MemberBackendIntent>(evidence.Backend).SessionId);
                Assert.Equal(withdrawFirst ? MemberOpeningRecovery.Admission.Blocked :
                    MemberOpeningRecovery.Admission.RequiresTransport, evidence.Evidence);

                var current = await receiver.GetAsync().WaitAsync(ct);
                Assert.False(current.Id == id && current.Status == SessionStatus.Active);
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(withdrawal ?? Task.CompletedTask,
                    receiving ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }
        }, pause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionOrderFailedCommitNeverPublishesActiveState(bool committed)
    {
        var fault = new SessionOrderCommitFault(committed);
        return WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(fixture);
            var receiver = Receiver(fixture, id);
            var initial = await receiver.GetAsync();
            var initialState = (initial.Id, initial.Status);
            Assert.Equal(default(SessionId), initial.Id);
            fault.Session = id;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id)));
            Assert.Equal(1, fault.CommitAttempts);
            Assert.Equal(committed ? 1 : 0, fault.Commits);

            await using var observer = await fixture.Databases.CreateDbContextAsync();
            var record = await observer.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id.Value);
            if (committed)
            {
                Assert.NotNull(record);
                Assert.Equal(SessionStatus.Active, record.Status);
            }
            else
            {
                Assert.Null(record);
            }

            var afterFailure = await receiver.GetAsync();
            Assert.Equal(initialState, (afterFailure.Id, afterFailure.Status));
            var activation = await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == fixture.Pin.ActivationId);
            Assert.Null(activation.RevokedAt);
            Assert.Null(activation.InvalidationCompletedAt);

            if (committed)
            {
                // A fresh grain has no cached failure and the member still has approval.
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ReceiveAsync(Receiver(fixture, id), ReceiverRequest(fixture, handle, id)));
                Assert.Equal(1, fault.CommitAttempts);
            }

            await fixture.Withdraw();
            var retired = await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == fixture.Pin.ActivationId);
            Assert.NotNull(retired.RevokedAt);
            Assert.Null(retired.InvalidationCompletedAt);
        }, fault);
    }

    [Fact]
    public Task ServiceSessionOrderCloseBeforeOpenFencesReservedIdAcrossGrains() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(fixture);
            var receiver = Receiver(fixture, id);
            await using var observer = await fixture.Databases.CreateDbContextAsync();
            Assert.False(await observer.Sessions.AnyAsync());

            await receiver.CloseAsync(SessionCloseReason.Revoked);
            Assert.False(await observer.Sessions.AnyAsync());

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReceiveAsync(Receiver(fixture, id), ReceiverRequest(fixture, handle, id)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id)));
            Assert.False(await observer.Sessions.AnyAsync());
        });

    [Fact]
    public Task ServiceSessionOrderStaleCountersCannotReopenClosedSession() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(fixture);
            var receiver = Receiver(fixture, id);
            var opened = await ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id));
            Assert.Equal(SessionStatus.Active, opened.Status);

            await Receiver(fixture, id).CloseAsync(SessionCloseReason.Revoked);
            await using var observer = await fixture.Databases.CreateDbContextAsync();
            var closed = await observer.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value);
            Assert.Equal(SessionStatus.Closed, closed.Status);
            Assert.Equal(SessionCloseReason.Revoked, closed.CloseReason);
            Assert.NotNull(closed.EndedAt);

            await receiver.RecordBytesAsync(123, 456);

            var after = await observer.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value);
            Assert.Equal((closed.Status, closed.CloseReason, closed.EndedAt), (after.Status, after.CloseReason, after.EndedAt));
        });

    private static async Task<(string Handle, SessionId Id)> ReserveSessionOrderAsync(ApprovedOpening fixture,
        CancellationToken ct = default)
    {
        var handle = MintIntentHandle();
        var id = SessionId.New();
        Assert.True(await fixture.HandleAsync(handle, ct));
        Assert.True(await fixture.BackendAsync(handle, id, ct));
        return (handle, id);
    }

    private static bool TracksActiveSessionOrderWrite(DbContext? db, SessionId id) =>
        db is not null && db.ChangeTracker.Entries<SessionRecord>()
            .Any(entry => entry.Entity.Id == id.Value && entry.Entity.Status == SessionStatus.Active);

    private sealed class SessionOrderCommitFault(bool committed, FailFirstSessionClose? close = null) : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        private Guid? _sessionWriteTransaction;

        public SessionId? Session { get; set; }
        public int CommitAttempts { get; private set; }
        public int Commits { get; private set; }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Session is { } id && eventData.Context is { } db && db.ChangeTracker.Entries<SessionRecord>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.Id == id.Value &&
                    entry.Entity.Status == SessionStatus.Active))
            {
                var transaction = db.Database.CurrentTransaction;
                Assert.NotNull(transaction);
                _sessionWriteTransaction = transaction.TransactionId;
            }

            return close?.SavingChangesAsync(eventData, result, cancellationToken) ?? ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (_sessionWriteTransaction == eventData.TransactionId)
            {
                CommitAttempts++;
                if (!committed)
                    throw new IOException("Synthetic failure before the session transaction committed.");
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (_sessionWriteTransaction == eventData.TransactionId)
            {
                Commits++;
                throw new IOException("Synthetic loss of the session commit acknowledgement.");
            }

            return Task.CompletedTask;
        }
    }
}
