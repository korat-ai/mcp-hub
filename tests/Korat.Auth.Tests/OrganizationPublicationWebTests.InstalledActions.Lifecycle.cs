using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task InstalledActionsOrdinaryAccessNeedsTheOriginalAdmissionButNoObservation() =>
        WithEmployeeListStatusAsync(seed => WithInstalledConnectionAsync(seed, async source =>
        {
            var ordinary = source.Admission with { Enrollment = MemberActionEnrollment.Compatible };
            var live = source.Grain.BindMemberActionLive(ordinary);
            var card = source.Card;
            Assert.True(live.IsActive(ordinary));
            Assert.False(live.IsActive(source.Admission));
            AssertReaderWithheld(await ReaderListAsync(card, source.Live, ordinary));
            AssertReaderWithheld(await ReaderListAsync(card, live, source.Admission));
            foreach (var mismatch in new[]
            {
                ordinary with { ReceiverId = Guid.NewGuid() },
                ordinary with { SessionId = seed.Scope.SessionId },
                ordinary with { ConnectionId = seed.Reads.Key.ConnectionId },
                ordinary with { Handle = seed.Reads.Key.Handle },
                ordinary with { Pin = ordinary.Pin with { OwnerId = Guid.NewGuid() } },
                ReaderAdmission(seed)
            })
            {
                Assert.False(live.IsActive(mismatch));
                Assert.False(source.Grain.BindMemberActionLive(mismatch).IsActive(mismatch));
                AssertReaderWithheld(await ReaderListAsync(card, live, mismatch));
            }
            var original = await ReaderSelectAsync(card, live, "get_runbook", ordinary);
            Assert.Equal(MemberActionClient.UseServiceRoute, original.Client);
            Assert.NotNull(original.Ticket);
            await source.NotifyAsync();
            var after = source.Grain.BindMemberActionLive(ordinary);
            Assert.Null(after.ReadLocal(card.Reads.Key));
            Assert.Equal(MemberActionClient.UseServiceRoute, (await ReaderListAsync(card, after, ordinary)).Client);
            Assert.Equal(MemberActionClient.UseServiceRoute,
                (await ReaderRecheckAsync(card, after, "get_runbook", original.Ticket, ordinary)).Client);
            AssertReaderWithheld(await source.ListAsync());
        }), reviewSeconds: 3600);

    [Fact]
    public Task InstalledActionsWorkerChangeIsVisibleBeforeLocalNotification() =>
        WithInstalledActionsAsync(async source =>
        {
            var original = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var live = source.Live;
            var key = source.Card.Reads.Key;
            Assert.Equal(original.Witness, live.ReadLocal(key));
            var deliver = await source.HoldNotificationAsync();
            // Until the callback arrives, the local catalog alone still agrees.
            Assert.Equal(original.Witness, live.ReadLocal(key));
            Assert.Null(await live.ReadWorker(source.Token));
            AssertReaderWithheld(await source.RecheckAsync(original));
            AssertReaderWithheld(await source.ListAsync());
            await deliver();
            Assert.Null(live.ReadLocal(key));
        });

    [Theory]
    [InlineData("receiver")]
    [InlineData("delivery")]
    [InlineData("closed")]
    [InlineData("missing")]
    [InlineData("forgotten")]
    [InlineData("refresh")]
    public Task InstalledActionsLateWorkerResultCannotMoveToAReplacement(string changed) =>
        WithInstalledActionsAsync(async source =>
        {
            var key = source.Card.Reads.Key;
            var original = source.Live;
            Assert.NotNull(original.ReadLocal(key));
            Assert.Equal(source.Card.Reads.Stamp, await original.ReadWorker(source.Token));
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.BeforeStampReturn = ct => { reached.TrySetResult(); return release.Task.WaitAsync(ct); };
            var pending = original.ReadWorker(source.Token);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                source.BeforeStampReturn = null;
                if (changed == "refresh")
                {
                    await source.NotifyAsync();
                    await source.RefreshAsync();
                    Assert.NotEqual(key.Revision, source.Card.Reads.Key.Revision);
                    Assert.NotNull(source.Live.ReadLocal(source.Card.Reads.Key));
                    Assert.Null(original.ReadLocal(source.Card.Reads.Key));
                }
                else if (changed == "forgotten")
                {
                    // Confirmation can be lost before the local publication is cleared.
                    source.Card.Scope.Forget(key.Revision);
                    Assert.Null(original.ReadLocal(key));
                }
                else MemberCatalogTests.RetireInstalledBinding(source.Grain, source.Backend, changed);
                Assert.False(pending.IsCompleted);
            }
            finally { release.TrySetResult(); }
            Assert.Null(await pending.WaitAsync(source.Token));
            Assert.Null(original.ReadLocal(key));
            var requests = 0;
            source.BeforeStampReturn = _ => { requests++; return Task.CompletedTask; };
            Assert.Null(await original.ReadWorker(source.Token));
            Assert.Equal(0, requests);
            source.BeforeStampReturn = null;
            AssertReaderWithheld(await ReaderListAsync(source.Card, original, source.Admission));
            if (changed == "refresh")
                Assert.Equal(MemberActionClient.Selected, (await source.SelectAsync()).Client);
            if (changed is "missing" or "forgotten")
                AssertReaderWithheld(await source.ListAsync());
        });

    [Fact]
    public Task InstalledActionsCallerCancellationReachesThePendingWorker() =>
        WithInstalledActionsAsync(async source =>
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.BeforeStampReturn = ct =>
            {
                reached.TrySetResult(ct);
                // A worker may not observe cancellation until its transport finishes.
                return release.Task;
            };
            var pending = ReaderListAsync(source.Card, source.Live, source.Admission, ct: caller.Token);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                var token = await reached.Task;
                Assert.False(token.IsCancellationRequested);
                caller.Cancel();
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    pending.WaitAsync(TimeSpan.FromSeconds(1)));
                Assert.Equal(caller.Token, cancelled.CancellationToken);
                Assert.True(token.IsCancellationRequested);
                Assert.False(release.Task.IsCompleted);
            }
            finally { release.TrySetResult(); }
            source.BeforeStampReturn = null;
            Assert.Equal(MemberActionClient.Selected, (await source.ListAsync()).Client);
        });

    [Fact]
    public Task InstalledActionsNotificationDuringFinalWorkerWaitStopsRecheck() =>
        WithInstalledActionsAsync(async source =>
        {
            var selected = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = 0;
            source.BeforeStampReturn = ct =>
            {
                if (++read != 2) return Task.CompletedTask;
                reached.TrySetResult(ct);
                return release.Task.WaitAsync(ct);
            };
            var pending = source.RecheckAsync(selected);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(source.Token));
                await source.NotifyAsync();
                Assert.False(pending.IsCompleted);
                Assert.False((await reached.Task).IsCancellationRequested);
            }
            finally { release.TrySetResult(); }
            AssertReaderWithheld(await pending.WaitAsync(source.Token));
            Assert.Equal(2, read);
        });

    [Fact]
    public Task InstalledActionsCaptureExpiryOverridesMatchingLiveEvidence() =>
        WithEmployeeListStatusAsync(seed => WithInstalledConnectionAsync(seed, async source =>
        {
            await source.AllowAsync();
            var selection = Assert.IsType<MemberActionTicket>((await source.SelectAsync()).Ticket);
            var card = source.Card;
            var saved = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            card.Clock.Now = Assert.IsType<DateTimeOffset>(saved.SnapshotCapturedAt).AddSeconds(60);
            Assert.Equal(selection.Witness, source.Live.ReadLocal(card.Reads.Key));
            Assert.Equal(card.Reads.Stamp, await source.Live.ReadWorker(source.Token));
            AssertReaderWithheld(await source.ListAsync());
            AssertReaderWithheld(await source.SelectAsync());
            AssertReaderWithheld(await source.RecheckAsync(selection));
        }), reviewSeconds: 60);

    [Fact]
    public Task InstalledActionsAnotherConnectionCannotResumeAnEarlierSelection() =>
        WithInstalledActionsAsync(async first =>
        {
            var before = Assert.IsType<MemberActionTicket>((await first.SelectAsync()).Ticket);
            await WithInstalledConnectionAsync(first.Card, async second =>
            {
                Assert.Equal(first.Admission.Pin, second.Admission.Pin);
                Assert.NotEqual(first.Admission.SessionId, second.Admission.SessionId);
                Assert.NotEqual(first.Admission.ReceiverId, second.Admission.ReceiverId);
                Assert.False(first.Live.IsActive(second.Admission));
                Assert.Null(first.Live.ReadLocal(second.Card.Reads.Key));
                AssertReaderWithheld(await first.ListAsync());
                await second.AllowAsync();
                var fresh = Assert.IsType<MemberActionTicket>((await second.SelectAsync()).Ticket);
                AssertReaderWithheld(await second.RecheckAsync(before));
                AssertReaderWithheld(await first.RecheckAsync(before));
                Assert.Equal(MemberActionClient.Selected, (await second.RecheckAsync(fresh)).Client);
            });
        });

    [Fact]
    public Task InstalledActionsRevokingOneEmployeeLeavesTheColleaguesCatalogCurrent() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            await using var db = Database(setup);
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(setup, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var anna = await SignInAsync(setup, "employee");
            using var boris = await SignInAsync(setup, "second-employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var a = await InviteAsync(owner, space, anna);
            var b = await InviteAsync(owner, space, boris);
            var server = await AddSourceAsync(setup, space.SpaceId);
            var first = await ActivateActionPolicyAsync(setup, db, clock, anna, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, a, server.Id.Value));
            var peer = await ActivateActionPolicyAsync(setup, db, clock, boris, owner, session,
                await PublishForRenewalAsync(owner, reviewer, review, b, server.Id.Value));
            await WithInstalledConnectionAsync(first, async one =>
            {
                await one.AllowAsync();
                var initial = Assert.IsType<MemberActionTicket>((await one.SelectAsync()).Ticket);
                await WithInstalledConnectionAsync(peer, async two =>
                {
                    Assert.Equal(one.Admission.Pin.ServerId, two.Admission.Pin.ServerId);
                    Assert.NotEqual(one.Admission.Consumer, two.Admission.Consumer);
                    await two.AllowAsync();
                    var current = Assert.IsType<MemberActionTicket>((await two.SelectAsync()).Ticket);
                    await first.Withdraw();
                    AssertReaderWithheld(await one.RecheckAsync(initial));
                    AssertReaderWithheld(await one.ListAsync());
                    // Withdrawal also retires the original notification worker. Verify its exact
                    // close before checking the other employee and asserting no extra events.
                    await one.ExpectWorkerClosedAsync();
                    Assert.Equal(MemberActionClient.Selected, (await two.RecheckAsync(current)).Client);
                    var visible = Assert.Single((await two.ListAsync()).Tools);
                    Assert.Equal("get_runbook", visible.GetProperty("name").GetString());
                });
            });
            AssertNoClusterCalls(setup);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings["Organizations:MemberToolReviewMaxAgeSeconds:Default"] = "3600";
        });
}
