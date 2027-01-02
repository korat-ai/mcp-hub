using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceOpeningCountsBothConcurrentHandlesForTheSameApproval()
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var firstHandle = MintIntentHandle();
            var secondHandle = MintIntentHandle();
            var activationId = opening.Pin.ActivationId;
            pause.Matches = db => db.ChangeTracker.Entries<MemberHandleIntent>()
                .Any(h => h.Entity.Handle == firstHandle);

            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var coverage = observer.Set<MemberOpeningCoverage>().AsNoTracking()
                .Where(c => c.ActivationId == activationId);
            var handles = observer.Set<MemberHandleIntent>().AsNoTracking()
                .Where(h => h.ActivationId == activationId);
            var first = opening.HandleAsync(firstHandle, ct);
            Task<bool>? second = null;
            try
            {
                try
                {
                    await pause.WaitForWriteAsync(first, ct);
                    second = opening.HandleAsync(secondHandle, ct);
                    await WaitForActivationLockAsync(observer, 1, ct, second);
                    Assert.False(second.IsCompleted);
                    Assert.Equal(0L, await coverage.Select(c => c.HandleCount).SingleAsync(ct));
                    Assert.False(await handles.AnyAsync(ct));
                }
                finally { pause.Release(); }

                var results = await Task.WhenAll(first, second!).WaitAsync(ct);
                Assert.All(results, result => Assert.True(result));
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(first, second ?? Task.CompletedTask)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            await opening.Withdraw();
            Assert.Equal(2L, await coverage.Select(c => c.HandleCount).SingleAsync(ct));
            var persisted = await handles.Select(h => h.Handle).ToListAsync(ct);
            Assert.Equal(2, persisted.Count);
            Assert.Contains(firstHandle, persisted);
            Assert.Contains(secondHandle, persisted);
            var summary = await InspectOpeningHistoryAsync(opening, ct);
            Assert.True(summary.HasHandles);
            Assert.Equal(Korat.Cloud.Mcp.Space.MemberOpeningRecovery.OpeningHistory.Recorded, summary.History);
        }, pause);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ServiceOpeningSerializesWithWithdrawal(bool backend, bool withdrawFirst)
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var session = SessionId.New();
            if (backend)
                Assert.True(await opening.HandleAsync(handle, ct));

            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var original = await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == opening.Pin.ActivationId, ct);
            var request = await observer.Set<MemberServiceRequest>().AsNoTracking()
                .SingleAsync(r => r.Id == original.RequestId, ct);
            pause.Matches = withdrawFirst
                ? db => db.ChangeTracker.Entries<MemberActivation>()
                    .Any(a => a.Entity.Id == original.Id && a.Entity.RevokedAt != null)
                : MatchesOpeningWrite(backend, handle, session);

            Task<bool> Reserve() => backend
                ? opening.BackendAsync(handle, session, ct)
                : opening.HandleAsync(handle, ct);

            Task? withdrawal = null;
            Task<bool>? reservation = null;
            try
            {
                try
                {
                    Task holder = withdrawFirst ? (withdrawal = opening.Withdraw()) : (reservation = Reserve());
                    await pause.WaitForWriteAsync(holder, ct);

                    Task waiting = withdrawFirst ? (reservation = Reserve()) : (withdrawal = opening.Withdraw());
                    await WaitForActivationLockAsync(observer, 1, ct, waiting);
                    Assert.False(waiting.IsCompleted);

                    Assert.Equal(backend, await observer.Set<MemberHandleIntent>().AnyAsync(h => h.Handle == handle, ct));
                    Assert.False(await observer.Set<MemberBackendIntent>().AnyAsync(b => b.SessionId == session.Value, ct));
                    Assert.False(await observer.Set<MemberActivation>().AnyAsync(a => a.Id == original.Id && a.RevokedAt != null, ct));
                    Assert.False(await observer.Set<MemberInvalidationProgress>().AnyAsync(p => p.ActivationId == original.Id, ct));
                }
                finally { pause.Release(); }

                Assert.Equal(!withdrawFirst, await reservation!.WaitAsync(ct));
                await withdrawal!.WaitAsync(ct);
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(withdrawal ?? Task.CompletedTask,
                    reservation ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }

            await using var check = await opening.Databases.CreateDbContextAsync(ct);
            var retired = await check.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Id, ct);
            Assert.NotNull(retired.RevokedAt);
            Assert.Equal("withdrawn", retired.RevocationReason);
            Assert.NotEqual(original.Version, retired.Version);
            Assert.Null(retired.InvalidationCompletedAt);
            Assert.Equal("withdrawn", await check.Set<MemberServiceRequest>().Where(r => r.Id == original.RequestId)
                .Select(r => r.Status).SingleAsync(ct));
            var progress = await check.Set<MemberInvalidationProgress>().AsNoTracking()
                .SingleAsync(p => p.ActivationId == original.Id, ct);
            Assert.Null(progress.ClaimId);
            Assert.False(progress.RegistryDone);
            Assert.False(progress.BackendDone);

            var handles = await check.Set<MemberHandleIntent>().AsNoTracking()
                .Where(h => h.ActivationId == original.Id).ToListAsync(ct);
            var coverage = await check.Set<MemberOpeningCoverage>().AsNoTracking()
                .SingleAsync(c => c.ActivationId == original.Id, ct);
            Assert.Equal(original.Version, coverage.ActivationVersion);
            Assert.Equal(backend || !withdrawFirst ? 1L : 0L, coverage.HandleCount);
            Assert.Equal(backend || !withdrawFirst
                    ? Korat.Cloud.Mcp.Space.MemberOpeningRecovery.OpeningHistory.Recorded
                    : Korat.Cloud.Mcp.Space.MemberOpeningRecovery.OpeningHistory.NoOpenings,
                (await InspectOpeningHistoryAsync(opening, ct)).History);
            if (backend || !withdrawFirst)
            {
                var saved = Assert.Single(handles);
                Assert.Equal(handle, saved.Handle);
                Assert.Equal(opening.Pin.Stamp, saved.Stamp);
                Assert.Equal(opening.Pin.GrantId, saved.GrantId);
                Assert.Equal(opening.Consumer.Value, saved.ConsumerId);
                Assert.Equal(original.Version, saved.ActivationVersion);
            }
            else
            {
                Assert.Empty(handles);
            }

            var children = await check.Set<MemberBackendIntent>().AsNoTracking().Where(b => b.Handle == handle).ToListAsync(ct);
            if (backend && !withdrawFirst)
            {
                var saved = Assert.Single(children);
                Assert.Equal(session.Value, saved.SessionId);
                Assert.Equal(request.ExecutionBinding, saved.ExecutionBinding);
                Assert.Equal(opening.Target.Grant.ApprovedDefinitionDigest, saved.DefinitionDigest);
                Assert.Equal(opening.Target.Server.Transport, saved.Transport);
                var publisher = McpServerTransports.IsHttpCloud(saved.Transport) ? "" : opening.Target.Server.PublisherNodeId.Value;
                Assert.Equal(publisher, saved.PublisherNodeId);
            }
            else
            {
                Assert.Empty(children);
            }
            Assert.False(await check.Sessions.AnyAsync(s => s.Id == session.Value, ct));
        }, pause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceOpeningRollsBackWhenTheDeadlinePassesBeforeCommit(bool backend)
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var session = SessionId.New();
            if (backend)
                Assert.True(await opening.HandleAsync(handle, ct));

            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var activation = await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == opening.Pin.ActivationId, ct);
            var deadline = new[] { activation.ExpiresAt, activation.PathExpiresAt }.Min();
            Assert.True(opening.Clock.Now < deadline);

            pause.Matches = MatchesOpeningWrite(backend, handle, session);
            var reservation = backend ? opening.BackendAsync(handle, session, ct) : opening.HandleAsync(handle, ct);
            try
            {
                await pause.WaitForWriteAsync(reservation, ct);
                opening.Clock.Now = deadline;
            }
            finally { pause.Release(); }

            Assert.False(await reservation.WaitAsync(ct));
            Assert.Equal(backend, await observer.Set<MemberHandleIntent>().AnyAsync(h => h.Handle == handle, ct));
            Assert.False(await observer.Set<MemberBackendIntent>().AnyAsync(b => b.SessionId == session.Value, ct));
            Assert.Equal(backend ? 1L : 0L, await observer.Set<MemberOpeningCoverage>()
                .Where(c => c.ActivationId == activation.Id).Select(c => c.HandleCount).SingleAsync(ct));
        }, pause, datedAccess: true);
    }

    private static Func<DbContext, bool> MatchesOpeningWrite(bool backend, string handle, SessionId session) =>
        backend
            ? db => db.ChangeTracker.Entries<MemberBackendIntent>().Any(b => b.Entity.SessionId == session.Value)
            : db => db.ChangeTracker.Entries<MemberHandleIntent>().Any(h => h.Entity.Handle == handle);

    private sealed class ServiceOpeningCommitPause : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _commit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<DbContext, bool>? Matches { get; set; }

        public async Task WaitForWriteAsync(Task holder, CancellationToken ct)
        {
            var written = _written.Task.WaitAsync(ct);
            if (await Task.WhenAny(written, holder) == holder)
            {
                await holder;
                Assert.Fail("The transaction completed before the expected write was intercepted.");
            }
            await written;
        }

        public void Release() => _commit.TrySetResult();

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && Matches?.Invoke(db) == true)
            {
                Assert.NotNull(db.Database.CurrentTransaction);
                if (_written.TrySetResult())
                    await _commit.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }
}
