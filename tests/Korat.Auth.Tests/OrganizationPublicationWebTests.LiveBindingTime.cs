using System.Data.Common;
using Korat.Cloud.Web.Spaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task LiveBindingStopsExactlyAtThePersistedActivationDeadline() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            await DateIssuedAccessAsync(db);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            var deadline = request.ExpiresAt;
            clock.Now = deadline.AddTicks(-10); // PostgreSQL stores microseconds.
            var last = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(deadline, last.ExpiresAt);
            clock.Now = deadline;
            Assert.Null(await ResolveLiveBindingForTestAsync(second, key));
        });

    [Theory]
    [InlineData("elapsed")]
    [InlineData("clock rolled back")]
    [InlineData("canceled")]
    public Task LiveBindingRechecksAfterARealDatabaseWait(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            await DateIssuedAccessAsync(db);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            var deadline = request.ExpiresAt;
            clock.Now = deadline.AddSeconds(-1);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));

            // SELECT is compatible with a row lock. Hold an exclusive table lock
            // on the registration so PostgreSQL reports the actual reader wait.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var reader = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            await using var blocker = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "OpenIddictApplications" IN ACCESS EXCLUSIVE MODE""", timeout.Token);
            var resolve = ResolveLiveBindingForTestAsync(second, key, reader.Token);
            await WaitForActivationLockAsync(db, 1, timeout.Token, resolve);

            if (change == "canceled")
            {
                reader.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await resolve);
            }
            else
            {
                clock.Now = change == "elapsed" ? deadline : deadline.AddSeconds(-2);
                await blocker.CommitAsync(timeout.Token);
                Assert.Null(await resolve);
            }
        });

    [Fact]
    public Task LiveBindingRechecksDirectoryFreshnessAfterTheReadTransactionCommits() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            var deadline = clock.Now + DirectoryFixtureLifetime;
            clock.Now = deadline.AddSeconds(-1);
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));

            var observer = new AdvanceLiveBindingClockOnCommit(clock);
            await using var readHost = await StartAsync(db.Database.GetConnectionString()!, clock, observer);
            observer.Armed = true;
            Assert.Null(await ResolveLiveBindingForTestAsync(readHost.Services, key));
            Assert.False(observer.Armed);
            Assert.True(clock.Now >= deadline);
            Assert.True(clock.Now < request.ExpiresAt && clock.Now < member.ProofExpiresAt);
        }, directoryExpiry: true);

    private sealed class AdvanceLiveBindingClockOnCommit(ReviewClock clock) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                clock.Now += TimeSpan.FromSeconds(6);
            }
            return Task.CompletedTask;
        }
    }
}
