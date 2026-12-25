using System.Net;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string PriorFieldListing = """
        [
          {"name":"invoice","annotations":{"title":"Previous receipt"},
           "inputSchema":{"type":"object","properties":{"account":{"type":"integer"}}},
           "outputSchema":{"properties":{"status":{},"receiptUrl":{}}}},
          {"name":"unlisted\u200b","inputSchema":{"properties":{"privateField":{}}}},
          {"name":"new_schema","outputSchema":{"$ref":"never_display"}},
          {"name":"removed","inputSchema":{"properties":{"privateField":{}}}}
        ]
        """;
    private const string LatestFieldListing = """
        [
          {"name":"invoice","title":"Invoice details",
           "inputSchema":{"type":"object","properties":{"account":{"type":"integer"},
             "costCenter":{"type":"string","examples":["never_display"],"default":"never_display"}},
             "required":["costCenter","account"],"additionalProperties":false},
           "outputSchema":{"properties":{"status":{"description":"never_display"}}}},
          {"name":"unlisted\u200b","inputSchema":{"properties":{"hiddenReplacement":{}}}},
          {"name":"new_schema","outputSchema":{"properties":{"privateField":{}}}},
          {"name":"added","outputSchema":{"properties":{"privateField":{}}}}
        ]
        """;

    [Fact]
    public Task EmployeeActionFieldsCompareBothSidesWithoutChangingSearchOrAudit() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var older = await ReadActionTitlesAsync(card);
            var legacy = await ReadActionsAsync(card);
            foreach (var old in new[] { older, legacy })
            {
                Assert.DoesNotContain("costCenter", old.GetRawText());
                Assert.DoesNotContain("inputFields", old.GetRawText());
                Assert.DoesNotContain("outputFields", old.GetRawText());
            }

            var page = await ReadActionTitlesAsync(card, fields: true);
            Assert.Equal(5, page.GetProperty("totalCount").GetInt32());
            foreach (var hidden in new[] { "never_display", "privateField", "hiddenReplacement", "additionalProperties" })
                Assert.DoesNotContain(hidden, page.GetRawText());
            var rows = page.GetProperty("rows").EnumerateArray().ToArray();
            var bill = Assert.Single(rows, r => r.GetProperty("name").ValueEquals("invoice"));
            Assert.True(bill.GetProperty("inputFields").GetProperty("otherChanges").GetBoolean());
            Assert.False(bill.GetProperty("outputFields").GetProperty("otherChanges").GetBoolean());
            AssertFieldItems(bill, "inputFields", ("account", false, true, false), ("costCenter", null, true, false));
            AssertFieldItems(bill, "outputFields", ("receiptUrl", false, null, false), ("status", false, false, true));
            var unknown = Assert.Single(rows, r => r.GetProperty("name").ValueEquals("new_schema"))
                .GetProperty("outputFields");
            AssertEmployeeGrantProperties(unknown, "unavailable");
            Assert.True(unknown.GetProperty("unavailable").GetBoolean());
            Assert.Single(rows, r => r.GetProperty("name").ValueKind == JsonValueKind.Null);

            // The old title still finds the action. The new field name cannot find it.
            var match = await ReadActionTitlesAsync(card, search: true, query: "previous receipt", changesOnly: true, fields: true);
            Assert.Equal(bill.GetRawText(), Assert.Single(match.GetProperty("rows").EnumerateArray()).GetRawText());
            var empty = await ReadActionTitlesAsync(card, search: true, query: "costCenter", fields: true);
            Assert.Empty(empty.GetProperty("rows").EnumerateArray());
            Assert.Equal(5, empty.GetProperty("unfilteredTotalCount").GetInt32());
            await AssertActionTitlesAuditAsync(card, 5);
        }, initial: PriorFieldListing, latest: LatestFieldListing);

    private static void AssertFieldItems(JsonElement row, string key,
        params (string Name, bool? Previous, bool? Current, bool Changed)[] items)
    {
        var summary = row.GetProperty(key);
        AssertEmployeeGrantProperties(summary, "items", "omittedCount", "otherChanges");
        Assert.Equal(0, summary.GetProperty("omittedCount").GetInt32());
        var actual = summary.GetProperty("items").EnumerateArray().Select(item =>
        {
            AssertEmployeeGrantProperties(item, "name", "previousRequired", "currentRequired", "definitionChanged");
            return (Assert.IsType<string>(item.GetProperty("name").GetString()),
                item.GetProperty("previousRequired").Deserialize<bool?>(),
                item.GetProperty("currentRequired").Deserialize<bool?>(),
                item.GetProperty("definitionChanged").GetBoolean());
        });
        Assert.Equal(items, actual);
    }

    [Fact]
    public Task EmployeeActionFieldsRequireUnambiguousHeadersAndTwoEligibleVersions() =>
        WithEmployeeListStatusAsync(async card =>
        {
            foreach (var search in new[] { false, true })
            {
                foreach (var headers in new[] { new[] { "2" }, new[] { "1, 1" }, new[] { "1", "1" } })
                    await RejectFieldsAsync(card, BadRequest, search, headers: headers);
                await RejectFieldsAsync(card, BadRequest, search, titles: false);
            }
            Assert.False(await card.Db.AuditEvents.AnyAsync(e => e.Action == AuditActions.EmployeeGrantReview));
            var first = await ReadActionTitlesAsync(card, fields: true);
            Assert.False(first.GetProperty("hasBaseline").GetBoolean());
            Assert.DoesNotContain("costCenter", first.GetRawText());
            Assert.All(first.GetProperty("rows").EnumerateArray(), r => Assert.Equal("noBaseline", r.GetProperty("status").GetString()));
            var filtered = await ReadActionTitlesAsync(card, search: true, changesOnly: true, fields: true);
            Assert.Empty(filtered.GetProperty("rows").EnumerateArray());
            await AssertActionTitlesAuditAsync(card, 2);
        }, initial: LatestFieldListing);

    private static async Task RejectFieldsAsync(EmployeeListCard card, HttpStatusCode status, bool search, string? after = null,
        string[]? headers = null, bool titles = true)
    {
        using var reply = await RequestActionTitlesAsync(card, separateTitles: titles, search: search,
            changesOnly: search, after: after, fieldHeaders: headers ?? ["1"]);
        Assert.Equal(status, reply.StatusCode);
        AssertPrivateEmployeeGrantResponse(reply);
        Assert.Empty(await reply.Content.ReadAsByteArrayAsync());
        if (status == Conflict) Assert.Equal(["observer", "worker", "observer", "worker"], card.Reads.Calls);
        else Assert.Empty(card.Reads.Calls);
    }

    private static string WideFieldListing(bool previous)
    {
        // Force full escaping for the names and both versions of both titles.
        var properties = Enumerable.Range(0, 4).ToDictionary(i => new string('漢', 31) + i,
            _ => new { type = previous ? "integer" : "string" });
        var schema = new { properties, required = previous ? Array.Empty<string>() : properties.Keys.ToArray() };
        return JsonSerializer.Serialize(Enumerable.Range(0, 11).Select(i => new
        {
            name = new string('漢', 254) + $"{i:D2}",
            title = new string(previous ? 'Я' : 'Ж', 160),
            annotations = new { title = new string(previous ? '日' : '語', 160) },
            inputSchema = schema, outputSchema = schema
        }));
    }

    [Fact]
    public Task EmployeeActionFieldsBoundEscapedPagesAndRejectReusedOrStalePositions() =>
        WithEmployeeListStatusAsync(async card =>
        {
            foreach (var search in new[] { false, true })
            {
                var titles = await ReadActionTitlesAsync(card, search: search, changesOnly: search);
                var page = await ReadActionTitlesAsync(card, search: search, changesOnly: search, fields: true);
                var rows = page.GetProperty("rows");
                Assert.Equal(10, rows.GetArrayLength());
                Assert.Equal(11, page.GetProperty("totalCount").GetInt32());
                foreach (var row in rows.EnumerateArray())
                foreach (var key in new[] { "inputFields", "outputFields" })
                {
                    var side = row.GetProperty(key);
                    Assert.Equal(1, side.GetProperty("omittedCount").GetInt32());
                    Assert.Equal(3, side.GetProperty("items").GetArrayLength());
                    Assert.All(side.GetProperty("items").EnumerateArray(), item =>
                        Assert.Equal(32, item.GetProperty("name").GetString()!.Length));
                }

                var after = Assert.IsType<string>(page.GetProperty("next").GetString());
                var next = await ReadActionTitlesAsync(card, search: search, changesOnly: search, after: after, fields: true);
                Assert.Equal(10, next.GetProperty("offset").GetInt32());
                Assert.Equal(new string('漢', 254) + "10", Assert.Single(next.GetProperty("rows").EnumerateArray()).GetProperty("name").GetString());
                Assert.Equal(JsonValueKind.Null, next.GetProperty("next").ValueKind);
                // Offset 10 is valid in either ten-row projection, so a bad cursor must be rejected independently.
                await RejectFieldsAsync(card, BadRequest, search, Assert.IsType<string>(titles.GetProperty("next").GetString()));
                await AssertActionTitlesRejectedAsync(card, BadRequest, search: search, after: after, changesOnly: search);
                Assert.Empty(card.Reads.Calls);
                var stamp = card.Reads.Stamp;
                card.Reads.Stamp = stamp with { ChangeVersion = Guid.NewGuid() };
                await RejectFieldsAsync(card, Conflict, search, after);
                card.Reads.Stamp = stamp;
            }
            await card.Withdraw();
            await RejectFieldsAsync(card, NotFound, false);
            await RejectFieldsAsync(card, NotFound, true);
            await AssertActionTitlesAuditAsync(card, 6);
        }, initial: WideFieldListing(true), latest: WideFieldListing(false));
}
