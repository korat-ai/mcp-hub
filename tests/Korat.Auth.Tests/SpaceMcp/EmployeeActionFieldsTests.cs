using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Korat.Cloud.Web.Spaces;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class EmployeeActionFieldsTests
{
    [Fact]
    public void ReportsAddedRemovedAndDefinitionChangesWithExactWireShape()
    {
        var previous = """
            {"type":"object","properties":{"removed":false,"changed":{"type":"integer"},"same":true},
             "required":["removed"]}
            """;
        var current = """
            {"type":"object","properties":{"same":true,"changed":{"type":"number"},"added":true},
             "required":["changed"]}
            """;
        var expected = """
            {"items":[
                {"name":"added","previousRequired":null,"currentRequired":false,"definitionChanged":false},
                {"name":"changed","previousRequired":false,"currentRequired":true,"definitionChanged":true},
                {"name":"removed","previousRequired":true,"currentRequired":null,"definitionChanged":false}],
             "omittedCount":0,"otherChanges":false}
            """;
        foreach (var schemaName in new[] { "inputSchema", "outputSchema" })
        {
            var summary = Compare(current, previous, schemaName);
            AssertWire(summary, expected);
            var ignoreNulls = new JsonSerializerOptions(JsonSerializerOptions.Web)
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), JsonSerializer.SerializeToElement(summary, ignoreNulls)));
        }
    }

    [Fact]
    public void CountsOmittedChangesAndKeepsOnlyOrdinalDisplayableIdentifiers()
    {
        var previous = """{"properties":{"unchanged":true,"unchanged bad label":false,"q":true}}""";
        var current = """
            {"properties":{"z":{},"a-1":{},"Z":{},"_a":{},"longer-than-the-complete-identifier-limit":true,
                 " invalid":{},"1leading":{},"-leading":{},"":{},"bad.label":{},"bad space":{},"invisible\u200b":{},
                 "\u3164fill":{},"unchanged":true,"unchanged bad label":false,"q":true}}
            """;
        var summary = Compare(current, previous);
        AssertWire(summary, """
            {"items":[
                {"name":"Z","previousRequired":null,"currentRequired":false,"definitionChanged":false},
                {"name":"_a","previousRequired":null,"currentRequired":false,"definitionChanged":false},
                {"name":"a-1","previousRequired":null,"currentRequired":false,"definitionChanged":false}],
             "omittedCount":10,"otherChanges":false}
            """);
        Assert.DoesNotContain("longer-than", JsonSerializer.Serialize(summary, JsonSerializerOptions.Web));
    }

    [Fact]
    public void ReportsRequiredMembershipAndIndependentOtherChanges()
    {
        var properties = "\"properties\":{\"a\":{},\"b\":{},\"c\":{}}";
        var absent = "{" + properties + "}";
        var explicitEmpty = "{" + properties + ",\"required\":[]}";
        var requiredAb = "{" + properties + ",\"required\":[\"a\",\"b\"]}";
        var requiredBa = "{" + properties + ",\"required\":[\"b\",\"a\"]}";
        var requiredBc = "{" + properties + ",\"required\":[\"b\",\"c\"]}";
        var requiredBca = "{" + properties + ",\"required\":[\"b\",\"c\",\"a\"]}";
        AssertWire(Compare(requiredAb, absent), """
            {"items":[
                {"name":"a","previousRequired":false,"currentRequired":true,"definitionChanged":false},
                {"name":"b","previousRequired":false,"currentRequired":true,"definitionChanged":false}],
             "omittedCount":0,"otherChanges":false}
            """);
        AssertWire(Compare(requiredBc, requiredAb), """
            {"items":[
                {"name":"a","previousRequired":true,"currentRequired":false,"definitionChanged":false},
                {"name":"c","previousRequired":false,"currentRequired":true,"definitionChanged":false}],
             "omittedCount":0,"otherChanges":false}
            """);
        AssertWire(Compare(requiredBca, requiredAb), """
            {"items":[{"name":"c","previousRequired":false,"currentRequired":true,"definitionChanged":false}],
             "omittedCount":0,"otherChanges":true}
            """);
        foreach (var summary in new[] { Compare(requiredBa, requiredAb), Compare(explicitEmpty, absent), Compare(absent, explicitEmpty) })
            AssertWire(summary, """{"items":[],"omittedCount":0,"otherChanges":true}""");
    }

    [Fact]
    public void ComparesImmediateDefinitionsAndExternalConstraintsWithoutExposingTheirContents()
    {
        var previous = """
            {"properties":{"topField":{"properties":{"private-nested":{"const":"private-before"}},"type":"object"},
              "boolField":false,"same":{"n":1}},"$ref":"private-ref-before","allOf":[{"required":["private-elsewhere"]}],
              "additionalProperties":false}
            """;
        var current = """
            {"type":"object","properties":{"same":{"n":1.0},"boolField":true,
              "topField":{"type":"object","properties":{"private-nested":{"const":"private-after"}}}},
              "$ref":"private-ref-after","allOf":[{"required":["private-elsewhere"]}],"additionalProperties":true}
            """;
        var summary = Compare(current, previous);
        AssertWire(summary, """
            {"items":[
                {"name":"boolField","previousRequired":false,"currentRequired":false,"definitionChanged":true},
                {"name":"topField","previousRequired":false,"currentRequired":false,"definitionChanged":true}],
             "omittedCount":0,"otherChanges":true}
            """);
        var json = JsonSerializer.Serialize(summary, JsonSerializerOptions.Web);
        Assert.DoesNotContain("private-", json);
        Assert.DoesNotContain("topField", summary.ToString());
        foreach (var item in summary.Items!) Assert.DoesNotContain(item.Name, item.ToString());
        AssertWire(Compare("""{"properties":{},"allOf":[{}]}""", """{"properties":{},"allOf":[]}"""),
            """{"items":[],"omittedCount":0,"otherChanges":true}""");
        AssertWire(Compare("""{"properties":{},"$ref":"private-ref"}""", """{"properties":{}}"""),
            """{"items":[],"omittedCount":0,"otherChanges":true}""");
        AssertWire(Compare("""{"type":"object","properties":{}}""", """{"properties":{}}"""),
            """{"items":[],"omittedCount":0,"otherChanges":true}""");
        AssertWire(Compare("""{"properties":{"same":{"n":1.0,"type":"number"}}}""", """{"properties":{"same":{"type":"number","n":1}}}"""),
            """{"items":[],"omittedCount":0,"otherChanges":false}""");
    }

    [Fact]
    public void MalformedOrMissingEvidenceReturnsOnlyUnavailable()
    {
        const string valid = """{"properties":{"a":{}}}""";
        foreach (var invalid in new[]
        {
            "null", "true", "false", "[]", "42", "{}", """{"$ref":"private"}""",
            """{"allOf":[{"properties":{"a":{}}}]}""", """{"properties":null}""", """{"properties":[]}""",
            """{"properties":{"a":null}}""", """{"properties":{"a":"private"}}""", """{"properties":{"a":[]}}""",
            """{"properties":{"a":42}}""", """{"properties":{"a":{},"a":false}}""", """{"properties":{},"properties":{}}""",
            """{"type":"array","properties":{}}""", """{"type":["object"],"properties":{}}""", """{"type":null,"properties":{}}""",
            """{"properties":{"a":{}},"required":null}""", """{"properties":{"a":{}},"required":"a"}""",
            """{"properties":{"a":{}},"required":["a",true]}""", """{"properties":{"a":{}},"required":["a","unknown"]}""",
            """{"properties":{"a":{}},"required":["a","a"]}""", """{"properties":{"a":{}},"required":[],"required":[]}"""
        })
        {
            AssertUnavailable(Compare(invalid, valid));
            AssertUnavailable(Compare(valid, invalid));
        }
        var definition = Definition(valid, "inputSchema");
        AssertUnavailable(EmployeeActionFieldsDto.Create(definition, JsonElement.Parse("{}"), "inputSchema"));
        AssertUnavailable(EmployeeActionFieldsDto.Create(default, definition, "inputSchema"));
        AssertUnavailable(EmployeeActionFieldsDto.Create(definition, definition, "outputSchema"));
        AssertUnavailable(Compare(valid, valid, "private-schema"));
        AssertUnavailable(EmployeeActionFieldsDto.Create(definition,
            JsonElement.Parse("""{"inputSchema":{"properties":{}},"inputSchema":{"properties":{}}}"""), "inputSchema"));
    }

    [Fact]
    public void AcceptsExactly256PropertiesAndRequiredEntries()
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var name in Enumerable.Range(0, 256).Select(i => $"f{i:D3}"))
        {
            properties.Add(name, new JsonObject());
            required.Add(name);
        }
        var schema = new JsonObject { ["properties"] = properties, ["required"] = required };
        string atLimit = schema.ToJsonString();
        AssertWire(Compare(atLimit, """{"properties":{}}"""), """
            {"items":[
                {"name":"f000","previousRequired":null,"currentRequired":true,"definitionChanged":false},
                {"name":"f001","previousRequired":null,"currentRequired":true,"definitionChanged":false},
                {"name":"f002","previousRequired":null,"currentRequired":true,"definitionChanged":false}],
             "omittedCount":253,"otherChanges":false}
            """);
        required.Add("f000");
        AssertUnavailable(Compare(schema.ToJsonString(), atLimit));
        required.RemoveAt(256);
        properties.Add("f256", false);
        AssertUnavailable(Compare(atLimit, schema.ToJsonString()));

        var external = new JsonObject { ["properties"] = new JsonObject() };
        for (var i = 0; i < 255; i++) external.Add($"extension-{i}", true);
        var externalAtLimit = external.ToJsonString();
        AssertWire(Compare(externalAtLimit, """{"properties":{}}"""),
            """{"items":[],"omittedCount":0,"otherChanges":true}""");
        external.Add("extension-255", true);
        AssertUnavailable(Compare(external.ToJsonString(), externalAtLimit));
        AssertUnavailable(Compare(externalAtLimit, external.ToJsonString()));
    }

    [Fact]
    public void NumericComparisonFailureAfterParentShortCircuitIsLocallyUnavailable()
    {
        foreach (var (previous, current) in new[]
        {
            ("""{"properties":{"a":{},"b":{},"c":{},"z private":{"minimum":1e100000000000}}}""",
             """{"properties":{"a":false,"b":false,"c":false,"z private":{"minimum":1e100000000000}}}"""),
            ("""{"properties":{"a":{}},"z-extra":{"n":1e100000000000}}""",
             """{"properties":{"a":false},"new-extra":true,"z-extra":{"n":1e100000000000}}""")
        })
        {
            var previousDefinition = Definition(previous, "inputSchema");
            var currentDefinition = Definition(current, "inputSchema");
            Assert.False(JsonElement.DeepEquals(currentDefinition, previousDefinition));
            AssertUnavailable(EmployeeActionFieldsDto.Create(currentDefinition, previousDefinition, "inputSchema"));
        }
    }

    [Fact]
    public void SupportsSupplementaryIdentifiersAndExactUtf16Limit()
    {
        const string supplementaryLetter = "\U00010400";
        const string supplementaryDigit = "\U000104A0";
        var atLimit = new string('a', 30) + supplementaryLetter;
        var properties = new JsonObject
        {
            [atLimit] = true,
            [atLimit + "z"] = true,
            [supplementaryLetter + supplementaryDigit] = true,
            [supplementaryDigit + supplementaryLetter] = true,
            ["a\u0301"] = true,
            ["поле-9"] = true
        };
        var summary = Compare(new JsonObject { ["properties"] = properties }.ToJsonString(), """{"properties":{}}""");
        Assert.Equal(new[] { atLimit, "поле-9", supplementaryLetter + supplementaryDigit }, summary.Items!.Select(item => item.Name));
        Assert.Equal(3, summary.OmittedCount);
        Assert.False(summary.OtherChanges);
    }

    private static EmployeeActionFieldsDto Compare(string current, string previous, string schemaName = "inputSchema") =>
        EmployeeActionFieldsDto.Create(Definition(current, schemaName), Definition(previous, schemaName), schemaName);

    private static JsonElement Definition(string schema, string schemaName) =>
        JsonElement.Parse($$"""{"name":"action","{{schemaName}}":{{schema}}}""");

    private static void AssertWire(EmployeeActionFieldsDto summary, string expected)
    {
        var actual = JsonSerializer.SerializeToElement(summary, JsonSerializerOptions.Web);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), actual), actual.GetRawText());
    }

    private static void AssertUnavailable(EmployeeActionFieldsDto summary) => AssertWire(summary, """{"unavailable":true}""");
}
