using System.Text;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceCapacityFirstStreamRetryKeepsOnePermitAndLateFinishCannotReleaseNextRead() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var originalRow = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var org = originalRow.OrganizationId;
            var session = new SessionId(card.Scope.SessionId);
            var connection = new ConnectionId(card.Reads.Key.ConnectionId);
            var streams = card.WriterServices.GetRequiredService<MemberToolStreams>();
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            await RecordCapacityStreamSlotTransitionsAsync(card.Db);

            var watch = new MemberToolWatch(card.Observer, card.Scope);
            MemberToolReading? originalAttempt = null, retryAttempt = null;
            CapacityStreamSlot? originalSlot = null;
            var streamId = Guid.NewGuid();
            var backend = await CreateCapacityStreamBackendAsync(card, card.Scope, connection, watch,
                async (page, ct) =>
                {
                    if (page == 1)
                    {
                        originalAttempt = await (Task<MemberToolReading>)watch.Settled;
                        Assert.Equal(MemberToolStatus.Pending, originalAttempt.Status);
                        var row = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                        Assert.Null(row.StreamId);
                        Assert.Equal(originalAttempt.Revision, row.Revision);
                        originalSlot = await ReadCapacityStreamSlotAsync(card.Db, org);
                        AssertCapacityStreamSlot(originalSlot, card, originalAttempt);
                        Assert.Equal(originalAttempt.Revision, await ReadCapacityStreamRevisionAsync(card.Db, org));
                        Assert.True(await streams.OpenAsync(session, connection, streamId, ct));
                        Assert.Equal(originalSlot, await ReadCapacityStreamSlotAsync(card.Db, org));
                    }
                    else if (page == 2)
                    {
                        retryAttempt = await (Task<MemberToolReading>)watch.Settled;
                        Assert.Equal(MemberToolStatus.Pending, retryAttempt.Status);
                        Assert.NotEqual(originalAttempt!.Revision, retryAttempt.Revision);
                        var row = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
                        Assert.Equal(streamId, row.StreamId);
                        Assert.Equal(retryAttempt.Revision, row.Revision);
                        Assert.Equal(retryAttempt.Revision, await ReadCapacityStreamRevisionAsync(card.Db, org));
                        Assert.Equal(originalSlot, await ReadCapacityStreamSlotAsync(card.Db, org));

                        // Every committed slot transition up to the second page must
                        // still own the original permit, including the revision swap.
                        var transitions = await CapacityStreamTransitionsAsync(card.Db, org);
                        Assert.NotEmpty(transitions);
                        Assert.All(transitions, slot => Assert.Equal(originalSlot, slot));
                    }
                    else
                    {
                        Assert.Equal(3, page);
                        var nextAttempt = await (Task<MemberToolReading>)watch.Settled;
                        var slot = await ReadCapacityStreamSlotAsync(card.Db, org);
                        AssertCapacityStreamSlot(slot, card, nextAttempt);
                        Assert.NotEqual(originalSlot!.AttemptId, slot.AttemptId);

                        // A duplicate finish from the previous call (same worker,
                        // observer and activation) must be scoped to its old permit.
                        await card.Observer.FinishObservationAsync(card.Scope, originalAttempt!);
                        Assert.Equal(slot, await ReadCapacityStreamSlotAsync(card.Db, org));
                        Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.CompleteAsync(card.Scope,
                            retryAttempt!.Revision, ObserveDefinitions(EmployeeListDefinition), default)).Status);
                        Assert.Equal(slot, await ReadCapacityStreamSlotAsync(card.Db, org));
                        Assert.Equal(nextAttempt.Revision,
                            (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Revision);
                    }
                });

            AssertCapacityStreamListing(await backend.ReadToolListingAsync(true, default), "Synthetic page 2");
            var first = await card.Observer.ReadAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Current, first.Status);
            Assert.Equal(retryAttempt!.Revision, first.Revision);
            Assert.Equal("Synthetic page 2", first.Snapshot!.DefinitionOf("get_runbook")!.Value.GetProperty("title").GetString());
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            var finished = await CapacityStreamTransitionsAsync(card.Db, org);
            Assert.True(finished.Length >= 2);
            Assert.All(finished[..^1], slot => Assert.Equal(originalSlot, slot));
            Assert.Null(finished[^1].WorkerId);

            AssertCapacityStreamListing(await backend.ReadToolListingAsync(true, default), "Synthetic page 3");
            var next = await card.Observer.ReadAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Current, next.Status);
            Assert.NotEqual(first.Revision, next.Revision);
            Assert.Equal("Synthetic page 3", next.Snapshot!.DefinitionOf("get_runbook")!.Value.GetProperty("title").GetString());
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            await AssertEmployeeBudgetAsync(card.Db, org);
        }, stream: false, maintenance: true, budget: true, capacity: true);

    [Fact]
    public Task EmployeeMaintenanceCapacityFailedStreamRetryReleasesPermitAndReturnsOriginalDefinitions() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var org = (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).OrganizationId;
            var watch = new MemberToolWatch(card.Observer, card.Scope);
            var connection = new ConnectionId(card.Reads.Key.ConnectionId);
            var stream = Guid.NewGuid();
            CapacityStreamSlot? original = null;
            var checkedRetry = false;
            var backend = await CreateCapacityStreamBackendAsync(card, card.Scope, connection, watch,
                async (page, ct) =>
                {
                    if (page == 1)
                    {
                        var attempt = await (Task<MemberToolReading>)watch.Settled;
                        original = await ReadCapacityStreamSlotAsync(card.Db, org);
                        AssertCapacityStreamSlot(original, card, attempt);
                        Assert.True(await card.WriterServices.GetRequiredService<MemberToolStreams>()
                            .OpenAsync(new SessionId(card.Scope.SessionId), connection, stream, ct));
                    }
                    else if (page == 2)
                    {
                        var retry = await (Task<MemberToolReading>)watch.Settled;
                        Assert.Equal(MemberToolStatus.Pending, retry.Status);
                        Assert.NotEqual(original!.AttemptId, retry.Revision);
                        Assert.Equal(original, await ReadCapacityStreamSlotAsync(card.Db, org));
                        Assert.Equal(retry.Revision, await ReadCapacityStreamRevisionAsync(card.Db, org));
                        checkedRetry = true;
                        throw new InvalidOperationException("Synthetic retry callback failed.");
                    }
                });

            // Optional retry failed, but the required definitions from the
            // first successful listing still have to reach the employee.
            var fallback = await backend.ReadToolListingAsync(true, default);
            AssertCapacityStreamListing(fallback, "Synthetic page 1");
            Assert.True(checkedRetry);
            Assert.Null(fallback.Witness);
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));

            AssertCapacityStreamListing(await backend.ReadToolListingAsync(true, default), "Synthetic page 3");
            Assert.Equal(MemberToolStatus.Current, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            await AssertEmployeeBudgetAsync(card.Db, org);
        }, stream: false, maintenance: true, budget: true, capacity: true);

    [Theory]
    [InlineData("change")]
    [InlineData("close")]
    [InlineData("cancel")]
    [InlineData("exception")]
    public Task EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns(string interruption) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var org = (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).OrganizationId;
            var peerSession = await OpenHttpDispatchSessionAsync(card.Opening);
            var peerObserver = card.ReaderServices.GetRequiredService<MemberToolObserver>();
            var peerScope = new MemberToolScope(card.Scope.Pin, card.Scope.Consumer,
                peerSession.Id.Value, Guid.NewGuid());
            Assert.NotEqual(card.Scope.SessionId, peerScope.SessionId);
            Assert.True(await card.ReaderServices.GetRequiredService<MemberToolStreams>()
                .OpenAsync(peerSession.Id, peerSession.AgentConnectionId, Guid.NewGuid(), default));
            var peerWatch = new MemberToolWatch(peerObserver, peerScope);
            var peer = await CreateCapacityStreamBackendAsync(card, peerScope, peerSession.AgentConnectionId, peerWatch);
            AssertCapacityStreamListing(await peer.ReadToolListingAsync(true, default), "Synthetic page 1");
            Assert.Equal(MemberToolStatus.Current, (await peerObserver.ReadAsync(peerScope, default)).Status);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = new MemberToolWatch(card.Observer, card.Scope);
            var backend = await CreateCapacityStreamBackendAsync(card, card.Scope,
                new ConnectionId(card.Reads.Key.ConnectionId), watch, async (page, ct) =>
                {
                    Assert.Equal(1, page);
                    entered.SetResult();
                    // Intentionally hold the submitted callback even after cancel
                    // or close, so either signal alone cannot prove work stopped.
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    ct.ThrowIfCancellationRequested();
                    if (interruption == "exception")
                        throw new InvalidOperationException("Synthetic listing callback failed.");
                });
            using var cancel = new CancellationTokenSource();
            var pending = backend.ReadToolListingAsync(true, cancel.Token);
            MemberToolReading? initial = null;
            Guid? refusalRevision = null;
            try
            {
                Assert.Same(entered.Task, await Task.WhenAny(entered.Task, pending).WaitAsync(TimeSpan.FromSeconds(10)));
                initial = await (Task<MemberToolReading>)watch.Settled;
                Assert.Equal(MemberToolStatus.Pending, initial.Status);
                var held = await ReadCapacityStreamSlotAsync(card.Db, org);
                AssertCapacityStreamSlot(held, card, initial);
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, org));
                Assert.Equal("pending", (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Status);

                switch (interruption)
                {
                    case "change":
                        await peer.OnInboundBytesAsync(
                            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n"),
                            0, default);
                        await peerWatch.Settled;
                        Assert.Equal("unavailable", (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Status);
                        break;
                    case "close":
                        backend.OnClosed("Synthetic listing closed.");
                        await watch.Settled;
                        Assert.False(backend.IsAlive);
                        Assert.Equal("unavailable", (await ReadToolObservationCompletionAsync(card.Db, card.Scope)).Status);
                        break;
                    case "cancel":
                        cancel.Cancel();
                        break;
                }
                Assert.Equal(held, await ReadCapacityStreamSlotAsync(card.Db, org));
                Assert.False(pending.IsCompleted);

                // Also holds after a same-grant discovery retires the durable
                // pending read. Required definitions still reach the employee.
                var refused = await peer.ReadToolListingAsync(true, default);
                AssertCapacityStreamListing(refused, "Synthetic page 2");
                Assert.Null(refused.Witness);
                Assert.Equal(MemberToolStatus.Unavailable, (await peerObserver.ReadAsync(peerScope, default)).Status);
                Assert.Equal(held, await ReadCapacityStreamSlotAsync(card.Db, org));
                Assert.Equal(1, await ActiveEmployeeObservationsAsync(card.Db, org));
                Assert.False(pending.IsCompleted);
                Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
                var refusalHead = await card.Db.Set<MemberToolReadHead>().AsNoTracking()
                    .SingleAsync(row => row.ActivationId == card.Scope.Pin.ActivationId);
                Assert.NotEqual(initial.Revision, refusalHead.Revision);
                refusalRevision = refusalHead.Revision;
            }
            finally
            {
                release.TrySetResult();
                // Drain even on an assertion failure before the fixture's hosts
                // and database are removed. The outcome is asserted below.
                try { await pending; }
                catch (Exception) when (pending.IsCompleted) { }
            }

            switch (interruption)
            {
                case "change":
                    AssertCapacityStreamListing(await pending, "Synthetic page 1");
                    break;
                case "cancel":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                    break;
                default:
                    await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
                    break;
            }
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            Assert.Equal(MemberToolStatus.Unavailable, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable, (await peerObserver.ReadAsync(peerScope, default)).Status);
            Assert.Equal(refusalRevision, (await card.Db.Set<MemberToolReadHead>().AsNoTracking()
                .SingleAsync(row => row.ActivationId == card.Scope.Pin.ActivationId)).Revision);

            AssertCapacityStreamListing(await peer.ReadToolListingAsync(true, default), "Synthetic page 3");
            var recovered = await peerObserver.ReadAsync(peerScope, default);
            Assert.Equal(MemberToolStatus.Current, recovered.Status);
            Assert.NotEqual(initial!.Revision, recovered.Revision);
            Assert.Equal("Synthetic page 3",
                recovered.Snapshot!.DefinitionOf("get_runbook")!.Value.GetProperty("title").GetString());
            Assert.Equal(0, await ActiveEmployeeObservationsAsync(card.Db, org));
            await AssertEmployeeBudgetAsync(card.Db, org);
        }, maintenance: true, budget: true, capacity: true);

    private static async Task<SpaceBackendSession> CreateCapacityStreamBackendAsync(EmployeeListCard card,
        MemberToolScope scope, ConnectionId connection, MemberToolWatch watch,
        Func<int, CancellationToken, Task>? beforeReply = null)
    {
        var store = new EfMetadataRepository(card.Opening.ReceiverDatabases, card.Opening.Authority);
        var target = HttpDispatchTarget.Capture(card.Opening.Target.Server);
        var listingCount = 0;
        var backend = await MemberToolDefinitionTests.CreateBackendAsync(request =>
            MemberToolDefinitionTests.ResultEnvelope(request,
                $$$"""{"tools":[{"name":"get_runbook","title":"Synthetic page {{{listingCount}}}","inputSchema":{"type":"object"}}]}"""),
            watch, scope.Pin.ServerId, scope.SessionId, async (_, _, ct) =>
            {
                var permission = await store.CheckHttpDispatchAsync(new SessionId(scope.SessionId), connection, target, ct);
                return permission?.Invoke() == true;
            });
        var forward = ToolObservationForward(backend);
        ToolObservationForward(backend) = async (sender, frame, ct) =>
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            Assert.Equal("tools/list", request.Method);
            var page = Interlocked.Increment(ref listingCount);
            if (beforeReply is not null) await beforeReply(page, ct);
            return await forward(sender, frame, ct);
        };
        return backend;
    }

    private static void AssertCapacityStreamListing(MemberToolListing listing, string title)
    {
        var tool = Assert.Single(listing.Tools);
        Assert.Equal("get_runbook", tool.OriginalName);
        Assert.Equal(title, tool.Title);
        var definition = Assert.Single(Assert.IsType<MemberToolDefinitions>(listing.Definitions).Definitions);
        Assert.Equal("get_runbook", definition.Name);
        Assert.Equal(title, definition.Definition.GetProperty("title").GetString());
    }

    private sealed record CapacityStreamSlot(Guid? WorkerId, Guid? ActivationId, Guid? AttemptId);

    private static void AssertCapacityStreamSlot(CapacityStreamSlot slot, EmployeeListCard card, MemberToolReading attempt)
    {
        Assert.NotNull(slot.WorkerId);
        Assert.Equal(card.MaintenanceGate.ObservationWorkerId, slot.WorkerId);
        Assert.Equal(card.Scope.Pin.ActivationId, slot.ActivationId);
        Assert.Equal(attempt.Revision, slot.AttemptId);
    }

    private static Task<CapacityStreamSlot> ReadCapacityStreamSlotAsync(KoratDbContext db, Guid org) =>
        db.Database.SqlQuery<CapacityStreamSlot>($"""
            SELECT "WorkerId", "ActivationId", "AttemptId"
            FROM public."SyntheticEmployeeObservationSlots" WHERE "OrganizationId" = {org}
            """).SingleAsync();

    private static Task<Guid> ReadCapacityStreamRevisionAsync(KoratDbContext db, Guid org) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "Revision" AS "Value"
            FROM public."SyntheticEmployeeObservationSlots" WHERE "OrganizationId" = {org}
            """).SingleAsync();

    // Test-only audit of each committed slot mutation. Sampling the slot at
    // both page callbacks alone cannot detect an intervening release/reacquire.
    private static Task RecordCapacityStreamSlotTransitionsAsync(KoratDbContext db) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE public."CapacityStreamTransitions" (
                "Sequence" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                "OrganizationId" uuid NOT NULL,
                "WorkerId" uuid,
                "ActivationId" uuid,
                "AttemptId" uuid);
            CREATE FUNCTION public.record_capacity_stream_transition() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO public."CapacityStreamTransitions" ("OrganizationId", "WorkerId", "ActivationId", "AttemptId")
                VALUES (NEW."OrganizationId", NEW."WorkerId", NEW."ActivationId", NEW."AttemptId");
                RETURN NEW;
            END
            $$;
            CREATE TRIGGER record_capacity_stream_transition AFTER UPDATE ON public."SyntheticEmployeeObservationSlots"
                FOR EACH ROW EXECUTE FUNCTION public.record_capacity_stream_transition()
            """);

    private static Task<CapacityStreamSlot[]> CapacityStreamTransitionsAsync(KoratDbContext db, Guid org) =>
        db.Database.SqlQuery<CapacityStreamSlot>($"""
            SELECT "WorkerId", "ActivationId", "AttemptId"
            FROM public."CapacityStreamTransitions" WHERE "OrganizationId" = {org} ORDER BY "Sequence"
            """).ToArrayAsync();
}
