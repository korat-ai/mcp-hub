using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class EmployeeActionComparisonTests
{
    [Fact]
    public void ProjectsStatusesChangesAndOnlyPresentSources()
    {
        var baseline = Snapshot("""
            [{"name":"changed","title":"Original title","inputSchema":{"type":"object"},
              "outputSchema":{"type":"string"},"annotations":{"readOnlyHint":true,"destructiveHint":false},
              "description":"original description"},
             {"name":"gap"},{"name":"removed"},{"name":"same"}]
            """);
        var intermediate = Snapshot("""[{"name":"same"}]""", baseline);
        var current = Snapshot("""
            [{"name":"added"},{"name":"changed","title":"New title","inputSchema":{"type":"string"},
              "outputSchema":{"type":"number"},"annotations":{"readOnlyHint":false,"idempotentHint":true,
              "openWorldHint":false},"description":"new description"},
             {"name":"gap"},{"name":"same"}]
            """, intermediate);

        var page = Page(current, baseline);
        Assert.True(page.HasBaseline);
        Assert.Equal(5, page.TotalCount);
        Assert.Collection(page.Rows,
            row =>
            {
                Assert.Equal("added", row.Name);
                Assert.Equal("added", row.Status);
                Assert.NotNull(row.Current);
                Assert.Null(row.Previous);
                Assert.Empty(row.Changes);
            },
            row =>
            {
                Assert.Equal("changed", row.Name);
                Assert.Equal("changed", row.Status);
                Assert.Equal(new[] { "inputSchema", "outputSchema", "titles", "annotations", "other" }, row.Changes);
                Assert.Equal(new EmployeeActionSourceDto("New title", false, null, true, false), row.Current);
                Assert.Equal(new EmployeeActionSourceDto("Original title", true, false, null, null), row.Previous);
            },
            row =>
            {
                Assert.Equal("gap", row.Name);
                Assert.Equal("sameAfterGap", row.Status);
                Assert.NotNull(row.Current);
                Assert.NotNull(row.Previous);
                Assert.Empty(row.Changes);
            },
            row =>
            {
                Assert.Equal("removed", row.Name);
                Assert.Equal("removed", row.Status);
                Assert.Null(row.Current);
                Assert.NotNull(row.Previous);
                Assert.Empty(row.Changes);
            },
            row =>
            {
                Assert.Equal("same", row.Name);
                Assert.Equal("same", row.Status);
                Assert.NotNull(row.Current);
                Assert.NotNull(row.Previous);
                Assert.Empty(row.Changes);
            });

        var withoutBaseline = Page(current);
        Assert.False(withoutBaseline.HasBaseline);
        Assert.All(withoutBaseline.Rows, row =>
        {
            Assert.Equal("noBaseline", row.Status);
            Assert.Empty(row.Changes);
            Assert.NotNull(row.Current);
            Assert.Null(row.Previous);
        });

        var filtered = EmployeeActionComparisonDto.Create(current, baseline, 0, _ => "cursor", changesOnly: true);
        Assert.True(filtered.ChangesOnly);
        Assert.True(filtered.HasBaseline);
        Assert.Equal(5, filtered.UnfilteredTotalCount);
        Assert.Equal(3, filtered.TotalCount);
        Assert.Equal(new[] { "added", "changed", "removed" }, filtered.Rows.Select(row => row.Status));
        Assert.Equal(new[] { "added", "changed", "removed" }, filtered.Rows.Select(row => row.Name));
        Assert.Null(filtered.Next);
        Assert.Empty(EmployeeActionComparisonDto.Create(current, baseline, 0, _ => "cursor", "gap", true).Rows);
    }

    [Fact]
    public void DistinguishesEmptyBaselineFromNoBaseline()
    {
        var empty = Snapshot("[]");
        foreach (var baseline in new[] { null, empty })
        {
            var page = Page(empty, baseline);
            Assert.Equal(baseline is not null, page.HasBaseline);
            Assert.Equal(0, page.Offset);
            Assert.Equal(0, page.TotalCount);
            Assert.Empty(page.Rows);
            Assert.Null(page.Next);
        }

        var filled = Snapshot("""[{"name":"manual"}]""");
        Assert.Equal("added", Assert.Single(Page(filled, empty).Rows).Status);
        Assert.Equal("removed", Assert.Single(Page(empty, filled).Rows).Status);
        Assert.Throws<InvalidDataException>(() => Page(empty, offset: 20));

        var missing = EmployeeActionComparisonDto.Create(filled, null, 0, _ => "cursor", changesOnly: true);
        Assert.True(missing.ChangesOnly);
        Assert.False(missing.HasBaseline);
        Assert.Equal(1, missing.UnfilteredTotalCount);
        Assert.Equal(0, missing.TotalCount);
        Assert.Empty(missing.Rows);
        Assert.Null(missing.Next);

        var fromEmpty = EmployeeActionComparisonDto.Create(filled, empty, 0, _ => "cursor", changesOnly: true);
        Assert.True(fromEmpty.HasBaseline);
        Assert.Equal("added", Assert.Single(fromEmpty.Rows).Status);
        Assert.Equal(1, fromEmpty.UnfilteredTotalCount);
        Assert.Equal(1, fromEmpty.TotalCount);

        var emptyComparison = EmployeeActionComparisonDto.Create(empty, empty, 0, _ => "cursor", changesOnly: true);
        Assert.True(emptyComparison.HasBaseline);
        Assert.Equal(0, emptyComparison.UnfilteredTotalCount);
        Assert.Equal(0, emptyComparison.TotalCount);
        Assert.Empty(emptyComparison.Rows);

        var noChanges = EmployeeActionComparisonDto.Create(filled, filled, 0, _ => "cursor", changesOnly: true);
        Assert.True(noChanges.HasBaseline);
        Assert.Equal(1, noChanges.UnfilteredTotalCount);
        Assert.Equal(0, noChanges.TotalCount);
        Assert.Empty(noChanges.Rows);
    }

    [Fact]
    public void PagePositionsIncludeSuppressedNamesAndRejectInvalidOffsets()
    {
        var tools = new JsonArray();
        for (var i = 40; i >= 0; i--)
            tools.Add(new JsonObject { ["name"] = $"tool-{i:D2}" + (i == 19 ? "\u200b" : "") });

        var snapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(tools), null);
        var requested = new List<int>();
        string Continue(int offset)
        {
            requested.Add(offset);
            return $"cursor-{offset}";
        }

        var first = EmployeeActionComparisonDto.Create(snapshot, null, 0, Continue);
        var second = EmployeeActionComparisonDto.Create(snapshot, null, 20, Continue);
        var last = EmployeeActionComparisonDto.Create(snapshot, null, 40, Continue);
        Assert.All(new[] { first, second, last }, page => Assert.Equal(41, page.TotalCount));
        Assert.Equal(new[] { 0, 20, 40 }, new[] { first.Offset, second.Offset, last.Offset });
        Assert.Equal(20, first.Rows.Count);
        Assert.Equal(20, second.Rows.Count);
        Assert.Null(first.Rows[^1].Name);
        Assert.Equal("tool-20", second.Rows[0].Name);
        Assert.Equal("tool-40", Assert.Single(last.Rows).Name);
        Assert.Equal("cursor-20", first.Next);
        Assert.Equal("cursor-40", second.Next);
        Assert.Null(last.Next);
        Assert.Equal(new[] { 20, 40 }, requested);
        foreach (var offset in new[] { -20, -1, 1, 19, 21, 60, int.MaxValue })
            Assert.Throws<InvalidDataException>(() => Page(snapshot, offset: offset));
        Assert.Throws<InvalidDataException>(() => Page(Snapshot(
            new JsonArray(Enumerable.Range(0, 20)
                .Select(i => new JsonObject { ["name"] = $"tool-{i:D2}" }).ToArray()).ToJsonString()), offset: 20));
    }

    [Fact]
    public void LastPageOfMaximumUnionHasNoContinuation()
    {
        const int perSnapshot = 10_000;
        var previous = new JsonArray();
        var current = new JsonArray();
        for (var i = 0; i < perSnapshot; i++)
        {
            previous.Add(new JsonObject { ["name"] = $"tool-{i:D5}" });
            current.Add(new JsonObject { ["name"] = $"tool-{i + perSnapshot:D5}" });
        }

        var latestSnapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(current), null);
        var previousSnapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(previous), null);
        var lastPage = Page(latestSnapshot, previousSnapshot, offset: 19_980);
        Assert.Equal(20_000, lastPage.TotalCount);
        Assert.True(lastPage.HasBaseline);
        Assert.Equal(19_980, lastPage.Offset);
        Assert.Equal(20, lastPage.Rows.Count);
        Assert.Equal("tool-19980", lastPage.Rows[0].Name);
        Assert.Equal("tool-19999", lastPage.Rows[^1].Name);
        Assert.All(lastPage.Rows, row => Assert.Equal("added", row.Status));
        Assert.Null(lastPage.Next);
        Assert.Throws<InvalidDataException>(() => Page(latestSnapshot, previousSnapshot, offset: 20_000));

        var filtered = EmployeeActionComparisonDto.Create(latestSnapshot, previousSnapshot, 19_980, _ => "cursor", changesOnly: true);
        Assert.Equal(20_000, filtered.UnfilteredTotalCount);
        Assert.Equal(20_000, filtered.TotalCount);
        Assert.Equal(lastPage.Rows.Select(row => (row.Name, row.Status)), filtered.Rows.Select(row => (row.Name, row.Status)));
        Assert.Null(filtered.Next);
        Assert.Throws<InvalidDataException>(() =>
            EmployeeActionComparisonDto.Create(latestSnapshot, previousSnapshot, 20_000, _ => "cursor", changesOnly: true));
    }

    [Fact]
    public void AllowsOnlyExplicitDisplayFieldsWithoutDecodingOrCoercion()
    {
        var page = Page(Snapshot("""
            [{"name":"literal\\u202e","title":"&lt;title&gt;","description":"secret-description",
              "inputSchema":{"example":"secret-schema"},"outputSchema":{"example":"secret-output"},
              "annotations":{"title":"secret-secondary-title","extra":"secret-annotation",
                "readOnlyHint":true,"destructiveHint":false,"idempotentHint":"true","openWorldHint":{}},
              "extension":{"secret":"secret-extension"}},
             {"name":"secondary","annotations":{"title":"Fallback","readOnlyHint":0,"destructiveHint":[]}},
             {"name":"nested","title":{"text":"secret-nested"},"annotations":{"title":"secret-fallback"}},
             {"name":"null-title","title":null,"annotations":{"title":"secret-null-fallback"}},
             {"name":"bad-annotations","annotations":[{"title":"secret-array","readOnlyHint":true}]},
             {"name":"top-hints","readOnlyHint":true,"openWorldHint":false}]
            """));
        var literal = page.Rows.Single(row => row.Name == @"literal\u202e");
        Assert.Equal(new EmployeeActionSourceDto("&lt;title&gt;", true, false, null, null), literal.Current);
        var secondary = page.Rows.Single(row => row.Name == "secondary");
        Assert.Equal(new EmployeeActionSourceDto("Fallback", null, null, null, null), secondary.Current);
        foreach (var name in new[] { "nested", "null-title", "bad-annotations", "top-hints" })
            Assert.Equal(new EmployeeActionSourceDto(null, null, null, null, null),
                page.Rows.Single(row => row.Name == name).Current);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(page, options);
        Assert.DoesNotContain("secret-", json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(new[] { "hasBaseline", "next", "offset", "rows", "totalCount" },
            root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        foreach (var row in root.GetProperty("rows").EnumerateArray())
        {
            Assert.Equal(new[] { "changes", "current", "name", "previous", "status" },
                row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal(new[] { "destructiveHint", "idempotentHint", "openWorldHint", "readOnlyHint", "title" },
                row.GetProperty("current").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\u007f")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u202e")]
    [InlineData("\u2066")]
    [InlineData("\u200b")]
    [InlineData("\u034f")]
    [InlineData("\u115f")]
    [InlineData("\u3164")]
    [InlineData("\u2800")]
    [InlineData("\ufe0f")]
    [InlineData("\U000E0100")]
    [InlineData("\u00a0")]
    [InlineData("\ufffd")]
    public void UnsafeTextIsSuppressedWithoutLosingPositionsOrBooleanHints(string unsafeCharacter)
    {
        var snapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(new JsonArray(
            new JsonObject
            {
                ["name"] = "name" + unsafeCharacter,
                ["title"] = "private title",
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true }
            },
            new JsonObject
            {
                ["name"] = "safe",
                ["title"] = "title" + unsafeCharacter,
                ["annotations"] = new JsonObject { ["openWorldHint"] = false, ["title"] = "private fallback" }
            })), null);

        var page = Page(snapshot, snapshot);
        Assert.Equal(2, page.TotalCount);
        var hidden = page.Rows.Single(row => row.Name is null);
        Assert.Null(hidden.Current!.Title);
        Assert.Null(hidden.Previous!.Title);
        Assert.True(hidden.Current.ReadOnlyHint);
        Assert.True(hidden.Previous.ReadOnlyHint);
        var safe = page.Rows.Single(row => row.Name == "safe");
        Assert.Equal(new EmployeeActionSourceDto(null, null, null, null, false), safe.Current);
        Assert.Equal(safe.Current, safe.Previous);
    }

    [Fact]
    public void KeepsExactTextAtLimitsAndSuppressesOverLimitWithoutTruncation()
    {
        var exactName = new string('n', 254) + "😀";
        var exactTitle = new string('t', 158) + "😀";
        var snapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(new JsonArray(
            new JsonObject { ["name"] = exactName, ["title"] = exactTitle },
            new JsonObject { ["name"] = exactName + "x", ["title"] = "private title" },
            new JsonObject { ["name"] = "действие", ["title"] = exactTitle + "x" },
            new JsonObject { ["name"] = "e\u0301", ["title"] = "Read the guide" })), null);

        var page = Page(snapshot);
        Assert.Equal(exactTitle, page.Rows.Single(row => row.Name == exactName).Current!.Title);
        Assert.Null(page.Rows.Single(row => row.Name is null).Current!.Title);
        Assert.Null(page.Rows.Single(row => row.Name == "действие").Current!.Title);
        Assert.Contains(page.Rows, row => row.Name == "e\u0301" && row.Current!.Title == "Read the guide");
    }

    [Fact]
    public void DiagnosticsOmitAllSourceTextAndContinuation()
    {
        var row = Assert.Single(Page(Snapshot("""[{"name":"private-name","title":"private-title"}]""")).Rows);
        var page = new EmployeeActionComparisonDto(0, 21, false, new[] { row }, "private-token");
        foreach (var diagnostic in new[] { page.ToString(), row.ToString(), row.Current!.ToString() })
            Assert.DoesNotContain("private-", diagnostic);
    }

    [Fact]
    public void ComparisonFailureAfterFirstPageDoesNotProducePartialResultOrCursor()
    {
        var earlier = new JsonArray(Enumerable.Range(0, 20)
            .Select(i => new JsonObject { ["name"] = $"tool-{i:D2}" }).ToArray());
        earlier.Add(JsonNode.Parse("""{"name":"z","title":"first","extra":{"n":1e100000000000}}"""));
        var baseline = Snapshot(earlier.ToJsonString());
        var changed = Snapshot(earlier.ToJsonString().Replace("first", "second"), baseline);
        Assert.Throws<InvalidOperationException>(() =>
            EmployeeActionComparisonDto.Create(changed, baseline, 0, _ => throw new Exception("Unexpected continuation.")));
        Assert.Throws<InvalidOperationException>(() =>
            EmployeeActionComparisonDto.Create(changed, baseline, 0, _ => throw new Exception("Unexpected continuation."), changesOnly: true));
    }

    private static EmployeeActionComparisonDto Page(MemberToolSnapshot current, MemberToolSnapshot? previous = null,
        int offset = 0) => EmployeeActionComparisonDto.Create(current, previous, offset, _ => "cursor");

    private static MemberToolSnapshot Snapshot(string json, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);
}
