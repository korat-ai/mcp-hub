using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string ActionPath(string detail) => detail.Replace("?accountId=", "/actions?accountId=", StringComparison.Ordinal);

    private static async Task<JsonElement> ReadActionsAsync(EmployeeListCard card, string? after = null,
        string status = "verified", bool live = true)
    {
        card.Reads.Calls.Clear();
        var path = ActionPath(card.Path) + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
        using var response = await card.Owner.Client.GetAsync(path);
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.InRange(bytes.Length, 1, EmployeeActionRequest.MaxBytes);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList", "comparison");
        AssertEmployeeGrantEnvelope(root, card.Owner, card.Clock);
        AssertEmployeeGrantCardProperties(root.GetProperty("grant"));
        Assert.Equal(card.Scope.Pin.GrantId, root.GetProperty("grant").GetProperty("grantId").GetString());
        Assert.Equal(card.Scope.Pin.ActivationId, root.GetProperty("grant").GetProperty("activationId").GetGuid());
        var evidence = root.GetProperty("actionList");
        AssertEmployeeGrantProperties(evidence, "status", "lastCompletedAt");
        Assert.Equal(status, evidence.GetProperty("status").GetString());
        Assert.Equal(card.CompletedAt, evidence.GetProperty("lastCompletedAt").GetDateTimeOffset());
        if (live) Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        else Assert.Empty(card.Reads.Calls);
        var page = root.GetProperty("comparison");
        if (status == "verified") AssertEmployeeGrantProperties(page, "offset", "totalCount", "hasBaseline", "rows", "next");
        else Assert.Equal(JsonValueKind.Null, page.ValueKind);
        return page.Clone();
    }

    [Fact]
    public Task EmployeeActionsExposeOnlyTheComparedFieldsAndAuditTheDisclosure() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var page = await ReadActionsAsync(card);
            Assert.True(page.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);
            Assert.DoesNotContain("not_for_display", page.GetRawText());
            Assert.Collection(page.GetProperty("rows").EnumerateArray(),
                added => Assert.Equal("added", added.GetProperty("status").GetString()),
                changed =>
                {
                    AssertEmployeeGrantProperties(changed, "name", "status", "changes", "current", "previous");
                    Assert.Equal("get_runbook", changed.GetProperty("name").GetString());
                    Assert.Equal("changed", changed.GetProperty("status").GetString());
                    Assert.Equal(["outputSchema", "titles", "annotations", "other"],
                        changed.GetProperty("changes").EnumerateArray().Select(x => x.GetString()));
                    var current = changed.GetProperty("current");
                    AssertEmployeeGrantProperties(current, "title", "readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint");
                    Assert.Equal("Release guide", current.GetProperty("title").GetString());
                    Assert.Equal("Manual", changed.GetProperty("previous").GetProperty("title").GetString());
                    Assert.True(current.GetProperty("readOnlyHint").GetBoolean());
                    Assert.Equal(JsonValueKind.Null, current.GetProperty("destructiveHint").ValueKind);
                },
                removed => Assert.Equal("removed", removed.GetProperty("status").GetString()));

            var audit = await card.Db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.EmployeeGrantReview);
            using var detail = JsonDocument.Parse(audit.DetailsJson!);
            AssertEmployeeGrantProperties(detail.RootElement, "organizationId", "activationIds", "actionListStatus", "comparisonStatus");
            Assert.Equal("available", detail.RootElement.GetProperty("comparisonStatus").GetString());
            Assert.Equal("verified", detail.RootElement.GetProperty("actionListStatus").GetString());
            Assert.Equal(card.Scope.Pin.ActivationId, Assert.Single(detail.RootElement.GetProperty("activationIds").EnumerateArray()).GetGuid());
            Assert.DoesNotContain("get_runbook", audit.DetailsJson);
        }, initial: """[{"name":"retired"},{"name":"get_runbook","title":"Manual","outputSchema":{"type":"object"}}]""",
           latest: """
            [{"name":"added"},{"name":"get_runbook","title":"Release guide","outputSchema":{"examples":["not_for_display"]},
              "annotations":{"readOnlyHint":true,"destructiveHint":"not_for_display"},"x-private":"not_for_display"}]
            """);

    private static string ActionListing(int count) =>
        JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new { name = $"runbook_{i:D3}" }));

    [Fact]
    public Task EmployeeActionsBoundTheEntireEscapedResponse() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var first = await ReadActionsAsync(card);
            Assert.Equal(20, first.GetProperty("rows").GetArrayLength());
            Assert.Equal(21, first.GetProperty("totalCount").GetInt32());
            var next = Assert.IsType<string>(first.GetProperty("next").GetString());
            var last = await ReadActionsAsync(card, next);
            Assert.Single(last.GetProperty("rows").EnumerateArray());
            foreach (var row in first.GetProperty("rows").EnumerateArray().Concat(last.GetProperty("rows").EnumerateArray()))
            {
                Assert.Equal(256, row.GetProperty("name").GetString()!.Length);
                Assert.Equal(160, row.GetProperty("current").GetProperty("title").GetString()!.Length);
                Assert.Equal(160, row.GetProperty("previous").GetProperty("title").GetString()!.Length);
            }

            var filtered = await SearchActionsAsync(card, changesOnly: true);
            Assert.Equal(20, filtered.GetProperty("rows").GetArrayLength());
            Assert.Equal(21, filtered.GetProperty("totalCount").GetInt32());
            Assert.Equal(21, filtered.GetProperty("unfilteredTotalCount").GetInt32());
            var filteredLast = await SearchActionsAsync(card, after: filtered.GetProperty("next").GetString(), changesOnly: true);
            Assert.Single(filteredLast.GetProperty("rows").EnumerateArray());
        }, initial: WideListing('Я'), latest: WideListing('Ж'));

    private static string WideListing(char letter) =>
        JsonSerializer.Serialize(Enumerable.Range(0, 21).Select(i => new
        {
            name = new string('д', 254) + $"{i:D2}", title = new string(letter, 160),
            inputSchema = new { label = letter }, outputSchema = new { label = letter },
            annotations = new { readOnlyHint = letter == 'Я' }, description = letter
        }));

    [Fact]
    public void EmployeeActionsRejectOversizedResponsesEvenWhenUtf16TextFits()
    {
        var grant = new EmployeeGrantDto(Guid.NewGuid(), "grant", Guid.NewGuid(), "employee", "client", "app",
            Guid.NewGuid(), "org", "space", "space", "server", new string('Я', 18_000), Guid.NewGuid(),
            Guid.NewGuid(), "anonymousHttp", DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);
        var rejection = Assert.Throws<SharingRejected>(() => EmployeeActionRequest.Serialize(
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, grant, new("unconfirmed", null), null));
        Assert.Equal(SharingFailure.Busy, rejection.Reason);
    }

    [Fact]
    public Task EmployeeActionsRecheckEachPageAndRejectStaleVersionsAndWithdrawal() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var first = await ReadActionsAsync(card);
            Assert.False(first.GetProperty("hasBaseline").GetBoolean());
            Assert.Equal(0, first.GetProperty("offset").GetInt32());
            Assert.Equal(21, first.GetProperty("totalCount").GetInt32());
            Assert.Equal(20, first.GetProperty("rows").GetArrayLength());
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());
            Assert.InRange(after.Length, 1, 1024);
            var next = await ReadActionsAsync(card, after);
            Assert.Equal(20, next.GetProperty("offset").GetInt32());
            var last = Assert.Single(next.GetProperty("rows").EnumerateArray());
            Assert.Equal("runbook_020", last.GetProperty("name").GetString());
            Assert.Equal("noBaseline", last.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, next.GetProperty("next").ValueKind);

            var url = ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(after);
            card.Reads.Calls.Clear();
            var original = card.Reads.Stamp;
            card.Reads.Stamp = original with { ChangeVersion = Guid.NewGuid() };
            await AssertNoActionPageAsync(card, url, Conflict);
            Assert.Equal(4, card.Reads.Calls.Count);
            card.Reads.Stamp = original;

            // An identical listing gets a new attempt but keeps its snapshot ID.
            // The old page must never resume against that new observation.
            var pending = await card.Observer.BeginAsync(card.Scope, default);
            var completed = await card.Observer.CompleteAsync(card.Scope, pending.Revision,
                ObserveDefinitions(ActionListing(21)), default);
            Assert.Equal(card.Reads.Key.SnapshotId, completed.SnapshotId);
            var record = await card.Db.Set<MemberToolObservation>().AsNoTracking().SingleAsync();
            card.Clock.Now = record.LastCompletedAt!.Value.AddSeconds(1);
            card.Reads.Key = card.Reads.Key with { Revision = completed.Revision };
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, url, Conflict);
            Assert.Equal(4, card.Reads.Calls.Count);
            await card.Withdraw();
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, url, NotFound);
            Assert.Empty(card.Reads.Calls);
            Assert.Equal(2, await card.Db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, initial: ActionListing(21));

    [Fact]
    public Task EmployeeActionsRejectPageWhenPreviousContentChangesUnderTheSameId() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var first = await ReadActionsAsync(card);
            var after = Assert.IsType<string>(first.GetProperty("next").GetString());
            var updated = MemberToolSnapshot.Create(ObserveDefinitions("""[{"name":"different"}]"""), null).Encode();
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Previous, updated)));
            card.Reads.Calls.Clear();
            await AssertNoActionPageAsync(card, ActionPath(card.Path) + "&after=" + Uri.EscapeDataString(after), Conflict);
            Assert.Equal(4, card.Reads.Calls.Count);
            Assert.Equal(1, await card.Db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, latest: ActionListing(21));

    [Fact]
    public Task EmployeeActionsDistinguishCompleteRemovalFromUnreadableHistory() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var page = await ReadActionsAsync(card);
            var row = Assert.Single(page.GetProperty("rows").EnumerateArray());
            Assert.Equal("removed", row.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("current").ValueKind);
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Previous, new byte[] { 0x01 })));
            await ReadActionsAsync(card, status: "unconfirmed");
            var details = await card.Db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview)
                .OrderBy(e => e.Seq).Select(e => e.DetailsJson).ToArrayAsync();
            Assert.Equal(2, details.Length);
            using var audit = JsonDocument.Parse(details[1]!);
            Assert.Equal("unavailable", audit.RootElement.GetProperty("comparisonStatus").GetString());
        }, latest: "[]");

    [Fact]
    public Task EmployeeActionsNeverListDuringAnInterruptedRead() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var actions = card with { Path = ActionPath(card.Path) };
            using var response = await actions.WhileSuspendedAsync(async () =>
            {
                var pending = await card.Observer.BeginAsync(card.Scope, default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
            });
            Assert.Equal(OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionList").GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("comparison").ValueKind);
            await ReadActionsAsync(card, status: "unconfirmed", live: false);
        });

    [Fact]
    public Task EmployeeActionsWithholdAllRowsWhenOwnerLosesAccessDuringTheCheck() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var actions = card with { Path = ActionPath(card.Path) };
            using var response = await actions.WhileSuspendedAsync(card.Withdraw);
            Assert.Equal(NotFound, response.StatusCode);
            AssertPrivateEmployeeGrantResponse(response);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        });

    [Fact]
    public Task EmployeeActionsRequireTheOriginalAccountAndServerSelectedEvidence() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var path = ActionPath(card.Path);
            await AssertNoActionPageAsync(card, path.Replace(card.Owner.Id.ToString("D"), Guid.NewGuid().ToString("D")), Conflict);
            foreach (var suffix in new[] { "&revision=1", "&after=", "&after=invalid", "&after=x&after=x", "&after=" + new string('x', 1025) })
                await AssertNoActionPageAsync(card, path + suffix, BadRequest);
            await AssertNoActionPageAsync(card, card.Path + "&after=invalid", BadRequest);
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            await ReadActionsAsync(card, status: "observed", live: false);
        }, stream: false);

    private static async Task AssertNoActionPageAsync(EmployeeListCard card, string path, System.Net.HttpStatusCode code)
    {
        using var response = await card.Owner.Client.GetAsync(path);
        Assert.Equal(code, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }
}
