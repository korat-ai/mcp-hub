using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberToolComparisonTests
{
    [Fact]
    public void MissingBaselineAndCompleteEmptySnapshotsHaveDifferentMeaning()
    {
        var nonempty = Snapshot("""[{"name":"manual"}]""");
        var empty = Snapshot("[]");

        var noBaseline = new MemberToolComparison(nonempty, null).GetPage(10);
        Assert.False(noBaseline.HasBaseline);
        Assert.Equal(1, noBaseline.TotalCount);
        var unclassified = Assert.Single(noBaseline.Rows);
        Assert.Equal("manual", unclassified.Name);
        Assert.Equal(MemberToolComparisonStatus.NoBaseline, unclassified.Status);
        Assert.Equal(MemberToolDefinitionChanges.None, unclassified.Changes);
        Assert.Null(unclassified.BaselineHints);
        Assert.Null(noBaseline.Next);

        var fromEmpty = new MemberToolComparison(nonempty, empty).GetPage(10);
        Assert.True(fromEmpty.HasBaseline);
        Assert.Equal(MemberToolComparisonStatus.Added, Assert.Single(fromEmpty.Rows).Status);
        var toEmpty = new MemberToolComparison(empty, nonempty).GetPage(10);
        Assert.True(toEmpty.HasBaseline);
        var removed = Assert.Single(toEmpty.Rows);
        Assert.Equal(MemberToolComparisonStatus.Removed, removed.Status);
        Assert.Null(removed.CurrentHints);

        var emptyWithoutBaseline = new MemberToolComparison(empty, null).GetPage(10);
        Assert.False(emptyWithoutBaseline.HasBaseline);
        Assert.Equal(0, emptyWithoutBaseline.TotalCount);
        Assert.Empty(emptyWithoutBaseline.Rows);
        var emptyCompared = new MemberToolComparison(empty, empty).GetPage(10);
        Assert.True(emptyCompared.HasBaseline);
        Assert.Equal(0, emptyCompared.TotalCount);
        Assert.Empty(emptyCompared.Rows);
        Assert.Null(emptyCompared.Next);
    }

    [Fact]
    public void OrdinalNamesDetermineIdentityIndependentlyOfSharedTitles()
    {
        var baseline = Snapshot("""
            [{"name":"Read","title":"Shared"},{"name":"same","title":"Shared"}]
            """);
        var current = Snapshot("""
            [{"name":"same","title":"Shared"},{"name":"read","title":"Shared"},
             {"name":"another","title":"Shared"}]
            """, baseline);

        var page = new MemberToolComparison(current, baseline).GetPage(10);
        Assert.Equal(4, page.TotalCount);
        Assert.Equal(new[] { "Read", "another", "read", "same" }, page.Rows.Select(row => row.Name));
        Assert.Equal(new[] { MemberToolComparisonStatus.Removed, MemberToolComparisonStatus.Added,
            MemberToolComparisonStatus.Added, MemberToolComparisonStatus.EqualDefinition },
            page.Rows.Select(row => row.Status));
        Assert.All(page.Rows, row => Assert.Equal(MemberToolDefinitionChanges.None, row.Changes));
    }

    [Fact]
    public void IdenticalJsonAfterLostContinuityDoesNotImplyAChangedOrRestoredDefinition()
    {
        const string original = """
            [{"name":"manual","title":"Manual","inputSchema":{"properties":{"id":{"type":"string"}},"type":"object"},
             "outputSchema":{"type":"string"},"annotations":{"readOnlyHint":true,"title":"Manual"},
             "future":{"numbers":[1.0,2],"flag":false}}]
            """;
        const string reordered = """
            [{"future":{"flag":false,"numbers":[1,2.0]},"annotations":{"title":"Manual","readOnlyHint":true},
             "outputSchema":{"type":"string"},"inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
             "title":"Manual","name":"manual"}]
            """;
        var baseline = Snapshot(original);
        var continuous = Snapshot(reordered, baseline);
        var fresh = Snapshot(reordered);
        Assert.True(continuous.SameVersions(baseline));
        Assert.False(fresh.SameVersions(baseline));

        var unchanged = Assert.Single(new MemberToolComparison(continuous, baseline).GetPage(10).Rows);
        Assert.Equal(MemberToolComparisonStatus.EqualDefinition, unchanged.Status);
        Assert.Equal(MemberToolDefinitionChanges.None, unchanged.Changes);

        var afterLostContinuity = Assert.Single(new MemberToolComparison(fresh, baseline).GetPage(10).Rows);
        Assert.Equal(MemberToolComparisonStatus.EqualDefinitionAfterGenerationChange, afterLostContinuity.Status);
        Assert.Equal(MemberToolDefinitionChanges.None, afterLostContinuity.Changes);
        Assert.Equal(unchanged.CurrentHints, afterLostContinuity.CurrentHints);
    }

    [Fact]
    public void FullDefinitionComparisonSeparatesAndCombinesChangeCategories()
    {
        const string original = """
            [{"name":"manual","title":"Manual","inputSchema":{"type":"object"},"outputSchema":{"type":"string"},
             "annotations":{"title":"Manual","readOnlyHint":true,"futureHint":[1,2]},"future":{"data":[true,null]}}]
            """;
        var baseline = Snapshot(original);
        var edits = new (Action<JsonNode> Edit, MemberToolDefinitionChanges Expected)[]
        {
            (tool => tool["inputSchema"]!["type"] = "string", MemberToolDefinitionChanges.InputSchema),
            (tool => tool["outputSchema"]!["type"] = "number", MemberToolDefinitionChanges.OutputSchema),
            (tool => tool["title"] = "New title", MemberToolDefinitionChanges.Titles),
            (tool => tool["annotations"]!["title"] = "New hint title", MemberToolDefinitionChanges.Titles | MemberToolDefinitionChanges.Annotations),
            (tool => tool["annotations"]!["readOnlyHint"] = false, MemberToolDefinitionChanges.Annotations),
            (tool => tool["annotations"]!["futureHint"] = JsonNode.Parse("[2,1]"), MemberToolDefinitionChanges.Annotations),
            (tool => tool["future"]!["data"] = JsonNode.Parse("[null,true]"), MemberToolDefinitionChanges.Other),
            (tool => tool["description"] = "Added description", MemberToolDefinitionChanges.Other),
            (tool => tool["extension"] = null, MemberToolDefinitionChanges.Other),
        };

        foreach (var (edit, expected) in edits)
        {
            var nodes = JsonNode.Parse(original)!.AsArray();
            edit(nodes[0]!);
            var current = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(nodes), baseline);
            var row = Assert.Single(new MemberToolComparison(current, baseline).GetPage(10).Rows);
            Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, row.Status);
            Assert.Equal(expected, row.Changes);
        }

        var combined = JsonNode.Parse(original)!.AsArray();
        foreach (var (edit, _) in edits)
            edit(combined[0]!);
        var allChanged = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(combined), baseline);
        var combinedRow = Assert.Single(new MemberToolComparison(allChanged, baseline).GetPage(10).Rows);
        Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, combinedRow.Status);
        Assert.Equal(MemberToolDefinitionChanges.InputSchema | MemberToolDefinitionChanges.OutputSchema |
            MemberToolDefinitionChanges.Titles | MemberToolDefinitionChanges.Annotations | MemberToolDefinitionChanges.Other,
            combinedRow.Changes);

        // Generation equality must not substitute for comparing the saved full definitions.
        var syntheticSaved = JsonNode.Parse(Encoding.UTF8.GetString(allChanged.Encode()))!;
        syntheticSaved["tools"]![0]!["generation"] = baseline.GenerationOf("manual")!.Value.ToString();
        var sameGeneration = MemberToolSnapshot.Decode(Encoding.UTF8.GetBytes(syntheticSaved.ToJsonString()));
        Assert.True(sameGeneration.SameVersions(baseline));
        var sameGenerationRow = Assert.Single(new MemberToolComparison(sameGeneration, baseline).GetPage(10).Rows);
        Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, sameGenerationRow.Status);
        Assert.Equal(combinedRow.Changes, sameGenerationRow.Changes);
    }

    [Fact]
    public void SourceHintsRemainUnknownForMissingAndMalformedValues()
    {
        var baseline = Snapshot("""
            [{"name":"a","annotations":{"readOnlyHint":true,"destructiveHint":false,"idempotentHint":false,"openWorldHint":true}},
             {"name":"b","annotations":{"readOnlyHint":true,"destructiveHint":false}},
             {"name":"c","annotations":{"readOnlyHint":null,"destructiveHint":null,"idempotentHint":null,"openWorldHint":null}}]
            """);
        var current = Snapshot("""
            [{"name":"a","annotations":{"readOnlyHint":"true","destructiveHint":0,"idempotentHint":[],"openWorldHint":{}}},
             {"name":"b","annotations":[{"readOnlyHint":true}]},
             {"name":"c"}]
            """, baseline);
        var rows = new MemberToolComparison(current, baseline).GetPage(10).Rows;
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, row.Status);
            Assert.True(row.Changes.HasFlag(MemberToolDefinitionChanges.Annotations));
            AssertUnknownHints(row.CurrentHints);
        });
        var a = rows[0].BaselineHints!.Value;
        Assert.True(a.ReadOnlyHint);
        Assert.False(a.DestructiveHint);
        Assert.False(a.IdempotentHint);
        Assert.True(a.OpenWorldHint);
        var b = rows[1].BaselineHints!.Value;
        Assert.True(b.ReadOnlyHint);
        Assert.False(b.DestructiveHint);
        Assert.Null(b.IdempotentHint);
        Assert.Null(b.OpenWorldHint);
        AssertUnknownHints(rows[2].BaselineHints);
    }

    [Fact]
    public void UnreadableOrIncompleteEvidenceCannotBecomeAnEmptySnapshot()
    {
        var complete = Snapshot("""[{"name":"manual"}]""");
        Assert.Throws<ArgumentNullException>(() => new MemberToolComparison(null!, complete));

        // Each malformed payload would incorrectly imply removal if it were treated as a valid empty current read.
        // The same inputs must also fail when used as a prior saved snapshot.
        foreach (var json in new[]
        {
            "", "{}", "null", """{"version":1,"tools":null}""",
            """{"version":1,"tools":[],"nextCursor":"private-partial-list-marker"}""",
            """{"version":2,"tools":[]}""",
            """{"version":1,"tools":[{"generation":"private-invalid-marker","definition":{"name":"manual"}}]}"""
        })
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var invalidCurrent = Assert.Throws<InvalidOperationException>(() =>
                new MemberToolComparison(MemberToolSnapshot.Decode(bytes), complete));
            var invalidBaseline = Assert.Throws<InvalidOperationException>(() =>
                new MemberToolComparison(complete, MemberToolSnapshot.Decode(bytes)));
            foreach (var failure in new[] { invalidCurrent, invalidBaseline })
            {
                Assert.Equal("Backend tool catalog is invalid.", failure.Message);
                Assert.Null(failure.InnerException);
            }
        }
    }

    [Fact]
    public void UnsupportedComparisonNeverExposesAnEarlierPage()
    {
        // Both persisted versions can decode successfully even when a JSON
        // number is outside the range supported by numeric equality.
        const string original = """
            [{"name":"a"},{"name":"z","title":"first","extra":{"n":1e100000000000}}]
            """;
        var prior = MemberToolSnapshot.Decode(Snapshot(original).Encode());
        var independent = MemberToolSnapshot.Decode(Snapshot(original).Encode());
        var revised = MemberToolSnapshot.Decode(Snapshot(original.Replace("first", "second"), prior).Encode());
        foreach (var current in new[] { independent, revised })
        {
            // Exercise both the full-definition and per-property comparisons.
            // Construction must fail before even a one-row page can escape.
            var error = Assert.Throws<InvalidOperationException>(() => new MemberToolComparison(current, prior));
            Assert.Equal("Backend tool catalog is invalid.", error.Message);
            Assert.Null(error.InnerException);
        }
    }

    [Fact]
    public void PagesEnumerateEntireOrdinalUnionAtBothSnapshotLimits()
    {
        const int limitPerSnapshot = 10_000;
        var baselineDefinitions = new JsonArray();
        var currentDefinitions = new JsonArray();
        static string Name(int index) => "tool-" + index.ToString("D5", CultureInfo.InvariantCulture);
        for (var i = limitPerSnapshot - 1; i >= 0; i--)
        {
            baselineDefinitions.Add(new JsonObject { ["name"] = Name(i * 2) });
            currentDefinitions.Add(new JsonObject { ["name"] = Name(i * 2 + 1) });
        }
        var baseline = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(baselineDefinitions), null);
        var current = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(currentDefinitions), baseline);
        var comparison = new MemberToolComparison(current, baseline);
        const int pageSize = 137;
        var index = 0;
        MemberToolComparison.Continuation? continuation = null;
        do
        {
            var page = comparison.GetPage(pageSize, continuation);
            Assert.True(page.HasBaseline);
            Assert.Equal(limitPerSnapshot * 2, page.TotalCount);
            Assert.Equal(Math.Min(pageSize, limitPerSnapshot * 2 - index), page.Rows.Count);
            foreach (var row in page.Rows)
            {
                Assert.Equal(Name(index), row.Name);
                Assert.Equal(index % 2 == 0 ? MemberToolComparisonStatus.Removed : MemberToolComparisonStatus.Added,
                    row.Status);
                Assert.Equal(MemberToolDefinitionChanges.None, row.Changes);
                index++;
            }
            continuation = page.Next;
            Assert.Equal(index < limitPerSnapshot * 2, continuation is not null);
        } while (continuation is not null);
        Assert.Equal(limitPerSnapshot * 2, index);
    }

    [Fact]
    public void ContinuationIsBoundToOneComparisonAndPagesRemainReproducible()
    {
        var baseline = Snapshot("""[{"name":"a"},{"name":"b"}]""");
        var current = Snapshot("""[{"name":"c"},{"name":"b"}]""", baseline);
        var comparison = new MemberToolComparison(current, baseline);
        var first = comparison.GetPage(1);
        Assert.Equal("a", Assert.Single(first.Rows).Name);
        Assert.NotNull(first.Next);
        var second = comparison.GetPage(1, first.Next);
        var replay = comparison.GetPage(1, first.Next);
        Assert.Equal("b", Assert.Single(second.Rows).Name);
        Assert.Equal(second.Rows.Select(row => row.Name), replay.Rows.Select(row => row.Name));
        Assert.Equal(second.Rows.Select(row => row.Status), replay.Rows.Select(row => row.Status));
        Assert.NotNull(second.Next);
        var last = comparison.GetPage(1, second.Next);
        Assert.Equal("c", Assert.Single(last.Rows).Name);
        Assert.Null(last.Next);

        // A new comparison, even with the same snapshots, cannot continue an earlier comparison.
        var sameSnapshots = new MemberToolComparison(current, baseline);
        var noBaseline = new MemberToolComparison(current, null);
        var newer = new MemberToolComparison(Snapshot("""[{"name":"d"}]""", current), baseline);
        Assert.Throws<ArgumentException>(() => sameSnapshots.GetPage(1, first.Next));
        Assert.Throws<ArgumentException>(() => noBaseline.GetPage(1, first.Next));
        Assert.Throws<ArgumentException>(() => newer.GetPage(1, first.Next));
        foreach (var size in new[] { int.MinValue, 0, MemberToolComparison.MaxPageSize + 1, int.MaxValue })
            Assert.Throws<ArgumentOutOfRangeException>(() => comparison.GetPage(size));
    }

    [Fact]
    public void LongNamesWithIdenticalPrefixesRemainDistinctWhileDisplayIsBounded()
    {
        var prefix = new string('x', MemberToolComparison.MaxNameLength);
        var baseline = Snapshot(new JsonArray(
            new JsonObject { ["name"] = prefix },
            new JsonObject { ["name"] = prefix + "a" },
            new JsonObject { ["name"] = prefix + "b", ["extension"] = 1 }).ToJsonString());
        var current = Snapshot(new JsonArray(
            new JsonObject { ["name"] = prefix },
            new JsonObject { ["name"] = prefix + "b", ["extension"] = 2 },
            new JsonObject { ["name"] = prefix + "c" }).ToJsonString(), baseline);
        var rows = new MemberToolComparison(current, baseline).GetPage(10).Rows;
        Assert.Equal(4, rows.Count);
        Assert.Equal(prefix, rows[0].Name);
        Assert.False(rows[0].NameIsSuppressed);
        Assert.Equal(MemberToolComparisonStatus.EqualDefinition, rows[0].Status);
        Assert.All(rows.Skip(1), row =>
        {
            Assert.True(row.NameIsSuppressed);
            Assert.Null(row.Name);
        });
        Assert.Equal(MemberToolComparisonStatus.Removed, rows[1].Status);
        Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, rows[2].Status);
        Assert.Equal(MemberToolDefinitionChanges.Other, rows[2].Changes);
        Assert.Equal(MemberToolComparisonStatus.Added, rows[3].Status);
    }

    [Fact]
    public void ComparisonResultsAndDiagnosticsExposeNoStoredDefinitionMaterial()
    {
        var baseline = Snapshot("""
            [{"name":"private-source-name-marker","title":"private-title-marker","description":"private-description-marker",
             "inputSchema":{"default":"private-argument-marker","examples":["private-example-marker"]},
             "outputSchema":{"default":"private-result-marker"},
             "annotations":{"readOnlyHint":true,"title":"private-annotation-title-marker","extra":"private-hint-marker"},
             "extension":{"private-extension-key":"private-extension-marker","id":"private-id-marker"}}]
            """);
        var current = Snapshot("""
            [{"name":"private-source-name-marker","description":"private-description-current-marker",
              "annotations":{"readOnlyHint":false}}, {"name":"z"}]
            """, baseline);
        var comparison = new MemberToolComparison(current, baseline);
        var page = comparison.GetPage(1);
        var row = Assert.Single(page.Rows);
        Assert.Equal(MemberToolComparisonStatus.ChangedDefinition, row.Status);
        Assert.False(row.CurrentHints!.Value.ReadOnlyHint);
        Assert.True(row.BaselineHints!.Value.ReadOnlyHint);
        Assert.NotNull(page.Next);
        var diagnostic = string.Join('\n', comparison.ToString(), page.ToString(), row.ToString(), page.Next!.ToString());
        Assert.DoesNotContain("private-source-name-marker", diagnostic, StringComparison.Ordinal);
        var serialized = JsonSerializer.Serialize(page);
        var result = diagnostic + "\n" + serialized;
        foreach (var marker in new[] { "private-title-marker", "private-description-marker", "private-argument-marker",
                     "private-example-marker", "private-result-marker", "private-annotation-title-marker", "private-hint-marker",
                     "private-extension-key", "private-extension-marker", "private-id-marker", "private-description-current-marker",
                     baseline.GenerationOf("private-source-name-marker")!.Value.ToString(),
                     current.GenerationOf("private-source-name-marker")!.Value.ToString() })
            Assert.DoesNotContain(marker, result, StringComparison.OrdinalIgnoreCase);
    }

    private static MemberToolSnapshot Snapshot(string json, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);

    private static void AssertUnknownHints(MemberToolSourceHints? hints)
    {
        Assert.NotNull(hints);
        var values = hints.Value;
        Assert.Null(values.ReadOnlyHint);
        Assert.Null(values.DestructiveHint);
        Assert.Null(values.IdempotentHint);
        Assert.Null(values.OpenWorldHint);
    }
}
