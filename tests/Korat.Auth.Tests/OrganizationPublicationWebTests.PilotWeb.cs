using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            var fixture = await PreparePilotWebAsync(start, ct);
            var space = fixture.Space;
            void Configure(IConfiguration settings) => SetPilot(settings, space.OrganizationId!.Value,
                space.SpaceId, fixture.Server, fixture.Revision);

            var fault = new ResponseFault();
            await using var reader = await start(observer: new InterruptReceiverConfirmation(fault, before: true), pilot: Configure);
            using var employee = await SignInAsync(reader, "employee");
            using var peer = await SignInAsync(reader, "peer");
            Assert.Equal(fixture.Publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);

            RegisteredRunbookApproval original;
            MemberReceiverReservation receiver;
            IssuedRemovalDetail pending;
            IssuedRemovalDetail missed;
            var handle = MintIntentHandle();
            await using var evidence = Database(reader);
            Task<MemberReceiverStop> ReadStopAsync() => evidence.Set<MemberReceiverStop>().AsNoTracking()
                .SingleAsync(row => row.Handle == handle, ct);
            Guid receiverId;
            var listener = reader.Services.GetRequiredService<PilotWebListener>();

            // The employee stays on the same server while the owner changes servers.
            await using (var writer = await start(pilot: Configure))
            {
                Assert.NotEqual(listener.Port(reader), listener.Port(writer));
                using var owner = await SignInAsync(writer, "owner");
                using var exchange = CreateRenewalClient(writer);
                original = await ApproveRegisteredRunbookAsync(reader, reader, exchange, owner, employee,
                    fixture.Publication, clock, () => CloseRegisteredAssignmentAsync(owner, fixture.Assignment));
                receiver = await ReserveReceiverAsync(original.Opening, handle, ct);
                Assert.True(await receiver.StartAsync(ct));
                var started = await ReadStopAsync();
                Assert.NotNull(started.StartedAt);
                Assert.Null(started.DrainedAt);
                receiverId = started.ReceiverId;
                await original.Opening.Withdraw();
                Assert.False(await original.Principal.CanDeliverAsync(ct));
                Assert.Empty((await ReadServicesAsync(employee)).Catalog);
                Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);

                pending = await ReadPilotRemovalAsync(owner, fixture);
                Assert.Equal(("pending", null), (pending.Summary.Status, pending.Summary.CompletedAt));
                var item = Assert.Single(pending.Items);
                Assert.Equal(("pending", null, null, null), (item.Status, item.Reason, item.CheckedAt, item.CompletedAt));

                // The first notification fails before reaching the receiver.
                var lost = await RecoverPilotWebAsync(writer, original.Opening, handle,
                    () => Task.FromException<bool>(new TimeoutException("Synthetic missed notification.")), ct);
                Assert.False(lost.Completed);
                Assert.Equal(1, lost.Page.Unknown);
                Assert.Equal(0, lost.Page.AggregatorMatches);
                missed = await AssertPilotWaitingAsync(owner, fixture, original.Opening, pending, handle, ct);
                await writer.StopAsync(ct);
                Assert.True(writer.Lifetime.ApplicationStopped.IsCancellationRequested);
            }

            await using var replacement = await start(pilot: Configure);
            Assert.NotEqual(listener.Port(reader), listener.Port(replacement));
            using var manager = await SignInAsync(replacement, "owner");
            var afterRestart = await ReadPilotRemovalAsync(manager, fixture);
            Assert.Equal(missed.Summary, afterRestart.Summary);
            Assert.Equal(missed.Items, afterRestart.Items);

            // The next notification reaches the receiver, but its confirmation cannot commit.
            fault.Armed = true;
            var interrupted = await RecoverPilotWebAsync(replacement, original.Opening, handle,
                async () => { await receiver.ConfirmAsync(ct); return true; }, ct);
            fault.Armed = false;
            Assert.Equal(1, fault.Observed);
            Assert.False(interrupted.Completed);
            Assert.Equal(0, interrupted.Page.AggregatorMatches);
            var waiting = await AssertPilotWaitingAsync(manager, fixture, original.Opening, pending, handle, ct);
            Assert.True(waiting.Items.Single().CheckedAt > missed.Items.Single().CheckedAt);

            // The employee can return while the first shutdown is still outstanding.
            // Completing the old assignment must leave the new one alone.
            var (fresh, freshPublication) = await ReinvitePilotEmployeeAsync(reader, replacement, manager, employee, fixture, clock);
            Assert.NotEqual(original.Opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            Assert.False(await original.Principal.CanDeliverAsync(ct));
            Assert.True(await fresh.Principal.CanDeliverAsync(ct));
            var afterReinvite = await ReadPilotRemovalAsync(manager, fixture);
            Assert.Equal(waiting.Summary, afterReinvite.Summary);
            Assert.Equal(waiting.Items, afterReinvite.Items);

            // Reconcile the original receiver, with no writes to retry dates or outcome columns.
            var done = await RecoverPilotWebAsync(replacement, original.Opening, handle,
                async () => { await receiver.ConfirmAsync(ct); return true; }, ct);
            Assert.True(done.Completed);
            Assert.Equal(1, done.Page.AggregatorMatches);
            var drained = await ReadStopAsync();
            Assert.Equal(receiverId, drained.ReceiverId);
            Assert.NotNull(drained.DrainedAt);
            await using var db = Database(replacement);
            var id = original.Opening.Pin.ActivationId;
            await AssertInvalidationCompletionAsync(db, id, ct);
            var finished = (await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == id, ct))
                .InvalidationCompletedAt;
            Assert.True(finished > waiting.Items.Single().CheckedAt);
            var completed = await ReadPilotRemovalAsync(manager, fixture);
            Assert.Equal(pending.Summary with { Status = "completed", CompletedAt = finished }, completed.Summary);
            Assert.Equal(Assert.Single(pending.Items) with
            {
                Status = "completed", CheckedAt = finished, CompletedAt = finished
            }, Assert.Single(completed.Items));

            // A second reader of the same history must not recreate the original job.
            using var secondView = await SignInAsync(reader, "owner");
            var reopened = await ReadPilotRemovalAsync(secondView, fixture);
            Assert.Equal(completed.Summary, reopened.Summary);
            Assert.Equal(completed.Items, reopened.Items);
            Assert.Equal(fixture.Server, fresh.Opening.Pin.ServerId);
            Assert.Equal(freshPublication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.False(await original.Principal.CanDeliverAsync(ct));
            Assert.True(await fresh.Principal.CanDeliverAsync(ct));
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            await AssertInvalidationCompletionAsync(db, id, ct);
        }, dcr: false, useHttps: true);

    private sealed record PilotWebSetup(SharingSpace Space, string Server, Guid Revision,
        Guid Review, Guid Assignment, Guid Publication, Guid PeerPublication);

    private static async Task<PilotWebSetup> PreparePilotWebAsync(StartRegisteredHost start, CancellationToken ct)
    {
        await using var setup = await start();
        using var owner = await SignInAsync(setup, "owner");
        using var reviewer = await SignInAsync(setup, "reviewer");
        using var employee = await SignInAsync(setup, "employee");
        using var peer = await SignInAsync(setup, "peer");
        var space = await EnableAsync(owner);
        var review = await InviteAsync(owner, space, reviewer);
        var assignment = await InviteAsync(owner, space, employee);
        var other = await InviteAsync(owner, space, peer);
        var server = (await AddSourceAsync(setup, space.SpaceId, name: "Runbooks")).Id.Value;
        var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, server);
        var second = await PublishForRenewalAsync(owner, reviewer, review, other, server);
        await using var db = Database(setup);
        var row = await db.Set<OrganizationPublication>().SingleAsync(p => p.Id == publication, ct);
        return new(space, server, row.SourceRevision, review, assignment, publication, second);
    }

    private static async Task<(RegisteredRunbookApproval, Guid)> ReinvitePilotEmployeeAsync(WebApplication reader,
        WebApplication writer, Account owner, Account employee, PilotWebSetup fixture, ReviewClock clock)
    {
        using var reviewer = await SignInAsync(writer, "reviewer");
        var newAssignment = await InviteAsync(owner, fixture.Space, employee);
        Assert.NotEqual(fixture.Assignment, newAssignment);
        Assert.Empty((await ReadServicesAsync(employee)).Catalog);
        await WithdrawStaleAsync(owner, fixture.Publication);
        var publication = await PublishForRenewalAsync(owner, reviewer, fixture.Review, newAssignment, fixture.Server);
        Assert.NotEqual(fixture.Publication, publication);
        Assert.Equal(publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
        using var exchange = CreateRenewalClient(writer);
        var approval = await ApproveRegisteredRunbookAsync(reader, reader, exchange, owner, employee, publication, clock,
            () => CloseRegisteredAssignmentAsync(owner, newAssignment));
        return (approval, publication);
    }

    private static async Task<IssuedRemovalDetail> ReadPilotRemovalAsync(Account owner, PilotWebSetup fixture)
    {
        var detail = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, fixture.Space, fixture.Assignment);
        var history = await IssuedRemovalReadAsync<IssuedRemovalList>(owner, fixture.Space);
        Assert.Equal(detail.Summary, Assert.Single(history.Items));
        Assert.Equal(fixture.Assignment, detail.Summary.AssignmentId);
        return detail;
    }

    private static async Task<IssuedRemovalDetail> AssertPilotWaitingAsync(Account owner, PilotWebSetup fixture,
        ApprovedOpening opening, IssuedRemovalDetail pending, string handle, CancellationToken ct)
    {
        Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        var id = opening.Pin.ActivationId;
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));
        Assert.True(await db.Set<MemberInvalidationProgress>().AnyAsync(p => p.ActivationId == id, ct));
        var check = await db.Set<MemberInvalidationObservation>().SingleAsync(o => o.ActivationId == id, ct);
        Assert.Equal("confirmation", check.Reason);
        var detail = await ReadPilotRemovalAsync(owner, fixture);
        Assert.Equal(pending.Summary, detail.Summary);
        Assert.Equal(Assert.Single(pending.Items) with { CheckedAt = check.CheckedAt, Reason = check.Reason },
            Assert.Single(detail.Items));
        return detail;
    }

    private static async Task<MemberInvalidationRunner.Turn> RecoverPilotWebAsync(WebApplication writer,
        ApprovedOpening opening, string handle, Func<Task<bool>> stop, CancellationToken ct)
    {
        var registry = RecoveryRegistry();
        var attempted = new List<(string Handle, MemberServicePin Pin)>();
        ISpaceMcpAggregatorGrain Resolve(string key) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), method.Name);
            attempted.Add((key, Assert.IsType<MemberServicePin>(args![0])));
            return stop();
        });
        await using var scope = writer.Services.CreateAsyncScope();
        var dbs = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        var runner = new MemberInvalidationRunner(new(dbs),
            new(dbs, _ => registry, Resolve, (_, _) => throw new InvalidOperationException()),
            scope.ServiceProvider.GetRequiredService<OrganizationPublications>())
        {
            CompletionEnabled = writer.Configuration.GetValue<bool>("Organizations:MemberCompletionEnabled"),
            RetryDelay = TimeSpan.FromMilliseconds(1),
        };
        for (var index = 0; index < 5; index++)
        {
            var turn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
            Assert.True(turn.Saved);
            Assert.Equal(opening.Pin.ActivationId, turn.ActivationId);
            if (!turn.PassEnded) continue;
            Assert.Equal((handle, opening.Pin), Assert.Single(attempted));
            if (turn.Completed) Assert.Null(await runner.RunOnceAsync(ct));
            return turn;
        }
        throw new InvalidOperationException("The single opening did not finish a recovery pass.");
    }
}
