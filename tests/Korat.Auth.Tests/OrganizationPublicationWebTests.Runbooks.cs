using System.Text.Json.Nodes;
using Korat.Mcp;

namespace Korat.Auth.Tests;

// The publisher SDK and these local doubles share the portable example. Read
// a fresh node for each envelope. JsonNode instances have exactly one parent.
internal static class SyntheticRunbooks
{
    internal static JsonNode Load() => JsonNode.Parse(File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "runbooks-v1.json")))!;

    internal static string ToolList => new JsonObject
    {
        ["tools"] = new JsonArray(Load()["tool"]!.DeepClone())
    }.ToJsonString();

    internal static bool Matches(JsonNode? parameters) =>
        parameters is JsonObject args &&
        args["name"]?.GetValue<string>() == "get_runbook" &&
        JsonNode.DeepEquals(Load()["arguments"], args["arguments"]);
}

public sealed partial class OrganizationPublicationWebTests
{
    private static string ReadRunbook => RunbookCall(2, qualified: true);

    // Keep the caller's input independent from the server's expectation.
    private static string RunbookCall(int id, bool qualified) =>
        JsonRpcMessage.Request(id, "tools/call", new JsonObject
        {
            ["name"] = qualified ? "runbooks__get_runbook" : "get_runbook",
            ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" }
        });

    private static string RunbookResult
    {
        get
        {
            var result = SyntheticRunbooks.Load()["result"]!;
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.ToJsonString() }),
                ["structuredContent"] = result.DeepClone()
            }.ToJsonString();
        }
    }

    private static void AssertRunbookToolList(JsonNode? result, bool qualified)
    {
        var fixture = SyntheticRunbooks.Load();
        Assert.Equal(1, fixture["fixtureVersion"]!.GetValue<int>());
        var tool = Assert.Single(result!["tools"]!.AsArray())!;
        var expected = fixture["tool"]!;
        Assert.Equal("get_runbook", expected["name"]!.GetValue<string>());
        Assert.Equal(qualified ? "runbooks__get_runbook" : "get_runbook", tool["name"]!.GetValue<string>());
        Assert.True(tool["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(expected["inputSchema"], tool["inputSchema"]));
        var schema = tool["inputSchema"]!;
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.Equal("runbook_id", Assert.Single(schema["required"]!.AsArray())!.GetValue<string>());
        Assert.Equal("string", schema["properties"]!["runbook_id"]!["type"]!.GetValue<string>());
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
    }

    private static void AssertRunbookResult(JsonNode? result)
    {
        Assert.NotNull(result);
        Assert.NotEqual(true, result["isError"]?.GetValue<bool>());
        var value = result["structuredContent"]!;
        Assert.Equal(AdmissionSourceName, value["title"]!.GetValue<string>());
        Assert.Equal("SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1", value["marker"]!.GetValue<string>());
        var document = value["document"]!.GetValue<string>();
        Assert.StartsWith("# " + AdmissionSourceName, document, StringComparison.Ordinal);
        Assert.Contains(value["marker"]!.GetValue<string>(), document, StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(SyntheticRunbooks.Load()["result"], value));
        var item = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("text", item["type"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(value, JsonNode.Parse(item["text"]!.GetValue<string>())));
    }
}
