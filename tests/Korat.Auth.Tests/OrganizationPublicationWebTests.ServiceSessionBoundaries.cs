using System.Data.Common;
using Korat.Domain;
using Korat.Grains;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceSessionOrderCloseWaitsForActiveWriteAndKeepsFirstCloseReason()
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var request = ReceiverRequest(fixture, handle, id);
            var receiver = Receiver(fixture, id);
            var closer = Receiver(fixture, id);
            var holderPid = 0;
            pause.Matches = db =>
            {
                if (!TracksActiveSessionOrderWrite(db, id)) return false;
                holderPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
                return true;
            };

            await using var observer = await fixture.Databases.CreateDbContextAsync(ct);
            var receiving = ReceiveAsync(receiver, request);
            Task? closing = null;
            try
            {
                try
                {
                    await pause.WaitForWriteAsync(receiving, ct);
                    closing = closer.CloseAsync(SessionCloseReason.Revoked);
                    await WaitForActivationLockAsync(observer, 1, ct, closing);
                    Assert.True(await IsSessionBoundaryBlockerAsync(observer, holderPid, ct));
                    Assert.False(closing.IsCompleted);
                    Assert.False(await observer.Sessions.AnyAsync(s => s.Id == id.Value, ct));
                    Assert.False(await observer.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value, ct));
                }
                finally { pause.Release(); }

                await closing.WaitAsync(ct);
                var openingFailure = await Record.ExceptionAsync(() => receiving.WaitAsync(ct));
                if (openingFailure is null)
                    Assert.Equal(id, (await receiving).Id);
                else
                    Assert.IsType<InvalidOperationException>(openingFailure);
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(receiving, closing ?? Task.CompletedTask)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            var closed = await observer.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value, ct);
            Assert.Equal(SessionStatus.Closed, closed.Status);
            Assert.Equal(SessionCloseReason.Revoked, closed.CloseReason);
            Assert.NotNull(closed.EndedAt);

            await Receiver(fixture, id).CloseAsync(SessionCloseReason.UserClosed).WaitAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(Receiver(fixture, id), request).WaitAsync(ct));
            await AssertNoSessionBoundaryRouteAsync(receiver, ct);

            var after = await observer.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value, ct);
            Assert.Equal((closed.Status, closed.CloseReason, closed.EndedAt), (after.Status, after.CloseReason, after.EndedAt));
            Assert.True(await observer.Set<MemberSessionReceipt>().Where(r => r.SessionId == id.Value)
                .Select(r => r.Sealed).SingleAsync(ct));
        }, pause);
    }

    [Fact]
    public Task ServiceSessionOrderActiveWriteWaitsForEarlySealAndRemainsDenied() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var request = ReceiverRequest(fixture, handle, id);
            var receiver = Receiver(fixture, id);
            await using var observer = await fixture.Databases.CreateDbContextAsync(ct);

            Task? receiving = null;
            try
            {
                await using var holder = await fixture.Databases.CreateDbContextAsync(ct);
                await using var transaction = await holder.Database.BeginTransactionAsync(ct);
                // CloseAsync uses a direct upsert. Hold its early seal at the receipt key.
                Assert.Equal(1, await holder.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberSessionReceipts" ("SessionId", "Sealed") VALUES ({id.Value}, TRUE)
                    """, ct));

                receiving = ReceiveAsync(receiver, request);
                await WaitForActivationLockAsync(observer, 1, ct, receiving);
                var holderPid = ((NpgsqlConnection)holder.Database.GetDbConnection()).ProcessID;
                Assert.True(await IsSessionBoundaryBlockerAsync(observer, holderPid, ct));
                Assert.False(receiving.IsCompleted);
                Assert.False(await observer.Sessions.AnyAsync(ct));
                Assert.False(await observer.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value, ct));
                await transaction.CommitAsync(ct);
            }
            catch
            {
                if (receiving is not null)
                    await Record.ExceptionAsync(() => receiving.WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => receiving.WaitAsync(ct));
            await Receiver(fixture, id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
            await Receiver(fixture, id).CloseAsync(SessionCloseReason.UserClosed).WaitAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(Receiver(fixture, id), request).WaitAsync(ct));
            await AssertNoSessionBoundaryRouteAsync(receiver, ct);
            Assert.False(await observer.Sessions.AnyAsync(ct));
            Assert.True(await observer.Set<MemberSessionReceipt>().Where(r => r.SessionId == id.Value)
                .Select(r => r.Sealed).SingleAsync(ct));
        });

    [Fact]
    public Task ServiceSessionOrderDeadlineBeforeCommitRollsBackActiveWriteAndReceipt()
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var receiver = Receiver(fixture, id);
            await using var observer = await fixture.Databases.CreateDbContextAsync(ct);
            var deadline = await ReadSessionBoundaryDeadlineAsync(fixture, observer, ct);
            pause.Matches = db => TracksActiveSessionOrderWrite(db, id);

            var receiving = ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id));
            try
            {
                await pause.WaitForWriteAsync(receiving, ct);
                fixture.Clock.Now = deadline;
            }
            finally { pause.Release(); }

            await Assert.ThrowsAsync<InvalidOperationException>(() => receiving.WaitAsync(ct));
            await AssertNoSessionBoundaryRouteAsync(receiver, ct);
            Assert.False(await observer.Sessions.AnyAsync(s => s.Id == id.Value, ct));
            Assert.False(await observer.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value, ct));
        }, pause, datedAccess: true);
    }

    [Fact]
    public Task ServiceSessionOrderDeadlineAtCommitAcknowledgementWithholdsRoute()
    {
        var expiry = new SessionBoundaryAfterCommit();
        return WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var receiver = Receiver(fixture, id);
            await using var observer = await fixture.Databases.CreateDbContextAsync(ct);
            var deadline = await ReadSessionBoundaryDeadlineAsync(fixture, observer, ct);
            expiry.Session = id;
            expiry.AfterCommit = async () =>
            {
                Assert.True(await observer.Sessions.AnyAsync(s => s.Id == id.Value && s.Status == SessionStatus.Active, ct));
                Assert.True(await observer.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value, ct));
                fixture.Clock.Now = deadline;
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id)).WaitAsync(ct));
            Assert.Null(expiry.AfterCommit);
            Assert.Equal(deadline, fixture.Clock.Now);
            await AssertNoSessionBoundaryRouteAsync(receiver, ct);
        }, expiry, datedAccess: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionOrderRechecksPermissionAndClosureAtAcknowledgement(bool close)
    {
        var boundary = new SessionBoundaryAfterCommit();
        return WithApprovedOpeningAsync(async fixture =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var (handle, id) = await ReserveSessionOrderAsync(fixture, ct);
            var receiver = Receiver(fixture, id);
            var before = fixture.Clock.Now;
            boundary.Session = id;
            boundary.AfterCommit = async () =>
            {
                var (row, receipt) = await ReadAdmissionReceiverAsync(fixture, id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
                Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                if (close) await Receiver(fixture, id).CloseAsync(SessionCloseReason.Revoked);
                else await fixture.Withdraw();
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReceiveAsync(receiver, ReceiverRequest(fixture, handle, id)).WaitAsync(ct));
            Assert.Null(boundary.AfterCommit);
            Assert.Equal(before, fixture.Clock.Now);
            await AssertNoSessionBoundaryRouteAsync(receiver, ct);
            var (stored, finalReceipt) = await ReadAdmissionReceiverAsync(fixture, id);
            if (close) AssertAdmissionReceiverClosed(stored, finalReceipt);
            else
            {
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(stored).Status);
                Assert.False(Assert.IsType<MemberSessionReceipt>(finalReceipt).Sealed);
                await using var observer = await fixture.Databases.CreateDbContextAsync(ct);
                Assert.NotNull((await observer.Set<MemberActivation>().SingleAsync(ct)).RevokedAt);
            }
        }, boundary);
    }

    private static async Task<DateTimeOffset> ReadSessionBoundaryDeadlineAsync(ApprovedOpening fixture,
        KoratDbContext observer, CancellationToken ct)
    {
        var activation = await observer.Set<MemberActivation>().AsNoTracking()
            .SingleAsync(a => a.Id == fixture.Pin.ActivationId, ct);
        var deadline = new[] { activation.ExpiresAt, activation.PathExpiresAt }.Min();
        Assert.True(fixture.Clock.Now < deadline);
        return deadline;
    }

    private static Task<bool> IsSessionBoundaryBlockerAsync(KoratDbContext observer, int pid, CancellationToken ct) =>
        observer.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE datname = current_database() AND {pid} = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(ct);

    private static async Task AssertNoSessionBoundaryRouteAsync(SessionGrain receiver, CancellationToken ct)
    {
        var current = await receiver.GetAsync().WaitAsync(ct);
        Assert.True(string.IsNullOrEmpty(current.ClientNodeId.Value) ||
            current.Status is SessionStatus.Closed or SessionStatus.Failed);
    }

    private sealed class SessionBoundaryAfterCommit : DbTransactionInterceptor
    {
        public SessionId Session { get; set; }
        public Func<Task>? AfterCommit { get; set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (AfterCommit is { } afterCommit && TracksActiveSessionOrderWrite(eventData.Context, Session))
            {
                await afterCommit();
                AfterCommit = null;
            }
        }
    }
}
