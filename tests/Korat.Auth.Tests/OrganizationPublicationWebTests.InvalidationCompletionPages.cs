using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task InvalidationCompletionPagesCannotReuseFirstParentsDrainForANeighbor() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var first = new string('1', 32);
            var second = new string('2', 32);
            var drained = await ReserveReceiverAsync(opening, first, ct);
            var waiting = await ReserveReceiverAsync(opening, second, ct);
            Assert.True(await drained.StartAsync(ct));
            Assert.True(await waiting.StartAsync(ct));
            for (var i = 1; i <= 65; i++)
                Assert.True(await opening.BackendAsync(first, new(i.ToString("x32")), ct));
            await opening.Withdraw();
            await drained.ConfirmAsync(ct);
            var page = await SealOpeningEvidenceAsync(opening, ct: ct);
            var tail = await SealOpeningEvidenceAsync(opening, checkpoint: Assert.IsType<string>(page.Checkpoint), ct: ct);
            Assert.Equal(new[] { first, second }, tail.Items.Select(i => i.Handle));
            Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Drained, tail.Items[0].Receiver);
            Assert.Equal(MemberOpeningRecovery.ReceiverHistory.Started, tail.Items[1].Receiver);
            var service = RecoveryPublications(opening.Databases, opening.Clock);
            var claim = Assert.IsType<MemberInvalidationProgress>(
                await new MemberInvalidationQueue(opening.Databases).ClaimAsync(TimeSpan.FromMinutes(1), ct));
            Assert.False(await service.TryCompleteMemberInvalidationAsync(claim, ct));
            await waiting.ConfirmAsync(ct);
            Assert.True(await service.TryCompleteMemberInvalidationAsync(claim, ct));
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task InvalidationCompletionPagesRechecksEveryChildWhenTheParentSpansPages(
        bool confirmBetweenPages, bool pendingOnLastPage) =>
        WithApprovedOpeningAsync(async opening =>
        {
            const int pageSize = 64;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            var ids = Enumerable.Range(1, pageSize + 1).Select(i => i.ToString("x32")).ToArray();
            foreach (var id in ids.Reverse())
                Assert.True(await opening.BackendAsync(handle, new(id), ct));

            // Only one child started work. Closing its session seals admission but
            // leaves its HTTP execution pending until the matching confirmation arrives.
            var session = ReceiverRequest(opening, handle, new(pendingOnLastPage ? ids[^1] : ids[0]));
            session.Status = SessionStatus.Active;
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority, new MemberHttpCoverage(true));
            Assert.Equal(SessionAdmissionKind.Member, await store.CreateSessionAsync(session, ct));
            var reservation = await store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId,
                HttpDispatchTarget.Capture(opening.Target.Server), Guid.NewGuid(), ct);
            var binding = Assert.IsType<MemberHttpExecutionBinding>(reservation?.Binding);
            await opening.Withdraw();
            await receiver.ConfirmAsync(ct);
            Assert.Equal(SessionStatus.Closed,
                (await store.EndSessionAsync(session.Id, session, SessionCloseReason.Revoked, ct))?.Status);

            var registry = RecoveryRegistry();
            var aggregator = InvalidationFake<ISpaceMcpAggregatorGrain>((method, _) =>
                method.Name == nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync)
                    ? Task.FromResult(true) : throw new NotSupportedException(method.Name));
            MemberInvalidationRunner NewRunner() => new(new(opening.Databases),
                new(opening.Databases, _ => registry, _ => aggregator,
                    (_, _) => throw new InvalidOperationException("The only admitted backend already closed.")),
                RecoveryPublications(opening.Databases, opening.Clock))
            {
                PageSize = pageSize,
                PageTimeout = TimeSpan.FromMinutes(1),
                ClaimLifetime = TimeSpan.FromMinutes(2),
                RetryDelay = TimeSpan.FromHours(1),
                CompletionEnabled = true
            };
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            var activation = db.Set<MemberActivation>().Where(x => x.Id == opening.Pin.ActivationId);
            var receipts = db.Set<MemberSessionReceipt>().Where(x => x.Sealed);
            async Task ConfirmAsync()
            {
                Assert.False(await store.ConfirmHttpExecutionAsync(binding with { ExecutionId = Guid.NewGuid() }, ct));
                Assert.True(await store.ConfirmHttpExecutionAsync(binding, ct));
            }

            async Task RunPassAsync(bool pendingAtStart, bool confirmAfterFirstPage, bool expectCommit)
            {
                var pageEnds = new List<int>();
                MemberInvalidationRunner.Turn turn;
                do
                {
                    // Drop all runner state between pages. Only durable evidence can survive.
                    turn = Assert.IsType<MemberInvalidationRunner.Turn>(await NewRunner().RunOnceAsync(ct));
                    Assert.Equal(opening.Pin.ActivationId, turn.ActivationId);
                    if (!turn.PassEnded) Assert.False(turn.Completed);
                    if (turn.Page.AggregatorAttempts == 0) continue;
                    pageEnds.Add(turn.Page.Inspected);
                    Assert.Equal(1, turn.Page.ClosedRegistrations);
                    Assert.Equal(1, turn.Page.DrainedReceivers);
                    Assert.Equal(1, turn.Page.HandlesWithoutResponses);
                    Assert.Equal(1, turn.Page.HandlesWithoutTransfers);
                    if (pageEnds.Count == 1)
                    {
                        Assert.False(turn.PassEnded);
                        Assert.True(turn.Saved);
                        var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
                        Assert.Equal(handle + ids[pageSize - 1], progress.BackendAfter);
                        Assert.Equal(pendingAtStart && !pendingOnLastPage ? 1 : 0, turn.Page.PendingHttpStops);
                        Assert.Null(await activation.Select(x => x.InvalidationCompletedAt).SingleAsync(ct));
                        if (confirmAfterFirstPage) await ConfirmAsync();
                    }
                    else
                    {
                        Assert.Equal(pendingAtStart && pendingOnLastPage ? 1 : 0, turn.Page.PendingHttpStops);
                        Assert.True(turn.PassEnded);
                    }
                }
                while (!turn.PassEnded);
                Assert.Equal(new[] { pageSize, 1 }, pageEnds);
                Assert.Equal(ids, await receipts.OrderBy(x => x.SessionId).Select(x => x.SessionId).ToArrayAsync(ct));
                Assert.Equal(expectCommit, turn.Completed);
                Assert.Equal(expectCommit, (await activation.Select(x => x.InvalidationCompletedAt).SingleAsync(ct)).HasValue);
            }

            await RunPassAsync(true, confirmBetweenPages, confirmBetweenPages);
            if (!confirmBetweenPages)
            {
                await ConfirmAsync();
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                await RunPassAsync(false, false, true);
            }
            Assert.Null(await NewRunner().RunOnceAsync(ct));
        });
}
