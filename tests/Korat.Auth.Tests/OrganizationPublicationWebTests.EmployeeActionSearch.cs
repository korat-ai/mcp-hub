using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string ActionSearchPath(string detail) =>
        detail.Replace("?accountId=", "/actions/search?accountId=", StringComparison.Ordinal);

    private static async Task<JsonElement> SearchActionsAsync(EmployeeListCard card, string query, string? after = null)
    {
        card.Reads.Calls.Clear();
        using var response = await card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query, after });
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
        AssertEmployeeGrantProperties(page, "offset", "totalCount", "unfilteredTotalCount", "hasBaseline", "rows", "next");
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
                "{\"query\":\"runbook\",\"after\":null,\"after\":null}"
            })
                await AssertSearchRejectedAsync(card, path, new StringContent(body, Encoding.UTF8, "application/json"), BadRequest);

            await AssertSearchRejectedAsync(card, path, JsonContent.Create(new { query = new string('x', 257) }), BadRequest);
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
            var search = card.Owner.Client.PostAsJsonAsync(ActionSearchPath(card.Path), new { query = "runbook" });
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
        }, initial: ActionListing(21));

    [Fact]
    public Task EmployeeActionSearchDoesNotLogSearchText()
    {
        var log = new ConsentLog();
        const string query = "synthetic-query-for-logs-85eedb21";
        return WithEmployeeListStatusAsync(async card =>
        {
            var valid = await SearchActionsAsync(card, query);
            Assert.Equal(0, valid.GetProperty("totalCount").GetInt32());
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                JsonContent.Create(new { query, unknown = true }), BadRequest);
            await AssertSearchRejectedAsync(card, ActionSearchPath(card.Path),
                new StringContent("{\"query\":\"" + query + "\"", Encoding.UTF8, "application/json"), BadRequest);

            Assert.True(log.Includes("Search logging control"));
            Assert.False(log.Includes(query), "Search text was logged.");
            var audit = await card.Db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.EmployeeGrantReview);
            Assert.DoesNotContain(query, audit.DetailsJson);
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
