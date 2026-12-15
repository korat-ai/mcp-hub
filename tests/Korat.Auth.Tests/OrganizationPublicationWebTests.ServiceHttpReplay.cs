using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using HttpStop = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.HttpStop;
using OpeningAdmission = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.Admission;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpReplayRequiresBothOriginalWorkersAndRetainsTheQueue() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var owner = await OpenOwnerHttpStopSessionAsync(opening);
            var releaseRead = NewStopSignal();
            var releasePost = NewStopSignal();
            var postEntered = NewStopSignal();
            var postCancelled = NewStopSignal();
            using var read = new IdleNotificationStream(releaseRead.Task);
            using var readTransport = new NotificationsHttpTransport(_ => read);
            using var postTransport = new NotificationsHttpTransport(beforePostResponse: async (id, ct) =>
            {
                if (id != 20) return;
                using var registration = ct.Register(() => postCancelled.TrySetResult());
                postEntered.TrySetResult();
                await releasePost.Task;
            });

            async Task ReplayAsync(HttpStop expected)
            {
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                var transports = new RestartTransports(pageSize: 1);
                var observations = new List<(int Pending, int Confirmed, int NoWork, int Unknown)>();
                await RunRestartPassAsync(opening, transports, turn =>
                {
                    if (turn.Page.SealedReceipts > 0)
                    {
                        Assert.Equal((0, 0), (turn.Page.PendingPublisherStops, turn.Page.ConfirmedPublisherStops));
                        observations.Add((turn.Page.PendingHttpStops, turn.Page.ConfirmedHttpStops,
                            turn.Page.HttpWithoutRegisteredWork, turn.Page.Unknown));
                    }
                    return Task.CompletedTask;
                });
                Assert.Equal(expected == HttpStop.Pending ? (1, 0, 0, 1) : (0, 1, 0, 1), Assert.Single(observations));
                Assert.Equal(opening.Pin, Assert.Single(transports.AggregatorCalls).Pin);
                Assert.Empty(transports.BackendCalls);
                await AssertHttpReplayEvidenceAsync(opening, session.Id, OpeningAdmission.RequiresTransport, expected);
                await AssertRestartStillPendingAsync(opening);
            }

            var clock = new IdleNotificationClock(opening.Clock.Now);
            var timeout = TimeSpan.FromMinutes(2);
            await WithNotificationProxyAsync(opening, opening.Authority, readTransport, clock, async reader =>
            {
                await WithNotificationProxyAsync(opening, opening.Authority, postTransport, clock, async poster =>
                {
                    var ct = poster.Token;
                    try
                    {
                        await ReadHttpStopRunbookAsync(poster, owner, 1);
                        await InitializeHttpStopSessionAsync(reader, session, 10);
                        await read.WaitForReadAsync(ct);
                        poster.ReadRunbook(session, 20);
                        await postEntered.Task.WaitAsync(ct);
                        var first = reader.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                        var second = poster.Proxy.ObserveExecution(session.Id, session.AgentConnectionId);
                        Assert.NotNull(first);
                        Assert.NotNull(second);
                        Assert.NotEqual(first.ExecutionId, second.ExecutionId);

                        await opening.Withdraw();
                        await Receiver(opening, session.Id).CloseAsync(SessionCloseReason.Revoked).WaitAsync(ct);
                        // The old activation retires while the new one closes just this session.
                        await reader.Proxy.OnDeactivateAsync(default, ct).WaitAsync(ct);
                        await poster.Proxy.CloseConsumerSessionAsync(session.Id).WaitAsync(ct);
                        await read.Cancelled.Task.WaitAsync(ct);
                        await postCancelled.Task.WaitAsync(ct);
                        Assert.False(first.Stopped.IsCompleted);
                        Assert.False(second.Stopped.IsCompleted);
                        await AssertHttpReplayRowsAsync(opening, session.Id, expectedConfirmed: 0);
                        await ReplayAsync(HttpStop.Pending);

                        releasePost.TrySetResult();
                        await second.Stopped.WaitAsync(ct);
                        await AssertHttpReplayRowsAsync(opening, session.Id, expectedConfirmed: 1, second.ExecutionId);
                        Assert.False(first.Stopped.IsCompleted);
                        await ReadHttpStopRunbookAsync(poster, owner, 2);
                        await ReplayAsync(HttpStop.Pending);

                        releaseRead.TrySetResult();
                        await first.Stopped.WaitAsync(ct);
                        await AssertHttpReplayRowsAsync(opening, session.Id, expectedConfirmed: 2);
                        await ReplayAsync(HttpStop.Confirmed);
                        await ReplayAsync(HttpStop.Confirmed);
                        await ReadHttpStopRunbookAsync(poster, owner, 3);
                    }
                    finally
                    {
                        releaseRead.TrySetResult();
                        releasePost.TrySetResult();
                    }
                }, scenarioTimeout: timeout);
            }, scenarioTimeout: timeout);
        });

    [Fact]
    public Task ServiceHttpReplayKeepsInconsistentAndLegacyHistoryPending() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var noWork = await OpenCoveredHttpSessionAsync(opening);
            var disputed = await OpenCoveredHttpSessionAsync(opening);
            var missing = await OpenCoveredHttpSessionAsync(opening);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            async Task<MemberHttpExecutionBinding> ReserveAsync(RelaySession current)
            {
                var reservation = await authority.ReserveHttpExecutionAsync(current.Id, current.AgentConnectionId,
                    target, Guid.NewGuid());
                return Assert.IsType<MemberHttpExecutionBinding>(reservation?.Binding);
            }
            var first = await ReserveAsync(session);
            var second = await ReserveAsync(session);
            var third = await ReserveAsync(disputed);

            // Model inconsistent historical writers before the seal. Keep all database
            // guards enabled. Even a confirmed and complete-looking set can disagree.
            await using var db = await opening.Databases.CreateDbContextAsync();
            var source = await db.Set<MemberHttpExecution>().SingleAsync(e => e.SessionId == disputed.Id.Value);
            var copy = db.Entry(source).CurrentValues.Clone();
            var other = Guid.NewGuid();
            copy[nameof(MemberHttpExecution.ExecutionId)] = other;
            copy[nameof(MemberHttpExecution.OrganizationId)] = Guid.NewGuid();
            db.Add((MemberHttpExecution)copy.ToObject());
            await db.SaveChangesAsync();
            Assert.Equal(2, await db.Set<MemberSessionReceipt>()
                .Where(r => r.SessionId == disputed.Id.Value || r.SessionId == missing.Id.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.HttpExecutionCount, r => r.HttpExecutionCount + 1)));
            Assert.Equal(1, await db.Set<MemberHttpExecution>().Where(e => e.ExecutionId == other)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ConfirmedAt, e => e.ReservedAt)));

            await opening.Withdraw();
            foreach (var current in new[] { session, noWork, disputed, missing })
                await Receiver(opening, current.Id).CloseAsync(SessionCloseReason.Revoked);
            Assert.True(await authority.ConfirmHttpExecutionAsync(first));
            Assert.True(await authority.ConfirmHttpExecutionAsync(second));
            Assert.True(await authority.ConfirmHttpExecutionAsync(third));
            await AssertHttpReplayEvidenceAsync(opening, session.Id, OpeningAdmission.RequiresTransport, HttpStop.Confirmed);
            await AssertHttpReplayEvidenceAsync(opening, noWork.Id, OpeningAdmission.RequiresTransport, HttpStop.NoRegisteredWork);
            await AssertHttpReplayEvidenceAsync(opening, disputed.Id, OpeningAdmission.RequiresTransport, HttpStop.Pending);
            await AssertHttpReplayEvidenceAsync(opening, missing.Id, OpeningAdmission.RequiresTransport, HttpStop.Pending);

            // A rollback invalidates coverage even if all known rows are confirmed.
            Assert.Equal(1, await db.Set<MemberSessionReceipt>().Where(r => r.SessionId == session.Id.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.HttpExecutionCount, (int?)null)));
            await AssertHttpReplayEvidenceAsync(opening, session.Id, OpeningAdmission.RequiresTransport, HttpStop.Pending);

            // Neither an admission marker alone nor history alone can establish a blocked open.
            foreach (var current in new[] { session, noWork })
            {
                Assert.Equal(1, await db.Sessions.Where(s => s.Id == current.Id.Value).ExecuteDeleteAsync());
                await AssertHttpReplayEvidenceAsync(opening, current.Id, OpeningAdmission.Unknown, HttpStop.Pending);
            }
            await AssertRestartStillPendingAsync(opening);
        });

    private static async Task AssertHttpReplayRowsAsync(ApprovedOpening opening, SessionId sessionId,
        int expectedConfirmed, Guid? confirmedExecution = null)
    {
        await using var db = await opening.Databases.CreateDbContextAsync();
        var receipt = await db.Set<MemberSessionReceipt>().SingleAsync(r => r.SessionId == sessionId.Value);
        Assert.Equal(2, receipt.HttpExecutionCount);
        Assert.True(receipt.Sealed);
        var rows = await db.Set<MemberHttpExecution>().Where(e => e.SessionId == sessionId.Value).ToArrayAsync();
        Assert.Equal(2, rows.Length);
        var confirmed = rows.Where(e => e.ConfirmedAt != null).ToArray();
        Assert.Equal(expectedConfirmed, confirmed.Length);
        if (confirmedExecution is { } execution) Assert.Equal(execution, Assert.Single(confirmed).ExecutionId);
    }

    private static async Task AssertHttpReplayEvidenceAsync(ApprovedOpening opening, SessionId sessionId,
        OpeningAdmission expectedAdmission, HttpStop expectedStop)
    {
        var page = await SealOpeningEvidenceAsync(opening);
        var item = Assert.Single(page.Items, i => i.Backend?.SessionId == sessionId.Value);
        Assert.Equal(expectedAdmission, item.Evidence);
        Assert.Equal(expectedStop, item.LocalHttpStop);
        Assert.Null(item.LocalStop);
        Assert.True(item.PendingChild);
    }
}
