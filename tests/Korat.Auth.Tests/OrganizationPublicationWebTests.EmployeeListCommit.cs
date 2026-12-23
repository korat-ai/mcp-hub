using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeListStatusSignOutBeforeAuditWithholdsVerifiedDetails() =>
        ReviewWhileSessionChangesAsync(SessionChange.SignOut);

    [Fact]
    public Task EmployeeActionsSignOutBeforeAuditDiscardsTheSerializedPage() =>
        ReviewWhileSessionChangesAsync(SessionChange.SignOut, actions: true);

    [Fact]
    public Task EmployeeListStatusSignOutBeforeAuditWithholdsHistoricalDetails() =>
        ReviewWhileSessionChangesAsync(SessionChange.SignOut, stream: false);

    [Fact]
    public Task EmployeeListStatusConcurrentSessionRefreshDoesNotRepeatRemoteWork() =>
        ReviewWhileSessionChangesAsync(SessionChange.Refresh);

    [Fact]
    public Task EmployeeListStatusRetryCannotExtendTheOriginalDeadline() =>
        ReviewWhileSessionChangesAsync(SessionChange.RefreshAfterDeadline);

    [Fact]
    public Task EmployeeListStatusRetryCannotReuseProofAcrossAStreamGap() =>
        ReviewWhileSessionChangesAsync(SessionChange.RefreshWithGap);

    [Fact]
    public Task EmployeeListStatusCannotCommitWithAnUnresolvedSignOut()
    {
        var pause = new PauseBeforeReviewAppend();
        return WithEmployeeListStatusAsync(async card =>
        {
            var head = await card.Db.AuditChainHead.AsNoTracking().SingleAsync();
            await using var writer = await card.Db.Database.BeginTransactionAsync();
            pause.Armed = true;
            var pending = card.GetAsync();
            try
            {
                Assert.Same(pause.Reached.Task, await Task.WhenAny(pause.Reached.Task, pending)
                    .WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(1, await card.Db.AuthSessions.Where(s => s.Id == card.ViewerSession)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, card.Clock.Now))
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally { pause.Resume.TrySetResult(); }

            // The writer still owns the session. The reader must release the
            // audit head without waiting for this transaction to commit.
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(ServiceUnavailable, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(4, card.Reads.Calls.Count);
            await card.Db.Database.ExecuteSqlRawAsync(
                """SELECT "Id" FROM "AuditChainHead" WHERE "Id" = 1 FOR UPDATE NOWAIT""");
            await writer.RollbackAsync();
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            Assert.Equivalent(head, await card.Db.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
        }, pause: pause);
    }

    private enum SessionChange { SignOut, Refresh, RefreshAfterDeadline, RefreshWithGap }

    private static Task ReviewWhileSessionChangesAsync(SessionChange change, bool stream = true, bool actions = false)
    {
        var pause = new PauseBeforeReviewAppend();
        return WithEmployeeListStatusAsync(async card =>
        {
            var head = await card.Db.AuditChainHead.AsNoTracking().SingleAsync();
            pause.Armed = true;
            var pending = actions ? card.Owner.Client.GetAsync(ActionPath(card.Path)) : card.GetAsync();
            try
            {
                Assert.Same(pause.Reached.Task, await Task.WhenAny(pause.Reached.Task, pending)
                    .WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(stream ? 4 : 0, card.Reads.Calls.Count);
                var login = card.Db.AuthSessions.Where(s => s.Id == card.ViewerSession);
                var write = change == SessionChange.SignOut
                    ? login.ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, card.Clock.Now))
                    : login.ExecuteUpdateAsync(x => x.SetProperty(s => s.LastUsedAt, card.Clock.Now));
                Assert.Equal(1, await write.WaitAsync(TimeSpan.FromSeconds(5)));
                if (change == SessionChange.RefreshAfterDeadline)
                    card.Clock.Now = card.Clock.Now.AddSeconds(61);
                if (change == SessionChange.RefreshWithGap)
                {
                    var key = card.Reads.Key;
                    card.Db.Add(new MemberToolStreamGap { SessionId = key.SessionId, StreamId = key.StreamId });
                    await card.Db.SaveChangesAsync();
                }
            }
            finally { pause.Resume.TrySetResult(); }

            using var response = await pending;
            Assert.Equal(stream ? 4 : 0, card.Reads.Calls.Count);
            if (change is SessionChange.Refresh or SessionChange.RefreshWithGap)
            {
                await card.AssertStatusAsync(response, change == SessionChange.Refresh ? "verified" : "unconfirmed");
                return;
            }
            Assert.Equal(change == SessionChange.SignOut ? Forbidden : ServiceUnavailable, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            Assert.Equivalent(head, await card.Db.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
        }, stream, pause);
    }
}
