using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberToolSnapshotTests
{
    private const string First = """
        [{"name":"read","title":"Инструкция по откату 🚀","inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
          "outputSchema":{"type":"object","properties":{"heading":{"type":"string"}}},
          "annotations":{"readOnlyHint":true,"title":"Подсказка"},"future":{"a":["<руководство>",1.0,true,null],"b":{}}},
          {"name":"sibling","title":"Other"}]
        """;

    private const string SameReordered = """
        [{"title":"Other","name":"sibling"},
         {"future":{"b":{},"a":["<руководство>",1,true,null]},"annotations":{"title":"Подсказка","readOnlyHint":true},
          "outputSchema":{"properties":{"heading":{"type":"string"}},"type":"object"},
          "inputSchema":{"properties":{"id":{"type":"string"}},"type":"object"},"title":"Инструкция по откату 🚀","name":"read"}]
        """;

    [Fact]
    public void FullDefinitionAndGenerationsSurviveRoundTripAndReordering()
    {
        var initial = Snapshot(First);
        var bytes = initial.Encode();
        var restored = MemberToolSnapshot.Decode(bytes);
        var reordered = Snapshot(SameReordered, restored);
        Assert.Equal(2, restored.Count);
        Assert.True(initial.SameVersions(restored));
        Assert.True(initial.SameVersions(reordered));
        Assert.Equal(initial.GenerationOf("read"), reordered.GenerationOf("read"));
        Assert.Equal(initial.GenerationOf("sibling"), reordered.GenerationOf("sibling"));
        Assert.NotEqual(Guid.Empty, restored.GenerationOf("read"));
        Assert.NotEqual(restored.GenerationOf("read"), restored.GenerationOf("sibling"));

        var expected = JsonElement.Parse(First)[0];
        var definition = restored.DefinitionOf("read")!.Value;
        Assert.True(JsonElement.DeepEquals(expected, definition));
        Assert.Equal("Инструкция по откату 🚀", definition.GetProperty("title").GetString());
        Assert.Equal("string", definition.GetProperty("inputSchema").GetProperty("properties")
            .GetProperty("id").GetProperty("type").GetString());
        Assert.Equal("string", definition.GetProperty("outputSchema").GetProperty("properties")
            .GetProperty("heading").GetProperty("type").GetString());
        Assert.Contains("Инструкция по откату", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Null(restored.DefinitionOf("missing"));
        Assert.Null(restored.GenerationOf("missing"));
        Array.Fill(bytes, (byte)0);
        Assert.True(JsonElement.DeepEquals(expected, restored.DefinitionOf("read")!.Value));
    }

    [Theory]
    [InlineData("inputSchema")]
    [InlineData("outputSchema")]
    [InlineData("title")]
    [InlineData("annotations")]
    [InlineData("future")]
    public void AnyChangeAndItsRestorationGetFreshGenerations(string property)
    {
        var original = Snapshot(First);
        var modified = JsonNode.Parse(First)!.AsArray();
        var tool = modified[0]!;
        switch (property)
        {
            case "inputSchema": tool[property]!["properties"]!["id"]!["type"] = "integer"; break;
            case "outputSchema": tool[property]!["properties"]!["heading"]!["type"] = "integer"; break;
            case "title": tool[property] = "Изменение инструкции"; break;
            case "annotations": tool[property]!["title"] = "Изменение подсказки"; break;
            case "future": tool[property]!["a"] = JsonNode.Parse("""["<руководство>",1.0,null,true]"""); break;
        }
        var changed = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(modified), original);
        var restored = Snapshot(First, MemberToolSnapshot.Decode(changed.Encode()));
        Assert.False(original.SameVersions(changed));
        Assert.False(changed.SameVersions(restored));
        Assert.NotEqual(original.GenerationOf("read"), changed.GenerationOf("read"));
        Assert.NotEqual(original.GenerationOf("read"), restored.GenerationOf("read"));
        Assert.NotEqual(changed.GenerationOf("read"), restored.GenerationOf("read"));
        Assert.Equal(original.GenerationOf("sibling"), changed.GenerationOf("sibling"));
        Assert.Equal(original.GenerationOf("sibling"), restored.GenerationOf("sibling"));
    }

    [Fact]
    public void ContinuousAbsenceAndLossOfContinuityResetVersions()
    {
        var original = Snapshot(First);
        var removed = Snapshot("""[{"name":"sibling","title":"Other"}]""", original);
        Assert.False(original.SameVersions(removed));
        Assert.Null(removed.GenerationOf("read"));
        Assert.Equal(original.GenerationOf("sibling"), removed.GenerationOf("sibling"));
        var returned = Snapshot(First, MemberToolSnapshot.Decode(removed.Encode()));
        Assert.NotEqual(original.GenerationOf("read"), returned.GenerationOf("read"));
        Assert.Equal(original.GenerationOf("sibling"), returned.GenerationOf("sibling"));

        var empty = Snapshot("[]", returned);
        var persistedEmpty = MemberToolSnapshot.Decode(empty.Encode());
        Assert.Equal(0, persistedEmpty.Count);
        Assert.True(empty.SameVersions(persistedEmpty));
        var readded = Snapshot(First, persistedEmpty);
        Assert.NotEqual(returned.GenerationOf("read"), readded.GenerationOf("read"));
        Assert.NotEqual(returned.GenerationOf("sibling"), readded.GenerationOf("sibling"));

        var fresh = Snapshot(First);
        Assert.False(fresh.SameVersions(original));
        Assert.NotEqual(original.GenerationOf("read"), fresh.GenerationOf("read"));
        Assert.NotEqual(original.GenerationOf("sibling"), fresh.GenerationOf("sibling"));
    }

    [Fact]
    public void NameIsOriginalAndOrdinal()
    {
        var first = Snapshot("""[{"name":"read"},{"name":"Read"},{"name":"читать"}]""");
        var renamed = Snapshot("""[{"name":"read"},{"name":"READ"},{"name":"читать"}]""", first);
        Assert.Null(renamed.DefinitionOf("Read"));
        Assert.NotEqual(first.GenerationOf("Read"), renamed.GenerationOf("READ"));
        Assert.Equal(first.GenerationOf("read"), renamed.GenerationOf("read"));
        Assert.Equal(first.GenerationOf("читать"), renamed.GenerationOf("читать"));
    }

    [Fact]
    public void DeepDefinitionsRoundTripDespiteAdditionalSnapshotContainers()
    {
        var definition = "{\"name\":\"read\",\"extension\":"
            + new string('[', 62) + "true" + new string(']', 62) + "}";
        var original = Snapshot("[" + definition + "]");
        var restored = MemberToolSnapshot.Decode(original.Encode());
        Assert.True(original.SameVersions(restored));
        Assert.True(JsonElement.DeepEquals(original.DefinitionOf("read")!.Value,
            restored.DefinitionOf("read")!.Value));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"version":2,"tools":[]}""")]
    [InlineData("""{"version":"1","tools":[]}""")]
    [InlineData("""{"version":1,"tools":null}""")]
    [InlineData("""{"version":1,"tools":[],"unknown":true}""")]
    [InlineData("""{"version":1,"version":1,"tools":[]}""")]
    [InlineData("""{"version":1,"tools":[]}{}""")]
    [InlineData("""{"version":1,"tools":[null]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":null}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":"00000000-0000-0000-0000-000000000000"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":"private-value"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":" "},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read","extension":{"private-value":2,"private-value":3}},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read","extension":{"key":2,"\u006bey":3}},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read","extension":"\ud800"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d","extra":true}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"},{"definition":{"name":"read"},"generation":"1c1a6350-ef78-48d8-8a4b-91a96437bea9"}]}""")]
    [InlineData("""{"version":1,"tools":[{"definition":{"name":"read"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"},{"definition":{"name":"different"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}""")]
    public void InvalidSnapshotFailsWithoutExposingDefinition(string serialized)
    {
        AssertSafeFailure(() => MemberToolSnapshot.Decode(Encoding.UTF8.GetBytes(serialized)));
    }

    [Fact]
    public void InvalidEncodedUtf8AndExcessiveDefinitionDepthAreRejected()
    {
        var bytes = Encoding.UTF8.GetBytes("""
            {"version":1,"tools":[{"definition":{"name":"read","extension":"#"},"generation":"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d"}]}
            """);
        var marker = Array.IndexOf(bytes, (byte)'#');
        bytes[marker] = 0xff;
        AssertSafeFailure(() => MemberToolSnapshot.Decode(bytes));

        var deep = "{\"version\":1,\"tools\":[{\"generation\":\"34cfbf94-bf39-4fc4-8fac-d24ac8d2164d\",\"definition\":{\"name\":\"read\",\"extension\":"
            + new string('[', 64) + "true" + new string(']', 64) + "}}]}";
        AssertSafeFailure(() => MemberToolSnapshot.Decode(Encoding.UTF8.GetBytes(deep)));
    }

    [Fact]
    public void CompleteListingAndPersistedSnapshotBoundsAreEnforced()
    {
        const int maxItems = 10_000;
        const int maxListingBytes = 8 * 1024 * 1024;
        var items = new JsonArray();
        for (var i = 0; i < maxItems; i++)
            items.Add(new JsonObject { ["name"] = $"tool-{i}" });
        var atItemLimit = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(items), null);
        Assert.Equal(maxItems, MemberToolSnapshot.Decode(atItemLimit.Encode()).Count);
        items.Add(new JsonObject { ["name"] = "extra" });
        AssertSafeFailure(() => MemberToolSnapshot.Create(MemberToolDefinitions.Capture(items), null));

        const string prefix = "[{\"name\":\"read\",\"future\":\"";
        const string suffix = "\"}]";
        var atLimit = prefix + new string('x', maxListingBytes - prefix.Length - suffix.Length) + suffix;
        var snapshot = Snapshot(atLimit);
        Assert.True(snapshot.SameVersions(MemberToolSnapshot.Decode(snapshot.Encode())));
        AssertSafeFailure(() => Snapshot(atLimit.Insert(prefix.Length, "x")));

        AssertSafeFailure(() => MemberToolSnapshot.Decode(new byte[10 * 1024 * 1024 + 1]));
    }

    private static MemberToolSnapshot Snapshot(string json, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);

    private static void AssertSafeFailure(Action action)
    {
        var failure = Assert.Throws<InvalidOperationException>(action);
        Assert.Equal("Backend tool catalog is invalid.", failure.Message);
        Assert.Null(failure.InnerException);
    }
}
