using System.Text.Json;
using Korat.Publisher;
using Korat.Publisher.Tests;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Runbooks.Example;

using var fixture = JsonDocument.Parse(File.ReadAllBytes("runbooks-v1.json"));
var root = fixture.RootElement;
var definition = root.GetProperty("tool");
var reviewed = definition.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;

await using var service = new InMemoryMcp(RunbooksPublisher.Create());
await using var upstream = await service.ConnectAsync();

// Same tool name, different review. Discovery must stop before a call can be issued.
var different = definition.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
different.Annotations!.ReadOnlyHint = false;
try
{
    await ExistingMcpPublisher.CreateReviewedAsync("runbooks", upstream, [different]);
    throw new Exception("A changed read-only hint was accepted.");
}
catch (InvalidOperationException)
{
    Console.WriteLine("Rejected a definition that differed from the review.");
}

// The host still owns the client after a mismatch.
var endpoint = await ExistingMcpPublisher.CreateReviewedAsync("runbooks", upstream, [reviewed]);
await using var link = new InMemoryMcp(endpoint);
await using var client = await link.ConnectAsync();
var tool = (await client.ListToolsAsync()).Single().ProtocolTool;
if (!JsonElement.DeepEquals(definition, JsonSerializer.SerializeToElement(tool, McpJsonUtilities.DefaultOptions)))
    throw new Exception("The published definition differs from the fixture.");

var arguments = root.GetProperty("arguments").Deserialize<Dictionary<string, object?>>()!;
var response = await client.CallToolAsync(tool.Name, arguments);
var expected = root.GetProperty("result");
if (response.IsError == true || response.StructuredContent is not { } structured ||
    !JsonElement.DeepEquals(expected, structured) || response.Content.Single() is not TextContentBlock text ||
    !JsonElement.DeepEquals(expected, JsonSerializer.Deserialize<JsonElement>(text.Text)))
    throw new Exception("The structured or text result differs from the fixture.");

Console.WriteLine($"Matched both results for {tool.Name} / {structured.GetProperty("title").GetString()}");
