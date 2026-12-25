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

        var extendedLast = Page(latestSnapshot, previousSnapshot, offset: 19_990, separateTitles: true);
        Assert.Equal(20_000, extendedLast.TotalCount);
        Assert.Equal(19_990, extendedLast.Offset);
        Assert.Equal(10, extendedLast.Rows.Count);
        Assert.Equal("tool-19990", extendedLast.Rows[0].Name);
        Assert.Equal("tool-19999", extendedLast.Rows[^1].Name);
        Assert.Null(extendedLast.Next);
        Assert.Throws<InvalidDataException>(() => Page(latestSnapshot, previousSnapshot, offset: 20_000, separateTitles: true));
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

    [Fact]
    public void SeparateTitlesWireShapeIncludesBothNullableTitlesAndMetadata()
    {
        var baseline = Snapshot("""
            [{"name":"changed","title":"old tool title","annotations":{"title":"old annotation title"}},
             {"name":"removed","title":"previous only"}]
            """);
        var current = Snapshot("""
            [{"name":"changed","title":"new tool title","annotations":{"title":"new annotation title",
                "readOnlyHint":true,"destructiveHint":false,"idempotentHint":true,"openWorldHint":false}},
             {"name":"added"}]
            """, baseline);
        var page = Page(current, baseline, separateTitles: true);
        var json = JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web);
        Assert.Equal(new[] { "callScope", "hasBaseline", "hintPolicy", "next", "offset", "projection", "rows", "totalCount" },
            json.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("separateTitles", json.GetProperty("projection").GetString());
        Assert.Equal("service", json.GetProperty("callScope").GetString());
        Assert.Equal("asReported", json.GetProperty("hintPolicy").GetString());
        var rows = json.GetProperty("rows");
        var added = rows[0];
        var changed = rows[1];
        var removed = rows[2];
        Assert.Equal(JsonValueKind.Null, added.GetProperty("previous").ValueKind);
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("current").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.GetProperty("current").GetProperty("title").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.GetProperty("current").GetProperty("annotationTitle").ValueKind);
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("previous").GetProperty("annotationTitle").ValueKind);
        Assert.Equal("new tool title", changed.GetProperty("current").GetProperty("title").GetString());
        Assert.Equal("new annotation title", changed.GetProperty("current").GetProperty("annotationTitle").GetString());
        Assert.Equal("old tool title", changed.GetProperty("previous").GetProperty("title").GetString());
        Assert.Equal("old annotation title", changed.GetProperty("previous").GetProperty("annotationTitle").GetString());
        var currentSource = changed.GetProperty("current");
        Assert.True(currentSource.GetProperty("readOnlyHint").GetBoolean());
        Assert.False(currentSource.GetProperty("destructiveHint").GetBoolean());
        Assert.True(currentSource.GetProperty("idempotentHint").GetBoolean());
        Assert.False(currentSource.GetProperty("openWorldHint").GetBoolean());
        foreach (var row in rows.EnumerateArray())
        {
            Assert.Equal(new[] { "changes", "current", "name", "previous", "status" },
                row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            foreach (var source in new[] { row.GetProperty("current"), row.GetProperty("previous") })
            {
                if (source.ValueKind == JsonValueKind.Null) continue;
                Assert.Equal(new[] { "annotationTitle", "destructiveHint", "idempotentHint", "openWorldHint", "readOnlyHint", "title" },
                    source.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            }
        }

        var empty = Snapshot("[]");
        foreach (var emptyPage in new[] { Page(empty, separateTitles: true),
                     EmployeeActionComparisonDto.Create(current, baseline, 0, _ => "cursor", "no-match", separateTitles: true) })
        {
            var emptyJson = JsonSerializer.SerializeToElement(emptyPage, JsonSerializerOptions.Web);
            Assert.Equal("separateTitles", emptyJson.GetProperty("projection").GetString());
            Assert.Equal("service", emptyJson.GetProperty("callScope").GetString());
            Assert.Equal("asReported", emptyJson.GetProperty("hintPolicy").GetString());
            Assert.Equal(0, emptyJson.GetProperty("rows").GetArrayLength());
        }
    }

    [Fact]
    public void SeparateTitlesValidateIndependentlyAndLegacyKeepsOriginalPrecedence()
    {
        var snapshot = Snapshot("""
            [{"name":"both","title":"visible top","annotations":{"title":"visible annotation"}},
             {"name":"missing","annotations":{"title":"fallback legacy"}},
             {"name":"null-top","title":null,"annotations":{"title":"valid after null"}},
             {"name":"wrong-top","title":{},"annotations":{"title":"valid after object"}},
             {"name":"unsafe-top","title":"hidden unsafe top\u202e","annotations":{"title":"valid after unsafe"}},
             {"name":"unsafe-annotation","title":"valid before unsafe","annotations":{"title":"hidden unsafe annotation\u200b"}},
             {"name":"wrong-annotation","title":"valid before object","annotations":{"title":[]}},
             {"name":"suppressed\u200b","title":"hidden name top","annotations":{"title":"hidden name annotation","readOnlyHint":true}},
             {"name":"null-annotation","title":"valid before null","annotations":{"title":null}}]
            """);
        var legacy = Page(snapshot);
        var extended = Page(snapshot, separateTitles: true);
        Assert.Collection(extended.Rows.Select(row => Assert.IsType<EmployeeActionSeparateTitlesSourceDto>(row.Current)),
            source => Assert.Equal(("visible top", "visible annotation"), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal((null, "fallback legacy"), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal(("valid before null", null), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal((null, "valid after null"), (source.Title, source.AnnotationTitle)),
            source =>
            {
                Assert.Null(source.Title);
                Assert.Null(source.AnnotationTitle);
                Assert.True(source.ReadOnlyHint);
            },
            source => Assert.Equal(("valid before unsafe", null), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal((null, "valid after unsafe"), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal(("valid before object", null), (source.Title, source.AnnotationTitle)),
            source => Assert.Equal((null, "valid after object"), (source.Title, source.AnnotationTitle)));
        Assert.Equal(new[] { "visible top", "fallback legacy", "valid before null", null, null,
            "valid before unsafe", null, "valid before object", null }, legacy.Rows.Select(row => row.Current!.Title));
        Assert.DoesNotContain("annotationTitle", JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web));
        Assert.DoesNotContain("hidden", JsonSerializer.Serialize(extended, JsonSerializerOptions.Web));
        foreach (var row in extended.Rows)
            Assert.DoesNotContain("visible annotation", row.Current!.ToString());
    }

    [Fact]
    public void SeparateTitlesKeepExactUnicodeLimitsAndSuppressEachOverLimitField()
    {
        var exactTitle = new string('t', 158) + "😀";
        var exactAnnotation = new string('a', 158) + "😀";
        var snapshot = Snapshot(new JsonArray(
            new JsonObject { ["name"] = "exact", ["title"] = exactTitle,
                ["annotations"] = new JsonObject { ["title"] = exactAnnotation } },
            new JsonObject { ["name"] = "top-over-limit", ["title"] = "secret" + exactTitle,
                ["annotations"] = new JsonObject { ["title"] = exactAnnotation } },
            new JsonObject { ["name"] = "annotation-over-limit", ["title"] = exactTitle,
                ["annotations"] = new JsonObject { ["title"] = "secret" + exactAnnotation } }).ToJsonString());
        var page = Page(snapshot, separateTitles: true);
        var exact = Assert.IsType<EmployeeActionSeparateTitlesSourceDto>(page.Rows.Single(row => row.Name == "exact").Current);
        Assert.Equal(exactTitle, exact.Title);
        Assert.Equal(exactAnnotation, exact.AnnotationTitle);
        var top = Assert.IsType<EmployeeActionSeparateTitlesSourceDto>(page.Rows.Single(row => row.Name == "top-over-limit").Current);
        Assert.Null(top.Title);
        Assert.Equal(exactAnnotation, top.AnnotationTitle);
        var annotation = Assert.IsType<EmployeeActionSeparateTitlesSourceDto>(page.Rows.Single(row => row.Name == "annotation-over-limit").Current);
        Assert.Equal(exactTitle, annotation.Title);
        Assert.Null(annotation.AnnotationTitle);
        Assert.Empty(EmployeeActionComparisonDto.Create(snapshot, null, 0, _ => "cursor", "secret", separateTitles: true).Rows);
        Assert.Null(Page(snapshot).Rows.Single(row => row.Name == "top-over-limit").Current!.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SearchesOnlyTitlesVisibleInThatProjectionAndPreservesChangesFilter(bool separateTitles)
    {
        var baseline = Snapshot("""
            [{"name":"removed","title":"old top","annotations":{"title":"old secondary"}},
             {"name":"changed","title":"before","annotations":{"title":"before secondary"}},
             {"name":"same","title":"common text","annotations":{"title":"same secondary"}}]
            """);
        var current = Snapshot("""
            [{"name":"added","title":"current top","annotations":{"title":"new secondary"},"description":"hidden description"},
             {"name":"changed","title":"common text","annotations":{"title":"after secondary"}},
             {"name":"fallback","annotations":{"title":"fallback label"}},
             {"name":"invalid-top","title":"hidden unsafe\u200b","annotations":{"title":"safe sibling"}},
             {"name":"invalid-annotation","title":"safe primary","annotations":{"title":"hidden annotation\u202e"}},
             {"name":"hidden routing\u200b","title":"hidden top","annotations":{"title":"hidden for both"}},
             {"name":"same","title":"common text","annotations":{"title":"same secondary"}}]
            """, baseline);
        string?[] Match(string query, bool changesOnly = false) => EmployeeActionComparisonDto.Create(current, baseline, 0,
            _ => "cursor", query, changesOnly, separateTitles).Rows.Select(row => row.Name).ToArray();
        Assert.Equal(new[] { "added" }, Match("CURRENT TOP"));
        Assert.Equal(new[] { "removed" }, Match("old top"));
        Assert.Equal(new[] { "fallback" }, Match("fallback label"));
        Assert.Equal(new[] { "invalid-annotation" }, Match("safe primary"));
        Assert.Equal(new[] { "changed", "same" }, Match("common text"));
        Assert.Equal(new[] { "changed" }, Match("common text", changesOnly: true));
        Assert.Equal(new[] { "changed" }, Match("changed"));
        Assert.Empty(Match("hidden"));
        Assert.Equal(separateTitles ? new[] { "added" } : Array.Empty<string>(), Match("new secondary"));
        Assert.Equal(separateTitles ? new[] { "removed" } : Array.Empty<string>(), Match("old secondary"));
        Assert.Equal(separateTitles ? new[] { "changed" } : Array.Empty<string>(), Match("before secondary"));
        Assert.Equal(separateTitles ? new[] { "invalid-top" } : Array.Empty<string>(), Match("safe sibling"));
        Assert.Empty(Match("same secondary", changesOnly: true));
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 10)]
    public void PositionAndSearchPageBoundariesDependOnTheProjection(bool separateTitles, int pageSize)
    {
        var snapshot = Snapshot(new JsonArray(Enumerable.Range(0, 21).Select(i => new JsonObject
        {
            ["name"] = $"tool-{i:D2}", ["title"] = "matched title"
        }).ToArray()).ToJsonString());
        foreach (var query in new[] { null, "matched" })
        {
            var offsets = new List<int>();
            EmployeeActionComparisonDto Read(int offset) => EmployeeActionComparisonDto.Create(snapshot, null, offset,
                position => { offsets.Add(position); return $"cursor-{position}"; }, query, separateTitles: separateTitles);
            var expectedNames = Enumerable.Range(0, 21).Select(i => $"tool-{i:D2}").ToArray();
            var names = new List<string?>();
            for (var offset = 0; offset <= 20; offset += pageSize)
            {
                var page = Read(offset);
                Assert.Equal(offset, page.Offset);
                Assert.Equal(21, page.TotalCount);
                Assert.Equal(offset == 20 ? null : $"cursor-{offset + pageSize}", page.Next);
                Assert.Equal(Math.Min(pageSize, 21 - offset), page.Rows.Count);
                names.AddRange(page.Rows.Select(row => row.Name));
            }
            Assert.Equal(expectedNames, names);
            Assert.Equal(Enumerable.Range(1, 20 / pageSize).Select(i => i * pageSize), offsets);
            Assert.Throws<InvalidDataException>(() => Read(-pageSize));
            Assert.Throws<InvalidDataException>(() => Read(pageSize - 1));
            Assert.Throws<InvalidDataException>(() => Read(20 + pageSize));
        }
    }

    private static EmployeeActionComparisonDto Page(MemberToolSnapshot current, MemberToolSnapshot? previous = null,
        int offset = 0, bool separateTitles = false) =>
        EmployeeActionComparisonDto.Create(current, previous, offset, _ => "cursor", separateTitles: separateTitles);

    private static MemberToolSnapshot Snapshot(string json, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);
}
