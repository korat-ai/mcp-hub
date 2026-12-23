using Korat.Cloud.Security.Audit;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeListStatusSignOutBeforeAuditWithholdsVerifiedDetails() =>
        ReviewWhileSessionChangesAsync(stream: true, signOut: true);

    [Fact]
    public Task EmployeeListStatusSignOutBeforeAuditWithholdsHistoricalDetails() =>
        ReviewWhileSessionChangesAsync(stream: false, signOut: true);

    [Fact]
    public Task EmployeeListStatusConcurrentSessionRefreshDoesNotRepeatRemoteWork() =>
        ReviewWhileSessionChangesAsync(stream: true, signOut: false);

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

    private static Task ReviewWhileSessionChangesAsync(bool stream, bool signOut)
    {
        var pause = new PauseBeforeReviewAppend();
        return WithEmployeeListStatusAsync(async card =>
        {
            var head = await card.Db.AuditChainHead.AsNoTracking().SingleAsync();
            pause.Armed = true;
            var pending = card.GetAsync();
            try
            {
                Assert.Same(pause.Reached.Task, await Task.WhenAny(pause.Reached.Task, pending)
                    .WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(stream ? 4 : 0, card.Reads.Calls.Count);
                var login = card.Db.AuthSessions.Where(s => s.Id == card.ViewerSession);
                var write = signOut
                    ? login.ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, card.Clock.Now))
                    : login.ExecuteUpdateAsync(x => x.SetProperty(s => s.LastUsedAt, card.Clock.Now));
                Assert.Equal(1, await write.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally { pause.Resume.TrySetResult(); }

            using var response = await pending;
            Assert.Equal(stream ? 4 : 0, card.Reads.Calls.Count);
            if (!signOut)
            {
                await card.AssertStatusAsync(response, "verified");
                return;
            }
            Assert.Equal(Forbidden, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            Assert.Equivalent(head, await card.Db.AuditChainHead.AsNoTracking().SingleAsync(), strict: true);
        }, stream, pause);
    }
}
