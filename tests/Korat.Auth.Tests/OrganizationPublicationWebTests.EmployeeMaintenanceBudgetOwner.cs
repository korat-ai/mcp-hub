using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceBudgetOwnerRefusalWithholdsAllComparisonViews() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var opening = card.Opening;
            var peerSession = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(card.Scope.SessionId, peerSession.Id.Value);
            Assert.NotEqual(card.Reads.Key.ConnectionId, peerSession.AgentConnectionId.Value);
            Assert.Equal(card.Scope.Pin.GrantId, peerSession.GrantId.Value);
            var peer = card.ReaderServices.GetRequiredService<MemberToolObserver>();
            Assert.NotSame(card.Observer, peer);
            var peerScope = new MemberToolScope(opening.Pin, opening.Consumer, peerSession.Id.Value, Guid.NewGuid());
            Assert.True(await card.ReaderServices.GetRequiredService<MemberToolStreams>()
                .OpenAsync(peerSession.Id, peerSession.AgentConnectionId, Guid.NewGuid(), default));

            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            async Task AssertPermissionsAsync()
            {
                Assert.True(Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(
                    new SessionId(card.Scope.SessionId), new ConnectionId(card.Reads.Key.ConnectionId), target))());
                Assert.True(Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(
                    peerSession.Id, peerSession.AgentConnectionId, target))());
            }

            async Task<JsonElement> OwnerDetailAsync(string status)
            {
                card.Reads.Calls.Clear();
                using var response = await card.GetAsync();
                var root = await ReadReviewAgeResponseAsync(card, response, status);
                AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList");
                Assert.Equal(card.CompletedAt, root.GetProperty("actionList").GetProperty("lastCompletedAt").GetDateTimeOffset());
                if (status == "verified")
                    Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                else
                    Assert.Empty(card.Reads.Calls);
                return root.GetProperty("grant");
            }

            async Task<JsonElement> OtherGrantAsync()
            {
                card.Reads.Calls.Clear();
                using var response = await card.Owner.Client.GetAsync(Assert.IsType<string>(card.OtherPath));
                Assert.Equal(OK, response.StatusCode);
                AssertPrivateEmployeeGrantResponse(response);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                var grant = json.RootElement.GetProperty("grant");
                AssertEmployeeGrantCardProperties(grant);
                Assert.NotEqual(card.Scope.Pin.ActivationId, grant.GetProperty("activationId").GetGuid());
                Assert.NotEqual(card.Scope.Pin.GrantId, grant.GetProperty("grantId").GetString());
                Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
                Assert.Empty(card.Reads.Calls);
                return grant.Clone();
            }

            var original = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var charged = await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId);
            var tooLarge = BudgetOwnerOversizedListing(original);
            await SetEmployeeBudgetAsync(card.Db, original.OrganizationId, charged);

            await AssertPermissionsAsync();
            Assert.Equal(MemberToolStatus.Current, (await card.Observer.ReadAsync(card.Scope, default)).Status);
            Assert.Equal(MemberToolStatus.Unavailable, (await peer.ReadAsync(peerScope, default)).Status);
            var detailBefore = await OwnerDetailAsync("verified");
            var independentGrant = await OtherGrantAsync();
            var ordinary = await ReadActionsAsync(card);
            Assert.True(ordinary.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(ChangesUnionCount, ordinary.GetProperty("totalCount").GetInt32());
            var ordinaryCursor = Assert.IsType<string>(ordinary.GetProperty("next").GetString());

            const string query = "release new";
            var search = await SearchActionsAsync(card, query);
            Assert.True(search.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, search.GetProperty("totalCount").GetInt32());
            Assert.Equal(ChangesUnionCount, search.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Contains("Release new 00", search.GetRawText());
            Assert.Contains("Release old 00", search.GetRawText());
            var searchCursor = Assert.IsType<string>(search.GetProperty("next").GetString());
            var changes = await SearchActionsAsync(card, changesOnly: true);
            Assert.True(changes.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(25, changes.GetProperty("totalCount").GetInt32());
            Assert.Equal(ChangesUnionCount, changes.GetProperty("unfilteredTotalCount").GetInt32());
            var changesCursor = Assert.IsType<string>(changes.GetProperty("next").GetString());
            var filteredChanges = await SearchActionsAsync(card, query, changesOnly: true);
            Assert.Equal(21, filteredChanges.GetProperty("totalCount").GetInt32());
            Assert.Equal(ChangesUnionCount, filteredChanges.GetProperty("unfilteredTotalCount").GetInt32());
            var filteredChangesCursor = Assert.IsType<string>(filteredChanges.GetProperty("next").GetString());

            // Prove the continuations were valid before the budget decision.
            Assert.Equal(20, (await ReadActionsAsync(card, ordinaryCursor)).GetProperty("offset").GetInt32());
            Assert.Equal(20, (await SearchActionsAsync(card, query, searchCursor)).GetProperty("offset").GetInt32());
            Assert.Equal(20, (await SearchActionsAsync(card, after: changesCursor, changesOnly: true)).GetProperty("offset").GetInt32());
            Assert.Equal(20, (await SearchActionsAsync(card, query, filteredChangesCursor, true)).GetProperty("offset").GetInt32());

            var verifier = new AuditVerifier(opening.Databases);
            var auditBefore = await verifier.VerifyAsync();
            Assert.True(auditBefore.Ok);
            Assert.True(auditBefore.CheckedCount > 0);
            var auditPrefix = await card.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq)
                .Select(e => e.RowHash).ToArrayAsync();
            var accessBefore = await CaptureBudgetOwnerIndependentStateAsync(card.Db);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            Assert.NotEqual(original.Revision, pending.Revision);
            var pendingRow = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.True(pendingRow.CanCompare);
            Assert.Equal(pending.Revision, pendingRow.Revision);
            AssertToolObservationReviewAgeSlots(original, pendingRow);

            var rejected = await card.Observer.CompleteAsync(card.Scope, pending.Revision, tooLarge, default);
            Assert.Equal(MemberToolStatus.Unavailable, rejected.Status);
            Assert.Null(rejected.Snapshot);
            Assert.Null(rejected.SnapshotId);
            var refused = await AssertBudgetOwnerRefusalAsync(card, original, pending.Revision, charged);

            // The recorder must not mutate an authorization, session, sibling grant,
            // or the independent audit chain while refusing the payload.
            Assert.Equal(accessBefore, await CaptureBudgetOwnerIndependentStateAsync(card.Db));
            Assert.Equal(auditBefore, await verifier.VerifyAsync());
            await AssertPermissionsAsync();
            foreach (var reading in new[] { await card.Observer.ReadAsync(card.Scope, default), await peer.ReadAsync(peerScope, default) })
            {
                Assert.Equal(MemberToolStatus.Unavailable, reading.Status);
                Assert.Null(reading.Snapshot);
            }

            Assert.Equal(detailBefore.GetRawText(), (await OwnerDetailAsync("unconfirmed")).GetRawText());
            Assert.Equal(JsonValueKind.Null, (await ReadActionsAsync(card, status: "unconfirmed", live: false)).ValueKind);

            async Task AssertUnavailableSearchAsync(object request)
            {
                card.Reads.Calls.Clear();
                using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), request);
                var root = await ReadReviewAgeResponseAsync(card, response, "unconfirmed");
                AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList", "comparison");
                Assert.Equal(card.CompletedAt, root.GetProperty("actionList").GetProperty("lastCompletedAt").GetDateTimeOffset());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("comparison").ValueKind);
                Assert.Empty(card.Reads.Calls);
            }

            // Both formerly matching and nonmatching searches must withhold
            // counts and rows along with the comparison. A zero count could
            // otherwise be mistaken for a fresh confirmation of no changes.
            await AssertUnavailableSearchAsync(new { query });
            await AssertUnavailableSearchAsync(new { query = "no such synthetic action" });
            await AssertUnavailableSearchAsync(new { changesOnly = true });
            await AssertUnavailableSearchAsync(new { query, changesOnly = true });

            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(ordinaryCursor), Conflict);
            Assert.Empty(card.Reads.Calls);
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path), JsonContent.Create(new { query, after = searchCursor }), Conflict);
            Assert.Empty(card.Reads.Calls);
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                JsonContent.Create(new { changesOnly = true, after = changesCursor }), Conflict);
            Assert.Empty(card.Reads.Calls);
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                JsonContent.Create(new { query, changesOnly = true, after = filteredChangesCursor }), Conflict);
            Assert.Empty(card.Reads.Calls);
            Assert.Equal(independentGrant.GetRawText(), (await OtherGrantAsync()).GetRawText());
            await AssertPermissionsAsync();
            Assert.Equivalent(refused, await AssertBudgetOwnerRefusalAsync(card, original, pending.Revision, charged), strict: true);

            var finalAudit = await verifier.VerifyAsync();
            Assert.True(finalAudit.Ok);
            Assert.True(finalAudit.CheckedCount > auditBefore.CheckedCount);
            var priorEvents = await card.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq)
                .Take(auditPrefix.Length).Select(e => e.RowHash).ToArrayAsync();
            Assert.Equal(auditPrefix.Select(hash => Convert.ToHexString(hash)), priorEvents.Select(hash => Convert.ToHexString(hash)));
            var reviews = await card.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq)
                .Skip(auditPrefix.Length).ToArrayAsync();
            Assert.Equal(7, reviews.Length);
            Assert.All(reviews, entry => Assert.Equal(AuditActions.EmployeeGrantReview, entry.Action));
            // Five comparison requests append unavailable aggregates; failed
            // continuations append nothing. The selected and independent
            // grant detail requests append only their respective status.
            foreach (var entry in reviews.Skip(1).Take(5))
            {
                using var json = JsonDocument.Parse(entry.DetailsJson!);
                var audit = json.RootElement;
                AssertEmployeeGrantProperties(audit, "organizationId", "activationIds", "actionListStatus", "comparisonStatus");
                Assert.Equal(original.OrganizationId, audit.GetProperty("organizationId").GetGuid());
                Assert.Equal(original.ActivationId, Assert.Single(audit.GetProperty("activationIds").EnumerateArray()).GetGuid());
                Assert.Equal("unconfirmed", audit.GetProperty("actionListStatus").GetString());
                Assert.Equal("unavailable", audit.GetProperty("comparisonStatus").GetString());
            }
            foreach (var (entry, activation) in new[]
            {
                (reviews[0], original.ActivationId),
                (reviews[^1], independentGrant.GetProperty("activationId").GetGuid())
            })
            {
                using var json = JsonDocument.Parse(entry.DetailsJson!);
                var audit = json.RootElement;
                AssertEmployeeGrantProperties(audit, "organizationId", "activationIds", "actionListStatus");
                Assert.Equal(original.OrganizationId, audit.GetProperty("organizationId").GetGuid());
                Assert.Equal(activation, Assert.Single(audit.GetProperty("activationIds").EnumerateArray()).GetGuid());
                Assert.Equal("unconfirmed", audit.GetProperty("actionListStatus").GetString());
            }
        }, initial: ChangesListing(true), latest: ChangesListing(false), secondGrant: true,
            reviewSeconds: 120, maintenance: true, budget: true);

    [Fact]
    public Task EmployeeMaintenanceBudgetOwnerLostRefusalReplyCannotChargeOnReplay() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var original = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            var charged = await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId);
            var tooLarge = BudgetOwnerOversizedListing(original);
            await SetEmployeeBudgetAsync(card.Db, original.OrganizationId, charged);

            // A second session has already started its own listing on this grant.
            // Its real response will arrive after we supersede the request.
            var session = await OpenHttpDispatchSessionAsync(card.Opening);
            Assert.NotEqual(card.Scope.SessionId, session.Id.Value);
            Assert.Equal(card.Scope.Pin.GrantId, session.GrantId.Value);
            var sibling = card.ReaderServices.GetRequiredService<MemberToolObserver>();
            Assert.NotSame(card.Observer, sibling);
            var scope = new MemberToolScope(card.Scope.Pin, card.Scope.Consumer, session.Id.Value, Guid.NewGuid());
            Assert.True(await card.ReaderServices.GetRequiredService<MemberToolStreams>()
                .OpenAsync(session.Id, session.AgentConnectionId, Guid.NewGuid(), default));
            var delayed = await sibling.BeginAsync(scope, default);
            Assert.Equal(MemberToolStatus.Pending, delayed.Status);
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            Assert.NotEqual(delayed.Revision, pending.Revision);
            Assert.False((await ReadToolObservationCompletionAsync(card.Db, card.Scope)).CanCompare);

            async Task AssertLateSiblingAsync(MemberToolObservation expected, Guid decision, string outcome, long usage)
            {
                foreach (var discovery in new[] { false, true })
                {
                    var reply = await sibling.CompleteAsync(scope, delayed.Revision, tooLarge, default,
                        allowStreamRetry: discovery);
                    Assert.Equal(MemberToolStatus.Unavailable, reply.Status);
                    Assert.Null(reply.Snapshot);
                    Assert.Equivalent(expected, await ReadToolObservationCompletionAsync(card.Db, card.Scope), strict: true);
                    Assert.Equal(usage, await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId));
                    await AssertEmployeeBudgetDecisionAsync(card.Db, original.ActivationId, decision, outcome);
                }
            }

            // Finish the real observation writer but drop its result at the
            // calling boundary. Establish the outcome from the committed store.
            async Task LoseReplyAsync()
            {
                _ = await card.Observer.CompleteAsync(card.Scope, pending.Revision, tooLarge, default, allowStreamRetry: true);
                throw new IOException("Synthetic lost observation reply");
            }
            await Assert.ThrowsAsync<IOException>(LoseReplyAsync);
            var refused = await AssertBudgetOwnerRefusalAsync(card, original, pending.Revision, charged);
            var verifier = new AuditVerifier(card.Opening.Databases);
            var audit = await verifier.VerifyAsync();
            Assert.True(audit.Ok);
            Assert.True(audit.CheckedCount > 0);

            await SetEmployeeBudgetAsync(card.Db, original.OrganizationId, checked(charged * 4 + 32_768));
            Assert.Equal(charged, await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId));
            var independentState = await CaptureBudgetOwnerIndependentStateAsync(card.Db);
            await AssertLateSiblingAsync(refused, pending.Revision, "full", charged);

            // Same scope and original revision, both completion entry modes.
            foreach (var discovery in new[] { false, true })
            {
                var replay = await card.Observer.CompleteAsync(card.Scope, pending.Revision, tooLarge, default,
                    allowStreamRetry: discovery);
                Assert.Equal(MemberToolStatus.Unavailable, replay.Status);
                Assert.Null(replay.Snapshot);
                Assert.Equivalent(refused, await AssertBudgetOwnerRefusalAsync(card, original, pending.Revision, charged), strict: true);
            }
            Assert.Equal(independentState, await CaptureBudgetOwnerIndependentStateAsync(card.Db));
            Assert.Equal(audit, await verifier.VerifyAsync());

            var fresh = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, fresh.Status);
            Assert.NotEqual(pending.Revision, fresh.Revision);
            var inFlight = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal(fresh.Revision, inFlight.Revision);
            Assert.Equal("pending", inFlight.Status);
            await AssertLateSiblingAsync(inFlight, pending.Revision, "full", charged);
            var saved = await card.Observer.CompleteAsync(card.Scope, fresh.Revision, tooLarge, default);
            Assert.Equal(MemberToolStatus.Current, saved.Status);
            Assert.NotEqual(original.SnapshotId, saved.SnapshotId);
            Assert.Equal("Synthetic recovery update", saved.Snapshot!.DefinitionOf("synthetic_recovery_update")!.Value.GetProperty("title").GetString());
            var accepted = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Equal("current", accepted.Status);
            Assert.Equal(fresh.Revision, accepted.Revision);
            Assert.Equal(saved.SnapshotId, accepted.SnapshotId);
            Assert.Equal(original.SnapshotId, accepted.PreviousId);
            Assert.Equal(original.Snapshot, accepted.Previous);
            Assert.Equal(original.SnapshotCapturedAt, accepted.PreviousCapturedAt);
            Assert.True(accepted.LastCompletedAt > original.LastCompletedAt);
            Assert.Equal(saved.Snapshot.Encode(), accepted.Snapshot);
            var newUsage = await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId);
            Assert.True(newUsage > charged);
            await AssertLateSiblingAsync(accepted, fresh.Revision, "saved", newUsage);
            await AssertEmployeeBudgetDecisionAsync(card.Db, original.ActivationId, fresh.Revision, "saved");
            Assert.Equal(1L, await card.Db.Database.SqlQueryRaw<long>("""
                SELECT count(*) AS "Value" FROM public."SyntheticEmployeeBudgetDecisions"
                """).SingleAsync());

            // Replay stays terminal even after a fresh listing has succeeded.
            Assert.Equal(MemberToolStatus.Unavailable,
                (await card.Observer.CompleteAsync(card.Scope, pending.Revision, tooLarge, default)).Status);
            Assert.Equivalent(accepted, await ReadToolObservationCompletionAsync(card.Db, card.Scope), strict: true);
            Assert.Equal(accepted.SnapshotId, (await card.Observer.ReadAsync(card.Scope, default)).SnapshotId);
            Assert.Equal((accepted.Snapshot!.LongLength + accepted.Previous!.LongLength),
                await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId));
            await AssertEmployeeBudgetDecisionAsync(card.Db, original.ActivationId, fresh.Revision, "saved");
            Assert.Equal(1L, await card.Db.Database.SqlQueryRaw<long>("""
                SELECT count(*) AS "Value" FROM public."SyntheticEmployeeBudgetDecisions"
                """).SingleAsync());
            Assert.Equal(independentState, await CaptureBudgetOwnerIndependentStateAsync(card.Db));
            Assert.Equal(audit, await verifier.VerifyAsync());

            // Advertise the exact newly saved witness, then exercise the owner
            // endpoint once more. The old refused listing was unconfirmed until
            // a distinct Begin/Complete supplied a fresh committed revision.
            var completedAt = Assert.IsType<DateTimeOffset>(accepted.LastCompletedAt);
            card.Clock.Now = completedAt.AddSeconds(1);
            card.Reads.Key = card.Reads.Key with { Revision = fresh.Revision, SnapshotId = accepted.SnapshotId!.Value };
            card.Reads.Stamp = card.Reads.Stamp with { ChangeVersion = Guid.NewGuid() };
            var recovered = await ReadActionsAsync(card with { CompletedAt = completedAt });
            Assert.True(recovered.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(2, recovered.GetProperty("totalCount").GetInt32());
            Assert.Contains("Synthetic recovery update", recovered.GetRawText());
            Assert.Contains("synthetic_current", recovered.GetRawText());
            Assert.DoesNotContain("synthetic_previous", recovered.GetRawText());
            Assert.True((await verifier.VerifyAsync()).Ok);
        }, initial: """[{"name":"synthetic_previous"}]""",
            latest: """[{"name":"synthetic_current"}]""",
            reviewSeconds: 120, maintenance: true, budget: true);

    private static MemberToolDefinitions BudgetOwnerOversizedListing(MemberToolObservation before)
    {
        var previous = Assert.IsType<byte[]>(before.Previous);
        var current = Assert.IsType<byte[]>(before.Snapshot);
        Assert.NotNull(before.PreviousId);
        Assert.NotNull(before.SnapshotId);
        // A distinct, valid listing whose encoded size alone exceeds the
        // entire existing pair. This cannot fit even if a prior slot rotates.
        var definition = ObserveDefinitions(JsonSerializer.Serialize(new[]
        {
            new
            {
                name = "synthetic_recovery_update",
                title = "Synthetic recovery update",
                description = new string('x', checked(previous.Length + current.Length + 4096))
            }
        }));
        Assert.True(MemberToolSnapshot.Create(definition, null).Encode().LongLength > previous.LongLength + current.LongLength);
        return definition;
    }

    private static async Task<MemberToolObservation> AssertBudgetOwnerRefusalAsync(EmployeeListCard card,
        MemberToolObservation original, Guid revision, long charged)
    {
        var row = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
        Assert.Equal("unavailable", row.Status);
        Assert.False(row.CanCompare);
        Assert.Equal(card.Scope.SessionId, row.SessionId);
        Assert.Equal(card.Scope.ObserverId, row.ObserverId);
        AssertToolObservationReviewAgeSlots(original, row);
        Assert.Equal(1, await card.Db.Set<MemberToolObservation>().CountAsync());
        Assert.False(await card.Db.Set<MemberToolReadHead>().AnyAsync(h => h.ActivationId == original.ActivationId));
        Assert.Equal(charged, await AssertEmployeeBudgetAsync(card.Db, original.OrganizationId));
        await AssertEmployeeBudgetDecisionAsync(card.Db, original.ActivationId, revision, "full");
        Assert.Equal(1L, await card.Db.Database.SqlQueryRaw<long>("""
            SELECT count(*) AS "Value" FROM public."SyntheticEmployeeBudgetDecisions"
            """).SingleAsync());
        return row;
    }

    private static async Task<string[]> CaptureBudgetOwnerIndependentStateAsync(KoratDbContext db)
    {
        var expectedChanges = new[]
        {
            "MemberToolObservations:", "SyntheticEmployeeBudgets:", "SyntheticEmployeeBudgetDecisions:"
        };
        var inventory = (await CaptureMaintenanceOwnerStateAsync(db))
            .Where(row => !expectedChanges.Any(prefix => row.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
        foreach (var table in new[] { "Grants", "MemberActivations", "MemberConsentDecisions", "MemberServiceRequests",
            "Sessions", "MemberSessionReceipts", "MemberHttpExecutions", "MemberToolStreams", "MemberToolReadHeads", "AuditEvents", "AuditChainHead" })
            Assert.Contains(inventory, row => row.StartsWith(table + ":", StringComparison.Ordinal));
        return inventory;
    }
}
