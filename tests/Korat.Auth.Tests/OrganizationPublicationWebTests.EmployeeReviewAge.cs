using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const int EmployeeReviewSeconds = 45;

    [Fact]
    public Task EmployeeReviewAgeDropsExpiredPredecessorAcrossSearchPages() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            Assert.NotNull(accepted.PreviousId);
            var previousDeadline = Assert.IsType<DateTimeOffset>(accepted.PreviousCapturedAt).AddSeconds(EmployeeReviewSeconds);
            var currentDeadline = Assert.IsType<DateTimeOffset>(accepted.SnapshotCapturedAt).AddSeconds(EmployeeReviewSeconds);
            Assert.True(previousDeadline < currentDeadline);

            var path = ActionSearchPath(card.Path);
            async Task<JsonElement> SearchAsync(object query, DateTimeOffset deadline)
            {
                card.Reads.Calls.Clear();
                using var response = await card.Owner.Client.PostAsJsonAsync(path, query);
                var root = await ReadReviewAgeResponseAsync(card, response, "verified");
                Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= deadline);
                Assert.Equal(card.CompletedAt, root.GetProperty("actionList").GetProperty("lastCompletedAt").GetDateTimeOffset());
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                return root.GetProperty("comparison");
            }

            var first = await SearchAsync(new { query = "release old" }, previousDeadline);
            var changes = await SearchAsync(new { query = "release old", changesOnly = true }, previousDeadline);
            foreach (var page in new[] { first, changes })
            {
                Assert.True(page.GetProperty("hasBaseline").GetBoolean());
                Assert.Equal(21, page.GetProperty("totalCount").GetInt32());
                Assert.Equal(ChangesUnionCount, page.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Contains("Release old 00", page.GetRawText());
            }
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());
            var changesAfter = Assert.IsType<string>(changes.GetProperty("next").GetString());
            card.Reads.Calls.Clear();
            using var ordinaryResponse = await card.Owner.Client.GetAsync(ActionPath(card.Path));
            var ordinaryRoot = await ReadReviewAgeResponseAsync(card, ordinaryResponse, "verified");
            Assert.True(ordinaryRoot.GetProperty("recheckAt").GetDateTimeOffset() <= previousDeadline);
            var ordinaryAfter = Assert.IsType<string>(ordinaryRoot.GetProperty("comparison").GetProperty("next").GetString());

            // Expire only the previous instance. The actual acceptance dates and
            // both slot IDs remain in storage throughout this transition.
            card.Clock.Now = previousDeadline + (currentDeadline - previousDeadline) / 2;
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "release old", after }), Conflict);
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            await AssertSearchRejectedAsync(card, path,
                JsonContent.Create(new { query = "release old", changesOnly = true, after = changesAfter }), Conflict);
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(ordinaryAfter), Conflict);
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);

            var oldTitle = await SearchAsync(new { query = "release old" }, currentDeadline);
            var oldName = await SearchAsync(new { query = "z_removed" }, currentDeadline);
            var changesWithoutBaseline = await SearchAsync(new { changesOnly = true }, currentDeadline);
            foreach (var page in new[] { oldTitle, oldName, changesWithoutBaseline })
            {
                Assert.False(page.GetProperty("hasBaseline").GetBoolean());
                Assert.Equal(0, page.GetProperty("totalCount").GetInt32());
                Assert.Equal(ChangesUnionCount - 1, page.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Empty(page.GetProperty("rows").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);
            }
            var current = await SearchAsync(new { query = "release new" }, currentDeadline);
            Assert.False(current.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, current.GetProperty("totalCount").GetInt32());
            Assert.Equal(ChangesUnionCount - 1, current.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Contains("Release new 00", current.GetRawText());
            Assert.DoesNotContain("Release old", current.GetRawText());
            Assert.DoesNotContain("z_removed", current.GetRawText());
            Assert.All(current.GetProperty("rows").EnumerateArray(), row =>
            {
                Assert.Equal("noBaseline", row.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("previous").ValueKind);
                Assert.Empty(row.GetProperty("changes").EnumerateArray());
            });
            var retained = await ReadReviewAgeObservationAsync(card);
            Assert.Equal(accepted.SnapshotId, retained.SnapshotId);
            Assert.Equal(accepted.SnapshotCapturedAt, retained.SnapshotCapturedAt);
            Assert.Equal(accepted.PreviousId, retained.PreviousId);
            Assert.Equal(accepted.PreviousCapturedAt, retained.PreviousCapturedAt);
            Assert.Equal(accepted.Revision, retained.Revision);

            // A predecessor outside the review lifetime is excluded before its
            // payload is decoded, even if that expired payload cannot be read.
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Previous, new byte[] { 0x01 })));
            var expiredDamaged = await SearchAsync(new { query = "release new" }, currentDeadline);
            Assert.False(expiredDamaged.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, expiredDamaged.GetProperty("totalCount").GetInt32());
        }, initial: ChangesListing(true), latest: ChangesListing(false), reviewSeconds: EmployeeReviewSeconds,
            captureGap: TimeSpan.FromSeconds(4));

    [Fact]
    public Task EmployeeReviewAgeDropsUndatedPredecessorBeforeProjection() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            Assert.NotNull(accepted.PreviousCapturedAt);
            // A replacement of the retained slot outside a completed capture has
            // no accepted date. Preserve both IDs and a valid current snapshot.
            var undated = MemberToolSnapshot.Create(ObserveDefinitions("""[{"name":"legacy_private","title":"Legacy manual"}]"""), null).Encode();
            var replacementId = Guid.NewGuid();
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>().ExecuteUpdateAsync(s => s
                .SetProperty(o => o.PreviousId, replacementId)
                .SetProperty(o => o.Previous, undated)));
            var retained = await ReadReviewAgeObservationAsync(card);
            Assert.NotNull(retained.PreviousId);
            Assert.Null(retained.PreviousCapturedAt);
            Assert.Equal(accepted.SnapshotId, retained.SnapshotId);
            Assert.Equal(accepted.SnapshotCapturedAt, retained.SnapshotCapturedAt);

            using var search = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "legacy" });
            var prior = (await ReadReviewAgeResponseAsync(card, search, "verified")).GetProperty("comparison");
            Assert.False(prior.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(0, prior.GetProperty("totalCount").GetInt32());
            Assert.Equal(21, prior.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Empty(prior.GetProperty("rows").EnumerateArray());
            card.Reads.Calls.Clear();
            using var actions = await card.Owner.Client.GetAsync(ActionPath(card.Path));
            var current = (await ReadReviewAgeResponseAsync(card, actions, "verified")).GetProperty("comparison");
            Assert.False(current.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, current.GetProperty("totalCount").GetInt32());
            Assert.All(current.GetProperty("rows").EnumerateArray(), row =>
                Assert.Equal("noBaseline", row.GetProperty("status").GetString()));
        }, initial: EmployeeListDefinition, latest: ActionListing(21), reviewSeconds: EmployeeReviewSeconds);

    [Theory]
    [InlineData("expired")]
    [InlineData("unknown")]
    [InlineData("historical")]
    public Task EmployeeReviewAgeRefreshRequiredPreservesPermissionCard(string loss) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            var deadline = Assert.IsType<DateTimeOffset>(accepted.SnapshotCapturedAt).AddSeconds(EmployeeReviewSeconds);
            using (var before = await card.GetAsync())
            {
                var root = await ReadReviewAgeResponseAsync(card, before, loss == "historical" ? "observed" : "verified");
                Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= deadline);
            }

            string? after = null;
            if (loss != "historical")
            {
                card.Reads.Calls.Clear();
                using var page = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "runbook" });
                var root = await ReadReviewAgeResponseAsync(card, page, "verified");
                after = Assert.IsType<string>(root.GetProperty("comparison").GetProperty("next").GetString());
            }

            if (loss == "unknown")
            {
                // Model a stored list with no accepted capture time by replacing the
                // slot outside a completed attempt. Normal triggers discard its date.
                var replacement = MemberToolSnapshot.Create(ObserveDefinitions(ActionListing(21)), null).Encode();
                var replacementId = Guid.NewGuid();
                Assert.Equal(1, await card.Db.Set<MemberToolObservation>().ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.SnapshotId, replacementId)
                    .SetProperty(o => o.Snapshot, replacement)));
                card.Reads.Key = card.Reads.Key with { SnapshotId = replacementId };
                var unknown = await ReadReviewAgeObservationAsync(card);
                Assert.Null(unknown.SnapshotCapturedAt);
                Assert.NotNull(unknown.Snapshot);
            }
            else card.Clock.Now = deadline; // Equality is already expired.

            card.Reads.Calls.Clear();
            using (var detail = await card.GetAsync())
                await AssertReviewAgeRefreshRequiredAsync(card, detail, actions: false);
            using (var actions = await card.Owner.Client.GetAsync(ActionPath(card.Path)))
                await AssertReviewAgeRefreshRequiredAsync(card, actions);
            using (var search = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "runbook" }))
                await AssertReviewAgeRefreshRequiredAsync(card, search);
            Assert.Empty(card.Reads.Calls);
            if (after is not null)
            {
                await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path), JsonContent.Create(new { query = "runbook", after }), Conflict);
                Assert.Empty(card.Reads.Calls);
            }
            var recentAudits = await card.Db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview)
                .OrderByDescending(e => e.Seq).Take(3).Select(e => e.DetailsJson).ToListAsync();
            Assert.Equal(3, recentAudits.Count);
            Assert.All(recentAudits, audit =>
            {
                using var parsed = JsonDocument.Parse(audit!);
                Assert.Equal("refreshRequired", parsed.RootElement.GetProperty("actionListStatus").GetString());
                Assert.DoesNotContain("runbook", audit!);
            });

            // The independent permission stays accessible and has its own list state.
            var otherPath = Assert.IsType<string>(card.OtherPath);
            using var other = await card.Owner.Client.GetAsync(otherPath);
            Assert.Equal(OK, other.StatusCode);
            AssertPrivateEmployeeGrantResponse(other);
            using var json = JsonDocument.Parse(await other.Content.ReadAsStreamAsync());
            Assert.NotEqual(card.Scope.Pin.ActivationId, json.RootElement.GetProperty("grant").GetProperty("activationId").GetGuid());
            Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
            Assert.Empty(card.Reads.Calls);
        }, initial: ActionListing(21), stream: loss != "historical", secondGrant: true, reviewSeconds: EmployeeReviewSeconds);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeReviewAgeRechecksAfterSecondWitness(bool previousOnly) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            var deadline = Assert.IsType<DateTimeOffset>(previousOnly ? accepted.PreviousCapturedAt : accepted.SnapshotCapturedAt)
                .AddSeconds(EmployeeReviewSeconds);
            var actions = card with { Path = ActionPath(card.Path) };
            using var response = await actions.WhileSuspendedAsync(() =>
            {
                card.Clock.Now = deadline;
                return Task.CompletedTask;
            });
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            await AssertReviewAgeRaceAsync(card, response, previousOnly, accepted);
        }, initial: ChangesListing(true), latest: ChangesListing(false), reviewSeconds: EmployeeReviewSeconds);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeReviewAgeRechecksAfterAuditWait(bool previousOnly)
    {
        var pause = new PauseBeforeReviewAppend();
        return WithEmployeeListStatusAsync(async card =>
        {
            var accepted = await ReadReviewAgeObservationAsync(card);
            var deadline = Assert.IsType<DateTimeOffset>(previousOnly ? accepted.PreviousCapturedAt : accepted.SnapshotCapturedAt)
                .AddSeconds(EmployeeReviewSeconds);
            pause.Armed = true;
            var pending = card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "release" });
            try
            {
                Assert.Same(pause.Reached.Task, await Task.WhenAny(pause.Reached.Task, pending).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                card.Clock.Now = deadline;
            }
            finally { pause.Resume.TrySetResult(); }
            using var response = await pending;
            await AssertReviewAgeRaceAsync(card, response, previousOnly, accepted);
        }, pause: pause, initial: ChangesListing(true), latest: ChangesListing(false), reviewSeconds: EmployeeReviewSeconds);
    }

    private static Task<MemberToolObservation> ReadReviewAgeObservationAsync(EmployeeListCard card) =>
        card.Db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();

    private static async Task<JsonElement> ReadReviewAgeResponseAsync(EmployeeListCard card, HttpResponseMessage response, string status)
    {
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = json.RootElement;
        var grant = root.GetProperty("grant");
        Assert.Equal(card.Owner.Id, root.GetProperty("accountId").GetGuid());
        AssertEmployeeGrantCardProperties(grant);
        Assert.Equal(card.Scope.Pin.ActivationId, grant.GetProperty("activationId").GetGuid());
        Assert.Equal(card.Scope.Pin.GrantId, grant.GetProperty("grantId").GetString());
        var actionList = root.GetProperty("actionList");
        AssertEmployeeGrantProperties(actionList, "status", "lastCompletedAt");
        Assert.Equal(status, actionList.GetProperty("status").GetString());
        Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() > root.GetProperty("checkedAt").GetDateTimeOffset());
        return root.Clone();
    }

    private static async Task AssertReviewAgeRefreshRequiredAsync(EmployeeListCard card, HttpResponseMessage response, bool actions = true)
    {
        var root = await ReadReviewAgeResponseAsync(card, response, "refreshRequired");
        Assert.Equal(JsonValueKind.Null, root.GetProperty("actionList").GetProperty("lastCompletedAt").ValueKind);
        if (actions) Assert.Equal(JsonValueKind.Null, root.GetProperty("comparison").ValueKind);
        Assert.DoesNotContain("runbook_", root.GetRawText());
    }

    private static async Task AssertReviewAgeRaceAsync(EmployeeListCard card, HttpResponseMessage response,
        bool previousOnly, MemberToolObservation accepted)
    {
        if (response.StatusCode == ServiceUnavailable)
        {
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
        else if (!previousOnly) await AssertReviewAgeRefreshRequiredAsync(card, response);
        else
        {
            var root = await ReadReviewAgeResponseAsync(card, response, "verified");
            var comparison = root.GetProperty("comparison");
            Assert.False(comparison.GetProperty("hasBaseline").GetBoolean());
            Assert.DoesNotContain("Release old", comparison.GetRawText());
            Assert.DoesNotContain("z_removed", comparison.GetRawText());
            Assert.All(comparison.GetProperty("rows").EnumerateArray(), row =>
            {
                Assert.Equal("noBaseline", row.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("previous").ValueKind);
                Assert.Empty(row.GetProperty("changes").EnumerateArray());
            });
            var total = comparison.TryGetProperty("unfilteredTotalCount", out var unfiltered)
                ? unfiltered : comparison.GetProperty("totalCount");
            Assert.Equal(ChangesUnionCount - 1, total.GetInt32());
            Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= accepted.SnapshotCapturedAt!.Value.AddSeconds(EmployeeReviewSeconds));
        }
    }
}
