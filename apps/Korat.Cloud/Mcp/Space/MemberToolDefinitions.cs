using System.Text.Json;
using System.Text.Json.Nodes;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// A session-local comparison snapshot of complete received tool definitions.
/// The caller scopes its lifetime to one member, grant and source.
/// </summary>
internal sealed class MemberToolDefinitions
{
    private sealed record Entry(JsonElement Definition, object Version);

    private readonly IReadOnlyDictionary<string, Entry> _entries;

    private MemberToolDefinitions(Dictionary<string, Entry> entries) => _entries = entries;

    internal static JsonDocumentOptions StrictJson => new() { AllowDuplicateProperties = false };

    internal static InvalidOperationException InvalidListing() => new("Backend tool catalog is invalid.");

    internal static MemberToolDefinitions Capture(JsonArray tools)
    {
        var entries = new Dictionary<string, Entry>(tools.Count, StringComparer.Ordinal);
        try
        {
            foreach (var tool in tools)
            {
                if (tool is not JsonObject obj) throw InvalidListing();
                // Each element owns just the JSON of its tool. Definitions never
                // share mutable nodes with the projected catalog or retain a page.
                var definition = JsonElement.Parse(obj.ToJsonString(), StrictJson);
                if (!definition.TryGetProperty("name", out var nameValue)
                    || nameValue.ValueKind != JsonValueKind.String
                    || nameValue.GetString() is not { } name
                    || string.IsNullOrWhiteSpace(name)
                    || !entries.TryAdd(name, new(definition, new object())))
                    throw InvalidListing();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidListing();
        }
        return new MemberToolDefinitions(entries);
    }

    internal MemberToolDefinitions Reconcile(MemberToolDefinitions? previous)
    {
        if (previous is null) return this;
        var entries = new Dictionary<string, Entry>(_entries.Count, StringComparer.Ordinal);
        try
        {
            foreach (var (name, entry) in _entries)
            {
                if (previous._entries.TryGetValue(name, out var prior)
                    && JsonElement.DeepEquals(prior.Definition, entry.Definition))
                    entries.Add(name, prior);
                else
                    entries.Add(name, new(entry.Definition, new object()));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidListing();
        }
        return new MemberToolDefinitions(entries);
    }

    internal object? VersionOf(string originalName) =>
        _entries.TryGetValue(originalName, out var entry) ? entry.Version : null;

    internal bool Matches(string name, JsonElement definition) =>
        _entries.TryGetValue(name, out var entry) && JsonElement.DeepEquals(entry.Definition, definition);

    internal int Count => _entries.Count;

    internal IEnumerable<(string Name, JsonElement Definition)> Definitions =>
        _entries.Select(pair => (pair.Key, pair.Value.Definition));
}
