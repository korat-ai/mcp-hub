using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string ActionTitlesWideListing(bool previous) =>
        JsonSerializer.Serialize(Enumerable.Range(0, 21).Select(i => new
        {
            name = new string('漢', 254) + $"{i:D2}",
            title = new string(previous ? 'Я' : 'Ж', 160),
            annotations = new
            {
                title = new string(previous ? '日' : '語', 160),
                readOnlyHint = false,
                destructiveHint = true
            }
        }));

    [Fact]
    public Task EmployeeActionTitlesBoundActualEscapedPagesAndKeepContinuationsSeparate() =>
        WithEmployeeListStatusAsync(async card =>
        {
            // Legacy 20 positions continue to work even against a list containing two titles.
            var legacy = await ReadActionsAsync(card);
            Assert.Equal(20, legacy.GetProperty("rows").GetArrayLength());
            var legacyAfter = Assert.IsType<string>(legacy.GetProperty("next").GetString());
            Assert.Single((await ReadActionsAsync(card, legacyAfter)).GetProperty("rows").EnumerateArray());
            var legacySearch = await SearchActionsAsync(card, changesOnly: true);
            Assert.Equal(20, legacySearch.GetProperty("rows").GetArrayLength());
            var legacySearchAfter = Assert.IsType<string>(legacySearch.GetProperty("next").GetString());
            Assert.Single((await SearchActionsAsync(card, after: legacySearchAfter, changesOnly: true))
                .GetProperty("rows").EnumerateArray());

            string? extendedCursor = null;
            string? extendedSearchCursor = null;
            foreach (var search in new[] { false, true })
            {
                string? after = null;
                string? offsetTwenty = null;
                var names = new List<string?>();
                for (var offset = 0; offset < 21; offset += 10)
                {
                    var page = await ReadActionTitlesAsync(card, search: search, after: after, changesOnly: search);
                    Assert.True(page.GetProperty("hasBaseline").GetBoolean());
                    Assert.Equal(21, page.GetProperty("totalCount").GetInt32());
                    Assert.Equal(offset, page.GetProperty("offset").GetInt32());
                    var rows = page.GetProperty("rows");
                    Assert.Equal(Math.Min(10, 21 - offset), rows.GetArrayLength());
                    foreach (var row in rows.EnumerateArray())
                    {
                        names.Add(row.GetProperty("name").GetString());
                        Assert.Equal(256, names[^1]!.Length);
                        Assert.Equal("changed", row.GetProperty("status").GetString());
                        Assert.Equal(new string('Ж', 160), row.GetProperty("current").GetProperty("title").GetString());
                        Assert.Equal(new string('語', 160), row.GetProperty("current").GetProperty("annotationTitle").GetString());
                        Assert.Equal(new string('Я', 160), row.GetProperty("previous").GetProperty("title").GetString());
                        Assert.Equal(new string('日', 160), row.GetProperty("previous").GetProperty("annotationTitle").GetString());
                    }
                    after = page.GetProperty("next").GetString();
                    if (offset < 20) Assert.InRange(Assert.IsType<string>(after).Length, 1, 1024);
                    if (offset == 10) offsetTwenty = after;
                }
                Assert.Null(after);
                Assert.Equal(Enumerable.Range(0, 21).Select(i => new string('漢', 254) + $"{i:D2}"), names);

                // Offset 20 is valid in both views. Rejecting that cursor in the other
                // view proves it isn't just rejected because 10 isn't a legacy page boundary.
                if (search) extendedSearchCursor = offsetTwenty;
                else extendedCursor = offsetTwenty;
                var legacyCursor = search ? legacySearchAfter : legacyAfter;
                await AssertActionTitlesRejectedAsync(card, BadRequest, separateTitles: false,
                    search: search, after: Assert.IsType<string>(offsetTwenty), changesOnly: search);
                Assert.Empty(card.Reads.Calls);
                await AssertActionTitlesRejectedAsync(card, BadRequest,
                    search: search, after: legacyCursor, changesOnly: search);
                Assert.Empty(card.Reads.Calls);

                var stamp = card.Reads.Stamp;
                card.Reads.Stamp = stamp with { ChangeVersion = Guid.NewGuid() };
                await AssertActionTitlesRejectedAsync(card, Conflict,
                    search: search, after: offsetTwenty, changesOnly: search);
                Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
                card.Reads.Stamp = stamp;
            }

            await card.Withdraw();
            await AssertActionTitlesRejectedAsync(card, NotFound, after: Assert.IsType<string>(extendedCursor));
            Assert.Empty(card.Reads.Calls);
            await AssertActionTitlesRejectedAsync(card, NotFound, search: true,
                after: Assert.IsType<string>(extendedSearchCursor), changesOnly: true);
            Assert.Empty(card.Reads.Calls);
            await AssertActionTitlesAuditAsync(card, 10);
        }, initial: ActionTitlesWideListing(true), latest: ActionTitlesWideListing(false));

    private static string ActionTitlesSearchListing(bool previous)
    {
        var listing = JsonNode.Parse(ActionListing(MemberToolComparison.MaxPageSize + 1))!.AsArray();
        listing.Add(new JsonObject { ["name"] = "z_same", ["title"] = "Stable primary",
            ["annotations"] = new JsonObject { ["title"] = "secondary shared" } });
        for (var i = 0; i < 11; i++)
            listing.Add(new JsonObject { ["name"] = $"z_changed_{i:D2}", ["title"] = "Stable primary",
                ["annotations"] = new JsonObject { ["title"] = $"secondary shared {(previous ? "ancien" : "actual")} {i:D2}" } });
        listing.Add(new JsonObject { ["name"] = "z_hidden\u200b", ["title"] = "private-primary",
            ["annotations"] = new JsonObject { ["title"] = "private-secondary" } });
        listing.Add(new JsonObject { ["name"] = "z_suppressed", ["title"] = "private-title\u200b",
            ["annotations"] = new JsonObject { ["title"] = "private-annotation\u200b" },
            ["description"] = "private-description", ["inputSchema"] = new JsonObject { ["example"] = "private-schema" },
            ["x-info"] = "private-extension" });
        return listing.ToJsonString();
    }

    [Fact]
    public Task EmployeeActionTitlesSearchBothVersionsBeforePagingAndExcludeHiddenText() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var ordinary = await ReadActionTitlesAsync(card);
            const int union = MemberToolComparison.MaxPageSize + 15;
            Assert.Equal(union, ordinary.GetProperty("totalCount").GetInt32());
            Assert.DoesNotContain("z_changed", ordinary.GetRawText());

            var all = await ReadActionTitlesAsync(card, search: true, query: "secondary shared");
            Assert.Equal(12, all.GetProperty("totalCount").GetInt32());
            foreach (var term in new[] { "  SECONDARY SHARED ACTUAL 10  ", "secondary shared ancien 10" })
            {
                var match = await ReadActionTitlesAsync(card, search: true, query: term, changesOnly: true);
                Assert.Equal(1, match.GetProperty("totalCount").GetInt32());
                Assert.Equal(union, match.GetProperty("unfilteredTotalCount").GetInt32());
                var row = Assert.Single(match.GetProperty("rows").EnumerateArray());
                Assert.Equal("z_changed_10", row.GetProperty("name").GetString());
                Assert.Equal("changed", row.GetProperty("status").GetString());
                Assert.Equal(["titles", "annotations"], row.GetProperty("changes").EnumerateArray().Select(x => x.GetString()));
            }
            var first = await ReadActionTitlesAsync(card, search: true, query: "secondary shared", changesOnly: true);
            Assert.Equal(10, first.GetProperty("rows").GetArrayLength());
            Assert.Equal(11, first.GetProperty("totalCount").GetInt32());
            var next = await ReadActionTitlesAsync(card, search: true, query: "secondary shared",
                after: Assert.IsType<string>(first.GetProperty("next").GetString()), changesOnly: true);
            Assert.Equal(10, next.GetProperty("offset").GetInt32());
            Assert.Equal(11, next.GetProperty("totalCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, next.GetProperty("next").ValueKind);
            Assert.Equal(Enumerable.Range(0, 11).Select(i => $"z_changed_{i:D2}"),
                first.GetProperty("rows").EnumerateArray().Concat(next.GetProperty("rows").EnumerateArray())
                    .Select(row => row.GetProperty("name").GetString()));

            var legacy = await SearchActionsAsync(card, "secondary shared", changesOnly: true);
            Assert.Equal(0, legacy.GetProperty("totalCount").GetInt32());
            foreach (var term in new[] { "z_hidden", "private-" })
            {
                var empty = await ReadActionTitlesAsync(card, search: true, query: term);
                Assert.Equal(union, empty.GetProperty("unfilteredTotalCount").GetInt32());
                Assert.Equal(0, empty.GetProperty("totalCount").GetInt32());
                Assert.Empty(empty.GetProperty("rows").EnumerateArray());
            }
            await AssertActionTitlesAuditAsync(card, 9);
        }, initial: ActionTitlesSearchListing(true), latest: ActionTitlesSearchListing(false));
}
