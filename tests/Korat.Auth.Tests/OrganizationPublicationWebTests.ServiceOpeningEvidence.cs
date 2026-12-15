using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpeningAdmission = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.Admission;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceOpeningEvidenceDistinguishesSealedIdsOnAPageAfterLosingTheCheckpoint() =>
        WithApprovedOpeningAsync(async opening =>
        {
            const int limit = 64;
            var handle = new string('A', 32);
            var childless = new string('B', 32);
            var ids = Enumerable.Range(1, limit + 1).Select(i => new SessionId(i.ToString("x32"))).ToArray();
            var (unopened, closed, active) = (ids[0], ids[1], ids[2]);
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.HandleAsync(childless));
            foreach (var id in ids.Reverse()) Assert.True(await opening.BackendAsync(handle, id));
            // Seed one unfinished response on the handle that spans two pages.
            // Its sibling with no backend has a covered history of zero.
            await using (var db = await opening.Databases.CreateDbContextAsync())
            {
                var parent = await db.Set<MemberHandleIntent>().SingleAsync(h => h.Handle == handle);
                Assert.Equal(1, await InsertResponseAttemptAsync(db, parent, Guid.NewGuid()));
            }

            var closingReceiver = Receiver(opening, closed);
            Assert.Equal(closed, (await ReceiveAsync(closingReceiver, ReceiverRequest(opening, handle, closed))).Id);
            Assert.Equal(active, (await ReceiveAsync(Receiver(opening, active), ReceiverRequest(opening, handle, active))).Id);
            await opening.Withdraw();
            await closingReceiver.CloseAsync(SessionCloseReason.Revoked);
            var (closedRow, closedReceipt) = await ReadAdmissionReceiverAsync(opening, closed);
            AssertAdmissionReceiverClosed(closedRow, closedReceipt);
            Assert.Null((await ReadAdmissionReceiverAsync(opening, unopened)).Receipt);

            var first = await SealOpeningEvidenceAsync(opening, limit);
            AssertOpeningEvidence(first);
            Assert.Equal(handle + ids[limit - 1].Value, first.Checkpoint);
            Assert.Null((await ReadOpeningEvidenceProgressAsync(opening)).BackendAfter);
            var (missingRow, blockedReceipt) = await ReadAdmissionReceiverAsync(opening, unopened);
            Assert.Null(missingRow);
            Assert.True(Assert.IsType<MemberSessionReceipt>(blockedReceipt).Sealed);
            Assert.Null((await ReadAdmissionReceiverAsync(opening, ids[^1])).Receipt);

            // Losing the returned position leaves the receipt committed. A replacement
            // scanner starts from durable state and reaches the same verdicts by ID.
            var replay = await SealOpeningEvidenceAsync(opening, limit);
            AssertOpeningEvidence(replay);
            Assert.Equal(first.Checkpoint, replay.Checkpoint);
            var tail = await SealOpeningEvidenceAsync(opening, limit, replay.Checkpoint!);
            Assert.Null(tail.Next);
            Assert.Equal(new[] { MemberOpeningRecovery.ResponseHistory.Pending, MemberOpeningRecovery.ResponseHistory.NoWrites },
                tail.Items.Select(item => item.ResponseWrites));
            Assert.Collection(tail.Items,
                item => Assert.Equal((handle, ids[^1].Value, OpeningAdmission.Blocked),
                    (item.Handle, item.Backend?.SessionId, item.Evidence)),
                item => Assert.Equal((childless, (string?)null, OpeningAdmission.Unknown),
                    (item.Handle, item.Backend?.SessionId, item.Evidence)));

            await AssertReceiverRejectedAsync(opening, Receiver(opening, unopened), ReceiverRequest(opening, handle, unopened));
            var (activeRow, activeReceipt) = await ReadAdmissionReceiverAsync(opening, active);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(activeRow).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(activeReceipt).Sealed);

            var replacement = new RestartTransports(closeHandle: id => Task.FromResult(id != childless));
            var pendingOpenings = new List<int>();
            var responses = new List<(int Pending, int Empty)>();
            await RunRestartPassAsync(opening, replacement, turn =>
            {
                if (turn.Page.AggregatorAttempts > 0)
                {
                    pendingOpenings.Add(turn.Page.Unknown);
                    responses.Add((turn.Page.PendingResponses, turn.Page.HandlesWithoutResponses));
                }
                return Task.CompletedTask;
            });
            Assert.Equal(new[] { 2, 1 }, pendingOpenings);
            Assert.Equal(new[] { (1, 0), (1, 1) }, responses);
            Assert.Equal(active, Assert.Single(replacement.BackendCalls));
            Assert.Equal(new[] { handle, childless }, replacement.AggregatorCalls.Select(call => call.Handle).Distinct().Order());
            Assert.All(replacement.AggregatorCalls, call =>
                Assert.Equal(("TerminateMemberAsync", opening.Pin), (call.Method, call.Pin)));
            await AssertRestartStillPendingAsync(opening);

            void AssertOpeningEvidence(MemberOpeningRecovery.Page page)
            {
                Assert.Equal(0, page.Skipped);
                Assert.Equal(limit, page.Items.Count);
                Assert.All(page.Items, item => Assert.Equal(MemberOpeningRecovery.ResponseHistory.Pending, item.ResponseWrites));
                var evidence = page.Items.ToDictionary(item => Assert.IsType<MemberBackendIntent>(item.Backend).SessionId,
                    item => item.Evidence);
                foreach (var id in ids.Take(limit))
                    Assert.Equal(id == closed || id == active ? OpeningAdmission.RequiresTransport : OpeningAdmission.Blocked,
                        evidence[id.Value]);
                Assert.All(page.Items, item => Assert.Equal((handle, opening.Pin), (item.Handle, item.Pin)));
            }
        });

    [Fact]
    public Task ServiceOpeningEvidenceDoesNotTrustMissingOrConflictingHistory() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var conflict = SessionId.New();
            var sealedConflict = SessionId.New();
            var missingReceipt = SessionId.New();
            var missingSession = SessionId.New();
            var corruptHandle = MintIntentHandle();
            var invalidStampSession = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            foreach (var id in new[] { conflict, sealedConflict, missingReceipt, missingSession })
                Assert.True(await opening.BackendAsync(handle, id));
            Assert.Equal(conflict, (await ReceiveAsync(Receiver(opening, conflict), ReceiverRequest(opening, handle, conflict))).Id);
            var closingReceiver = Receiver(opening, sealedConflict);
            Assert.Equal(sealedConflict,
                (await ReceiveAsync(closingReceiver, ReceiverRequest(opening, handle, sealedConflict))).Id);
            await closingReceiver.CloseAsync(SessionCloseReason.Revoked);

            var wrongAddress = ReceiverRequest(opening, MintIntentHandle(), conflict).AgentConnectionId.Value;
            await using (var db = await opening.Databases.CreateDbContextAsync())
            {
                // A reserved ID can have shape-valid but contradictory historical rows.
                var conflicted = await db.Sessions.SingleAsync(row => row.Id == conflict.Value);
                conflicted.AgentConnectionId = wrongAddress;
                var sealedRow = await db.Sessions.SingleAsync(row => row.Id == sealedConflict.Value);
                sealedRow.PublisherNodeId = NodeId.New().Value;
                db.Sessions.Add(HistoricalEvidenceSession(opening, handle, missingReceipt));
                db.Add(new MemberSessionReceipt { SessionId = missingSession.Value });

                // Simulate an admitted pair whose stored opening stamp cannot be reconstructed.
                var parent = await db.Set<MemberHandleIntent>().SingleAsync();
                var backend = await db.Set<MemberBackendIntent>().SingleAsync(row => row.SessionId == conflict.Value);
                var wrongStamp = (parent.Stamp[0] == 'A' ? "B" : "A") + parent.Stamp[1..];
                db.Add(new MemberHandleIntent
                {
                    Handle = corruptHandle, ActivationId = parent.ActivationId, GrantId = parent.GrantId,
                    Stamp = wrongStamp, ActivationVersion = parent.ActivationVersion,
                    ConsumerId = parent.ConsumerId, CreatedAt = parent.CreatedAt
                });
                db.Add(new MemberBackendIntent
                {
                    Handle = corruptHandle, SessionId = invalidStampSession.Value, ExecutionBinding = backend.ExecutionBinding,
                    Transport = backend.Transport, DefinitionDigest = backend.DefinitionDigest,
                    PublisherNodeId = backend.PublisherNodeId, CreatedAt = backend.CreatedAt
                });
                db.Sessions.Add(HistoricalEvidenceSession(opening, corruptHandle, invalidStampSession));
                db.Add(new MemberSessionReceipt { SessionId = invalidStampSession.Value });
                await db.SaveChangesAsync();
            }

            await opening.Withdraw();
            var page = await SealOpeningEvidenceAsync(opening);
            var evidence = page.Items.ToDictionary(item => Assert.IsType<MemberBackendIntent>(item.Backend).SessionId,
                item => item.Evidence);
            Assert.Equal(new[] { conflict.Value, sealedConflict.Value, missingReceipt.Value, missingSession.Value }.Order(),
                evidence.Keys.Order());
            Assert.All(evidence.Values, verdict => Assert.Equal(OpeningAdmission.Unknown, verdict));
            Assert.Equal(1, page.Skipped);

            var worker = new RestartTransports();
            var pending = new List<int>();
            await RunRestartPassAsync(opening, worker, turn =>
            {
                if (turn.Page.Backend) pending.Add(turn.Page.Unknown);
                return Task.CompletedTask;
            });
            Assert.Equal(new[] { 4, 5 }, pending);
            Assert.Empty(worker.BackendCalls);
            Assert.Contains(worker.AggregatorCalls, call => call.Handle == handle && call.Pin == opening.Pin);
            Assert.DoesNotContain(worker.AggregatorCalls, call => call.Handle == corruptHandle);
            var (conflictingRow, conflictingReceipt) = await ReadAdmissionReceiverAsync(opening, conflict);
            Assert.Equal((SessionStatus.Active, wrongAddress),
                (Assert.IsType<SessionRecord>(conflictingRow).Status, conflictingRow!.AgentConnectionId));
            Assert.False(Assert.IsType<MemberSessionReceipt>(conflictingReceipt).Sealed);
            var (closed, sealedReceipt) = await ReadAdmissionReceiverAsync(opening, sealedConflict);
            AssertAdmissionReceiverClosed(closed, sealedReceipt);
            Assert.Null((await ReadAdmissionReceiverAsync(opening, missingReceipt)).Receipt);
            var (absent, unsealed) = await ReadAdmissionReceiverAsync(opening, missingSession);
            Assert.Null(absent);
            Assert.False(Assert.IsType<MemberSessionReceipt>(unsealed).Sealed);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ServiceOpeningEvidenceClosesVerifiedParentEvenWhenItsOnlyChildConflicts() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = new string('A', 32);
            var neighbor = new string('B', 32);
            var conflict = SessionId.New();
            var valid = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.HandleAsync(neighbor));
            Assert.True(await opening.BackendAsync(neighbor, valid));
            await using (var db = await opening.Databases.CreateDbContextAsync())
            {
                var template = await db.Set<MemberBackendIntent>().SingleAsync();
                db.Add(new MemberBackendIntent
                {
                    Handle = handle, SessionId = conflict.Value,
                    ExecutionBinding = Guid.NewGuid(), DefinitionDigest = template.DefinitionDigest,
                    Transport = template.Transport, PublisherNodeId = template.PublisherNodeId,
                    CreatedAt = template.CreatedAt
                });
                await db.SaveChangesAsync();
            }

            await opening.Withdraw();
            var progress = await ReadOpeningEvidenceProgressAsync(opening);
            var recovery = new MemberOpeningRecovery(opening.Databases);
            Assert.Null(await recovery.ReadAsync(progress.OrganizationId, opening.Pin.ActivationId, opening.Pin.GrantId));

            // The partial checkpoint must advance past the disputed ID, even
            // though the worker may only contact the independently verified parent.
            var page = await SealOpeningEvidenceAsync(opening, limit: 1);
            var parent = Assert.Single(page.Items);
            Assert.Equal((handle, opening.Pin), (parent.Handle, parent.Pin));
            Assert.Null(parent.Backend);
            Assert.Equal(OpeningAdmission.Unknown, parent.Evidence);
            Assert.Equal(handle + conflict.Value, parent.Checkpoint);
            Assert.Equal(parent.Checkpoint, page.Checkpoint);

            var worker = new RestartTransports(pageSize: 1);
            var pages = new List<(int Inspected, int Unknown, int Sealed)>();
            await RunRestartPassAsync(opening, worker, turn =>
            {
                if (turn.Page.AggregatorAttempts > 0)
                    pages.Add((turn.Page.Inspected, turn.Page.Unknown, turn.Page.SealedReceipts));
                return Task.CompletedTask;
            });
            Assert.Equal(new[] { (1, 1, 0), (1, 0, 1) }, pages);
            await RetryRestartPassAsync(opening, worker);
            Assert.Equal(new[] { handle, neighbor, handle, neighbor }, worker.AggregatorCalls.Select(c => c.Handle));
            Assert.All(worker.AggregatorCalls, call =>
                Assert.Equal(("TerminateMemberAsync", opening.Pin), (call.Method, call.Pin)));
            Assert.Empty(worker.BackendCalls);
            Assert.Null((await ReadAdmissionReceiverAsync(opening, conflict)).Receipt);
            Assert.True(Assert.IsType<MemberSessionReceipt>(
                (await ReadAdmissionReceiverAsync(opening, valid)).Receipt).Sealed);
            await AssertRestartStillPendingAsync(opening);
        });

    [Fact]
    public Task ServiceOpeningEvidenceKeepsConflictingLegacySessionsPendingAcrossPages() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var matching = InvalidationSession("legacy-02", opening.Pin, opening.Consumer.Value);
            var wrongConsumer = InvalidationSession("legacy-01", opening.Pin, ConsumerId.New().Value);
            var wrongSpace = InvalidationSession("legacy-03", opening.Pin, opening.Consumer.Value);
            wrongSpace.SpaceId = SpaceId.New().Value;
            var wrongServer = InvalidationSession("legacy-04", opening.Pin, opening.Consumer.Value);
            wrongServer.McpServerId = McpServerId.New().Value;
            await using (var db = await opening.Databases.CreateDbContextAsync())
            {
                db.Sessions.AddRange(wrongServer, wrongSpace, matching, wrongConsumer);
                await db.SaveChangesAsync();
            }
            await opening.Withdraw();

            var worker = new RestartTransports(pageSize: 2);
            var pages = new List<(int Inspected, int Unknown)>();
            await RunRestartPassAsync(opening, worker, turn =>
            {
                if (turn.Page.Backend) pages.Add((turn.Page.Inspected, turn.Page.Unknown));
                return Task.CompletedTask;
            });
            Assert.Equal(new[] { (2, 1), (2, 2) }, pages);
            Assert.Equal(new SessionId(matching.Id), Assert.Single(worker.BackendCalls));
            Assert.Empty(worker.AggregatorCalls);
            await AssertRestartStillPendingAsync(opening);
        });

    private static SessionRecord HistoricalEvidenceSession(ApprovedOpening opening, string handle, SessionId id)
    {
        var request = ReceiverRequest(opening, handle, id);
        var row = InvalidationSession(id.Value, opening.Pin, opening.Consumer.Value);
        row.ClientNodeId = request.ClientNodeId.Value;
        row.PublisherNodeId = request.PublisherNodeId.Value;
        row.HomeGatewayId = request.HomeGatewayId.Value;
        row.AgentConnectionId = request.AgentConnectionId.Value;
        return row;
    }

    private static async Task<MemberInvalidationProgress> ReadOpeningEvidenceProgressAsync(ApprovedOpening opening,
        CancellationToken ct = default)
    {
        await using var db = await opening.Databases.CreateDbContextAsync(ct);
        return await db.Set<MemberInvalidationProgress>().AsNoTracking()
            .SingleAsync(p => p.ActivationId == opening.Pin.ActivationId, ct);
    }

    private static async Task<MemberOpeningRecovery.Page> SealOpeningEvidenceAsync(ApprovedOpening opening,
        int limit = 64, string checkpoint = "", CancellationToken ct = default)
    {
        var progress = await ReadOpeningEvidenceProgressAsync(opening, ct);
        // Enter the reservation phase in memory as the worker does after scanning Sessions.
        progress.BackendAfter = checkpoint;
        return Assert.IsType<MemberOpeningRecovery.Page>(await new MemberOpeningRecovery(opening.Databases)
            .SealMissingAsync(progress, opening.Pin.GrantId, limit, ct));
    }
}
