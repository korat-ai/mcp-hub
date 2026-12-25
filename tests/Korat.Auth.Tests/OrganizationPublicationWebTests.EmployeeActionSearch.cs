using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string ActionSearchPath(string detail) =>
        detail.Replace("?accountId=", "/actions/search?accountId=", StringComparison.Ordinal);

    private static async Task<JsonElement> SearchActionsAsync(EmployeeListCard card, string? query = null, string? after = null,
        bool changesOnly = false)
    {
        card.Reads.Calls.Clear();
        var body = new Dictionary<string, object?> { ["after"] = after };
        if (query is not null) body.Add("query", query);
        if (changesOnly) body.Add("changesOnly", true);
        using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), body);
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.InRange(bytes.Length, 1, 96 * 1024);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList", "comparison");
        AssertEmployeeGrantEnvelope(root, card.Owner, card.Clock);
        AssertEmployeeGrantCardProperties(root.GetProperty("grant"));
        Assert.Equal(card.Scope.Pin.GrantId, root.GetProperty("grant").GetProperty("grantId").GetString());
        Assert.Equal(card.Scope.Pin.ActivationId, root.GetProperty("grant").GetProperty("activationId").GetGuid());
        Assert.Equal("verified", root.GetProperty("actionList").GetProperty("status").GetString());
        Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        var page = root.GetProperty("comparison");
        if (changesOnly)
        {
            AssertEmployeeGrantProperties(page, "offset", "totalCount", "unfilteredTotalCount", "hasBaseline", "rows", "next", "changesOnly");
            Assert.True(page.GetProperty("changesOnly").GetBoolean());
        }
        else AssertEmployeeGrantProperties(page, "offset", "totalCount", "unfilteredTotalCount", "hasBaseline", "rows", "next");
        return page.Clone();
    }

    // Place matching names on both sides of the internal page boundary and
    // the title-only and removed matches entirely beyond that boundary.
    private const int SearchFiller = MemberToolComparison.MaxPageSize - 9;
    private const int SearchUnionCount = SearchFiller + 25;

    private static string SearchListing(bool previous)
    {
        var listing = JsonNode.Parse(ActionListing(21))!.AsArray();
        for (var i = 0; i < SearchFiller; i++)
            listing.Add(new JsonObject { ["name"] = $"other_{i:D3}" });
        listing.Add(new JsonObject { ["name"] = "z_current", ["title"] = previous ? "Original manual" : "New guide" });
        if (previous)
            listing.Add(new JsonObject { ["name"] = "z_removed", ["title"] = "Old Release [v1]" });
        listing.Add(new JsonObject { ["name"] = "z_hidden\u200b", ["title"] = "private-hidden-title" });
        listing.Add(new JsonObject { ["name"] = "z_private", ["title"] = "private-title\u200b",
            ["description"] = "private-description", ["inputSchema"] = new JsonObject { ["example"] = "private-schema" },
            ["annotations"] = new JsonObject { ["title"] = "private-fallback" },
            ["extension"] = "private-extension" });
        return listing.ToJsonString();
    }

    [Fact]
    public Task EmployeeActionSearchFindsTheFullAuthorizedUnionBeforePaging() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var ordinary = await ReadActionsAsync(card);
            Assert.Equal(SearchUnionCount, ordinary.GetProperty("totalCount").GetInt32());
            Assert.DoesNotContain("z_removed", ordinary.GetRawText());

            var previousTitle = await SearchActionsAsync(card, "  RELEASE [V1]  ");
            Assert.True(previousTitle.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(SearchUnionCount, previousTitle.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(1, previousTitle.GetProperty("totalCount").GetInt32());
            var removed = Assert.Single(previousTitle.GetProperty("rows").EnumerateArray());
            Assert.Equal("z_removed", removed.GetProperty("name").GetString());
            Assert.Equal("removed", removed.GetProperty("status").GetString());
            Assert.Equal("Old Release [v1]", removed.GetProperty("previous").GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.Null, previousTitle.GetProperty("next").ValueKind);

            var changed = Assert.Single((await SearchActionsAsync(card, "original MANUAL")).GetProperty("rows").EnumerateArray());
            Assert.Equal("z_current", changed.GetProperty("name").GetString());
            Assert.Equal("New guide", changed.GetProperty("current").GetProperty("title").GetString());
            var currentTitle = Assert.Single((await SearchActionsAsync(card, "new GUIDE")).GetProperty("rows").EnumerateArray());
            Assert.Equal("z_current", currentTitle.GetProperty("name").GetString());

            var first = await SearchActionsAsync(card, "runbook_");
            Assert.Equal(SearchUnionCount, first.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(21, first.GetProperty("totalCount").GetInt32());
            Assert.Equal(0, first.GetProperty("offset").GetInt32());
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());
            var last = await SearchActionsAsync(card, "runbook_", after);
            Assert.Equal(20, last.GetProperty("offset").GetInt32());
            Assert.Equal(SearchUnionCount, last.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(21, last.GetProperty("totalCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("next").ValueKind);
            var allNames = first.GetProperty("rows").EnumerateArray().Concat(last.GetProperty("rows").EnumerateArray())
                .Select(row => row.GetProperty("name").GetString());
            Assert.Equal(Enumerable.Range(0, 21).Select(i => $"runbook_{i:D3}"), allNames);

            foreach (var term in new[] { "z_hidden", "private-", "[v.]", "absent" })
            {
                var none = await SearchActionsAsync(card, term);
                Assert.Equal(SearchUnionCount, none.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Equal(0, none.GetProperty("totalCount").GetInt32());
                Assert.Empty(none.GetProperty("rows").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, none.GetProperty("next").ValueKind);
            }

            var audit = await card.Db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview).ToListAsync();
            Assert.Equal(10, audit.Count);
            foreach (var row in audit)
            {
                using var detail = JsonDocument.Parse(row.DetailsJson!);
                AssertEmployeeGrantProperties(detail.RootElement, "organizationId", "activationIds", "actionListStatus", "comparisonStatus");
            }
        }, initial: SearchListing(true), latest: SearchListing(false));

    private const int ChangesFiller = MemberToolComparison.MaxPageSize + 5;
    private const int ChangesUnionCount = ChangesFiller + 25;

    private static string ChangesListing(bool previous)
    {
        var listing = JsonNode.Parse(ActionListing(ChangesFiller))!.AsArray();
        listing[0]!["title"] = "Release unchanged";
        for (var i = 0; i < 21; i++)
            listing.Add(new JsonObject { ["name"] = $"z_revision_{i:D2}",
                ["title"] = previous ? $"Release old {i:D2}" : $"Release new {i:D2}" });
        listing.Add(new JsonObject { ["name"] = previous ? "z_removed" : "z_added" });
        listing.Add(new JsonObject { ["name"] = "z_hidden\u200b", ["title"] = previous ? "Old hidden title" : "New hidden title" });
        listing.Add(new JsonObject { ["name"] = "z_private", ["title"] = "private-title\u200b",
            ["description"] = previous ? "original private-description" : "new private-description" });
        return listing.ToJsonString();
    }

    [Fact]
    public Task EmployeeActionChangesOnlyFindsAllDifferencesAndCombinesDisplayedTextBeforePaging() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var full = await ReadActionsAsync(card);
            Assert.Equal(ChangesUnionCount, full.GetProperty("totalCount").GetInt32());
            Assert.All(full.GetProperty("rows").EnumerateArray(), row => Assert.Equal("same", row.GetProperty("status").GetString()));

            var first = await SearchActionsAsync(card, changesOnly: true);
            var next = Assert.IsType<string>(first.GetProperty("next").GetString());
            var last = await SearchActionsAsync(card, after: next, changesOnly: true);
            Assert.Equal(20, last.GetProperty("offset").GetInt32());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("next").ValueKind);
            foreach (var page in new[] { first, last })
            {
                Assert.True(page.GetProperty("hasBaseline").GetBoolean());
                Assert.Equal(ChangesUnionCount, page.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Equal(25, page.GetProperty("totalCount").GetInt32());
            }
            var rows = first.GetProperty("rows").EnumerateArray().Concat(last.GetProperty("rows").EnumerateArray()).ToArray();
            Assert.Equal(25, rows.Length);
            var names = rows.Select(row => row.GetProperty("name").GetString());
            Assert.Equal(new string?[] { "z_added", null, "z_private", "z_removed" }
                .Concat(Enumerable.Range(0, 21).Select(i => $"z_revision_{i:D2}")), names);
            Assert.Equal("added", rows[0].GetProperty("status").GetString());
            Assert.Equal("changed", rows[1].GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("current").GetProperty("title").ValueKind);
            Assert.Equal("changed", rows[2].GetProperty("status").GetString());
            Assert.Equal("removed", rows[3].GetProperty("status").GetString());
            Assert.All(rows.Skip(4), row => Assert.Equal("changed", row.GetProperty("status").GetString()));
            Assert.DoesNotContain("hidden title", first.GetRawText());
            Assert.DoesNotContain("private-description", first.GetRawText());

            var plain = await SearchActionsAsync(card, "release");
            Assert.Equal(22, plain.GetProperty("totalCount").GetInt32());
            var matching = await SearchActionsAsync(card, "  release  ", changesOnly: true);
            var lastMatch = await SearchActionsAsync(card, "release", matching.GetProperty("next").GetString(), changesOnly: true);
            Assert.Equal(21, matching.GetProperty("totalCount").GetInt32());
            Assert.Equal(21, lastMatch.GetProperty("totalCount").GetInt32());
            Assert.Equal(ChangesUnionCount, lastMatch.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(20, lastMatch.GetProperty("offset").GetInt32());
            Assert.Equal(JsonValueKind.Null, lastMatch.GetProperty("next").ValueKind);
            Assert.Equal(Enumerable.Range(0, 21).Select(i => $"z_revision_{i:D2}"),
                matching.GetProperty("rows").EnumerateArray().Concat(lastMatch.GetProperty("rows").EnumerateArray())
                    .Select(row => row.GetProperty("name").GetString()));
            foreach (var title in new[] { "release OLD 20", "release NEW 20" })
            {
                var match = await SearchActionsAsync(card, title, changesOnly: true);
                Assert.Equal("z_revision_20", Assert.Single(match.GetProperty("rows").EnumerateArray()).GetProperty("name").GetString());
            }
            foreach (var term in new[] { "release unchanged", "hidden title", "private-" })
            {
                var none = await SearchActionsAsync(card, term, changesOnly: true);
                Assert.True(none.GetProperty("hasBaseline").GetBoolean());
                Assert.Equal(0, none.GetProperty("totalCount").GetInt32());
                Assert.Equal(ChangesUnionCount, none.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Empty(none.GetProperty("rows").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, none.GetProperty("next").ValueKind);
            }
            var audits = await card.Db.AuditEvents.Where(e => e.Action == AuditActions.EmployeeGrantReview).ToListAsync();
            Assert.Equal(11, audits.Count);
            foreach (var audit in audits)
            {
                using var detail = JsonDocument.Parse(audit.DetailsJson!);
                AssertEmployeeGrantProperties(detail.RootElement, "organizationId", "activationIds", "actionListStatus", "comparisonStatus");
            }
        }, initial: ChangesListing(true), latest: ChangesListing(false));

    [Fact]
    public Task EmployeeActionSearchRejectsMalformedRequestsAndStaleContinuations() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var path = ActionSearchPath(card.Path);
            foreach (var body in new[]
            {
                "{}", "null", "[]", "{", "{\"query\":null}", "{\"query\":42}",
                "{\"query\":\"   \"}", "{\"query\":\"runbook\",\"after\":\"\"}",
                "{\"query\":\"runbook\",\"after\":13}", "{\"query\":\"runbook\",\"revision\":1}",
                "{\"query\":\"runbook\",\"query\":\"other\"}",
                "{\"query\":\"runbook\",\"after\":null,\"after\":null}",
                "{\"changesOnly\":false}", "{\"changesOnly\":null}", "{\"changesOnly\":\"true\"}",
                "{\"changesOnly\":1}", "{\"changesOnly\":true,\"changesOnly\":true}",
                "{\"query\":\"runbook\",\"changesOnly\":false}",
                "{\"changesOnly\":true,\"query\":null}", "{\"changesOnly\":true,\"query\":\"\"}",
                "{\"changesOnly\":true,\"query\":\"   \"}",
                "{\"changesOnly\":true,\"query\":42}", "{\"changesOnly\":true,\"after\":\"\"}",
                "{\"changesOnly\":true,\"query\":\"x\",\"query\":\"y\"}",
                "{\"changesOnly\":true,\"after\":null,\"after\":null}"
            })
                await AssertSearchRejectedAsync(card, path, new StringContent(body, Encoding.UTF8, "application/json"), BadRequest);

            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = new string('x', 257) }), BadRequest);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { changesOnly = true, query = new string('x', 257) }), BadRequest);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = string.Concat(Enumerable.Repeat("😀", 129)) }), BadRequest);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook", after = new string('x', 1025) }), BadRequest);
            using (var oversized = JsonContent.Create(new { query = new string('x', 8192) }))
            {
                Assert.Null(oversized.Headers.ContentLength);
                await AssertSearchRejectedAsync(card, path, oversized, BadRequest);
            }
            await AssertSearchRejectedAsync(card, path, new StringContent(new string('x', 8193), Encoding.UTF8, "application/json"), BadRequest);
            await AssertSearchRejectedAsync(card, path, new StringContent("runbook"), BadRequest);
            await AssertSearchRejectedAsync(card, path + "&after=unused", JsonContent.Create(new { query = "runbook" }), BadRequest);
            await AssertSearchRejectedAsync(card, path + "&query=unused", JsonContent.Create(new { query = "runbook" }), BadRequest);
            await AssertSearchRejectedAsync(card, path + "&changesOnly=true", JsonContent.Create(new { changesOnly = true }), BadRequest);
            await AssertSearchRejectedAsync(card, path.Replace(card.Owner.Id.ToString("D"), Guid.NewGuid().ToString("D")),
                JsonContent.Create(new { query = "runbook" }), Conflict);
            Assert.Empty(card.Reads.Calls);

            var csrf = card.Owner.Client.DefaultRequestHeaders.GetValues(CsrfHeader).Single();
            card.Owner.Client.DefaultRequestHeaders.Remove(CsrfHeader);
            try
            {
                using var rejected = await card.Owner.Client.PostAsJsonAsync(path, new { query = "runbook" });
                Assert.Equal(BadRequest, rejected.StatusCode);
                AssertPrivateEmployeeGrantResponse(rejected);
                Assert.DoesNotContain("runbook", await rejected.Content.ReadAsStringAsync());
            }
            finally { card.Owner.Client.DefaultRequestHeaders.Add(CsrfHeader, csrf); }
            Assert.Empty(card.Reads.Calls);
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));

            var first = await SearchActionsAsync(card, "runbook");
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());
            var last = await SearchActionsAsync(card, " runbook ", after);
            Assert.Equal(20, last.GetProperty("offset").GetInt32());
            Assert.Single(last.GetProperty("rows").EnumerateArray());
            var limit = await SearchActionsAsync(card, string.Concat(Enumerable.Repeat("😀", 128)));
            Assert.Equal(0, limit.GetProperty("totalCount").GetInt32());

            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook_0", after }), Conflict);
            Assert.Equal(4, card.Reads.Calls.Count);
            var ordinary = await ReadActionsAsync(card);
            var ordinaryAfter = Assert.IsType<string>(ordinary.GetProperty("next").GetString());
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(after), Conflict);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook", after = ordinaryAfter }), Conflict);

            var stamp = card.Reads.Stamp;
            card.Reads.Stamp = stamp with { ChangeVersion = Guid.NewGuid() };
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook", after }), Conflict);
            Assert.Equal(4, card.Reads.Calls.Count);
            card.Reads.Stamp = stamp;

            var pending = await card.Observer.BeginAsync(card.Scope, default);
            Assert.Equal(MemberToolStatus.Pending, pending.Status);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook", after }), Conflict);
            Assert.Empty(card.Reads.Calls);

            await card.Withdraw();
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = "runbook", after }), NotFound);
            Assert.Empty(card.Reads.Calls);
            Assert.Equal(4, await card.Db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, initial: ActionListing(21));

    [Fact]
    public Task EmployeeActionChangesOnlyRevalidatesAndRejectsIncompatibleContinuations() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var path = ActionSearchPath(card.Path);
            var plain = await SearchActionsAsync(card, "runbook");
            var plainAfter = Assert.IsType<string>(plain.GetProperty("next").GetString());
            var full = await ReadActionsAsync(card);
            var fullAfter = Assert.IsType<string>(full.GetProperty("next").GetString());
            var filtered = await SearchActionsAsync(card, changesOnly: true);
            var filteredAfter = Assert.IsType<string>(filtered.GetProperty("next").GetString());
            var combined = await SearchActionsAsync(card, "  runbook  ", changesOnly: true);
            var combinedAfter = Assert.IsType<string>(combined.GetProperty("next").GetString());
            var last = await SearchActionsAsync(card, "runbook", combinedAfter, changesOnly: true);
            Assert.Equal(20, last.GetProperty("offset").GetInt32());
            Assert.Single(last.GetProperty("rows").EnumerateArray());

            async Task RejectAfterCheckAsync(object body)
            {
                await AssertSearchRejectedAsync(card, path, JsonContent.Create(body), Conflict);
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
            }

            await RejectAfterCheckAsync(new { changesOnly = true, after = fullAfter });
            await RejectAfterCheckAsync(new { changesOnly = true, query = "runbook", after = plainAfter });
            await RejectAfterCheckAsync(new { changesOnly = true, query = "runbook", after = filteredAfter });
            await RejectAfterCheckAsync(new { changesOnly = true, after = combinedAfter });
            await RejectAfterCheckAsync(new { changesOnly = true, query = "RUNBOOK", after = combinedAfter });
            await RejectAfterCheckAsync(new { query = "runbook", after = combinedAfter });
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(filteredAfter), Conflict);
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);

            var stamp = card.Reads.Stamp;
            card.Reads.Stamp = stamp with { ChangeVersion = Guid.NewGuid() };
            await RejectAfterCheckAsync(new { changesOnly = true, after = filteredAfter });
            var revalidated = await SearchActionsAsync(card, changesOnly: true);
            Assert.Equal(0, revalidated.GetProperty("offset").GetInt32());
            Assert.Equal(21, revalidated.GetProperty("totalCount").GetInt32());
            var currentAfter = Assert.IsType<string>(revalidated.GetProperty("next").GetString());

            // A synthetic loss of the previous slot invalidates the old page,
            // even with the current witness and snapshot otherwise unchanged.
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PreviousId, (Guid?)null).SetProperty(o => o.Previous, (byte[]?)null)));
            await RejectAfterCheckAsync(new { changesOnly = true, after = currentAfter });
            var lostBaseline = await SearchActionsAsync(card, changesOnly: true);
            Assert.False(lostBaseline.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, lostBaseline.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Empty(lostBaseline.GetProperty("rows").EnumerateArray());
            Assert.Equal(0, lostBaseline.GetProperty("totalCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, lostBaseline.GetProperty("next").ValueKind);

            await card.Observer.BeginAsync(card.Scope, default);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { changesOnly = true, after = currentAfter }), Conflict);
            Assert.Empty(card.Reads.Calls);
            using (var response = await card.Owner.Client.PostAsJsonAsync(path, new { changesOnly = true }))
            {
                Assert.Equal(OK, response.StatusCode);
                AssertPrivateEmployeeGrantResponse(response);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("comparison").ValueKind);
            }
            Assert.Empty(card.Reads.Calls);
            await card.Withdraw();
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { changesOnly = true, after = currentAfter }), NotFound);
            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { changesOnly = true }), NotFound);
            Assert.Empty(card.Reads.Calls);
            Assert.Equal(8, await card.Db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, initial: "[]", latest: ActionListing(21));

    [Fact]
    public Task EmployeeActionChangesOnlyReportsMissingBaselineWithoutReclassifyingRows() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var filtered = await SearchActionsAsync(card, changesOnly: true);
            Assert.False(filtered.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, filtered.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(0, filtered.GetProperty("totalCount").GetInt32());
            Assert.Empty(filtered.GetProperty("rows").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, filtered.GetProperty("next").ValueKind);
            var full = await ReadActionsAsync(card);
            Assert.False(full.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(21, full.GetProperty("totalCount").GetInt32());
            Assert.All(full.GetProperty("rows").EnumerateArray(), row => Assert.Equal("noBaseline", row.GetProperty("status").GetString()));
        }, initial: ActionListing(21));

    [Fact]
    public Task EmployeeActionChangesOnlyDistinguishesCompleteRemovalsFromDamagedEvidence() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var removed = await SearchActionsAsync(card, changesOnly: true);
            Assert.True(removed.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(1, removed.GetProperty("totalCount").GetInt32());
            Assert.Equal(1, removed.GetProperty("unfilteredTotalCount").GetInt32());
            var row = Assert.Single(removed.GetProperty("rows").EnumerateArray());
            Assert.Equal("removed", row.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("current").ValueKind);

            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Previous, new byte[] { 0x01 })));
            card.Reads.Calls.Clear();
            using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { changesOnly = true });
            Assert.Equal(OK, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("comparison").ValueKind);
            Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        }, latest: "[]");

    [Fact]
    public Task EmployeeActionSearchDistinguishesAnEmptyListFromUnavailableEvidence() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var page = await SearchActionsAsync(card, "nonexistent");
            Assert.Equal(0, page.GetProperty("unfilteredTotalCount").GetInt32());
            Assert.Equal(0, page.GetProperty("totalCount").GetInt32());
            Assert.Empty(page.GetProperty("rows").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);

            await card.Observer.BeginAsync(card.Scope, default);
            card.Reads.Calls.Clear();
            using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "nonexistent" });
            Assert.Equal(OK, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("comparison").ValueKind);
            Assert.Empty(card.Reads.Calls);
        }, initial: "[]");

    [Fact]
    public Task EmployeeActionSearchWithholdsRowsWhenAccessChangesDuringRead() =>
        AssertSearchWithdrawalDuringReadAsync(changesOnly: false);

    [Fact]
    public Task EmployeeActionChangesOnlyWithholdsRowsWhenAccessChangesDuringRead() =>
        AssertSearchWithdrawalDuringReadAsync(changesOnly: true);

    private static Task AssertSearchWithdrawalDuringReadAsync(bool changesOnly) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            card.Reads.LastWorker = async stamp =>
            {
                paused.SetResult();
                await resume.Task;
                return stamp;
            };
            object body = changesOnly ? new { query = "runbook", changesOnly } : new { query = "runbook" };
            var search = card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), body);
            try
            {
                Assert.Same(paused.Task, await Task.WhenAny(paused.Task, search).WaitAsync(TimeSpan.FromSeconds(10)));
                await card.Withdraw().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(search.IsCompleted);
                Assert.False(card.Reads.FirstBudget.IsCancellationRequested);
            }
            finally { resume.TrySetResult(); }
            using var response = await search;
            Assert.Equal(NotFound, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, initial: "[]", latest: ActionListing(21));

    [Fact]
    public Task EmployeeActionSearchDoesNotLogSearchText()
    {
        var log = new ConsentLog();
        const string query = "synthetic-query-for-logs-85eedb21";
        return WithEmployeeListStatusAsync(async card =>
        {
            var valid = await SearchActionsAsync(card, query);
            Assert.Equal(0, valid.GetProperty("totalCount").GetInt32());
            var filtered = await SearchActionsAsync(card, query, changesOnly: true);
            Assert.Equal(0, filtered.GetProperty("totalCount").GetInt32());
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                JsonContent.Create(new { query, unknown = true }), BadRequest);
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                new StringContent("{\"query\":\"" + query + "\"", Encoding.UTF8, "application/json"), BadRequest);

            Assert.True(log.Includes("Search logging control"));
            Assert.False(log.Includes(query), "Search text was logged.");
            var audits = await card.Db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview).ToListAsync();
            Assert.Equal(2, audits.Count);
            Assert.All(audits, audit => Assert.DoesNotContain(query, audit.DetailsJson));
        }, log: log);
    }

    [Fact]
    public Task EmployeeActionSearchKeepsSameNamedGrantsIndependent() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var first = await SearchActionsAsync(card, "runbook");
            Assert.Equal(21, first.GetProperty("totalCount").GetInt32());
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());

            var otherPath = ActionSearchPath(Assert.IsType<string>(card.OtherPath));
            card.Reads.Calls.Clear();
            using var response = await card.Owner.Client.PostAsJsonAsync(otherPath, new { query = "runbook" });
            Assert.Equal(OK, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var otherGrant = json.RootElement.GetProperty("grant");
            Assert.NotEqual(card.Scope.Pin.ActivationId, otherGrant.GetProperty("activationId").GetGuid());
            Assert.NotEqual(card.Scope.Pin.GrantId, otherGrant.GetProperty("grantId").GetString());
            Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("comparison").ValueKind);
            Assert.Empty(card.Reads.Calls);

            await AssertSearchRejectedAsync(card, otherPath, JsonContent.Create(new { query = "runbook", after }), Conflict);
            Assert.Empty(card.Reads.Calls);
            await AssertSearchRejectedAsync(card, otherPath.Replace(otherGrant.GetProperty("grantId").GetString()!, card.Scope.Pin.GrantId),
                JsonContent.Create(new { query = "runbook" }), NotFound);
            Assert.Empty(card.Reads.Calls);
            Assert.Equal(2, await card.Db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, initial: ActionListing(21), secondGrant: true);

    private static async Task AssertSearchRejectedAsync(EmployeeListCard card, string path, HttpContent content, HttpStatusCode status)
    {
        card.Reads.Calls.Clear();
        using (content)
        using (var response = await card.Owner.Client.PostAsync(path, content))
        {
            Assert.Equal(status, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
    }
}
