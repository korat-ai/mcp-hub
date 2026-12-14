using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Publisher;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Runbooks.Example;

public static class RunbooksPublisher
{
    public static PublisherEndpoint Create()
    {
        using var stream = typeof(RunbooksPublisher).Assembly
            .GetManifestResourceStream("Runbooks.Example.runbooks-v1.json")!;
        using var fixture = JsonDocument.Parse(stream);
        var root = fixture.RootElement;
        var tool = root.GetProperty("tool").Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
        var expectedId = root.GetProperty("arguments").GetProperty("runbook_id").GetString()!;
        var result = root.GetProperty("result").Deserialize<Runbook>(JsonSerializerOptions.Web)!;

        return new PublisherBuilder()
            .AddHandler<ReadRunbook, Runbook>(tool, (request, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (!string.Equals(request.RunbookId, expectedId, StringComparison.Ordinal))
                    throw new ArgumentException("No synthetic runbook has that ID.");

                return ValueTask.FromResult(result);
            })
            .Build("synthetic-runbooks");
    }

    public sealed record ReadRunbook([property: JsonPropertyName("runbook_id")] string RunbookId);
    public sealed record Runbook(string Title, string Marker, string Document);
}
