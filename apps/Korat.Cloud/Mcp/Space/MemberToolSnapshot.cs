using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// Complete catalog evidence with durable versions scoped by the caller to one
/// observation stream. A missing previous snapshot starts new continuity.
/// </summary>
internal sealed class MemberToolSnapshot
{
    private const int FormatVersion = 1;
    internal const int MaxTools = 10_000;
    internal const int MaxListingBytes = 8 * 1024 * 1024;
    private const int MaxSnapshotBytes = 10 * 1024 * 1024;

    private sealed record Entry(Guid Generation, JsonElement Definition);

    private readonly IReadOnlyDictionary<string, Entry> _entries;

    private MemberToolSnapshot(Dictionary<string, Entry> entries) => _entries = entries;

    internal static MemberToolSnapshot Create(MemberToolDefinitions definitions, MemberToolSnapshot? previous)
    {
        if (definitions.Count > MaxTools) throw MemberToolDefinitions.InvalidListing();
        var entries = new Dictionary<string, Entry>(definitions.Count, StringComparer.Ordinal);
        var listingBytes = 2;
        try
        {
            foreach (var (name, definition) in definitions.Definitions)
            {
                var compact = CompactDefinition(definition, ref listingBytes, entries.Count);
                var generation = previous?._entries.TryGetValue(name, out var prior) == true
                    && JsonElement.DeepEquals(prior.Definition, definition)
                    ? prior.Generation
                    : Guid.NewGuid();
                entries.Add(name, new(generation, compact));
            }
            return new MemberToolSnapshot(entries);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw MemberToolDefinitions.InvalidListing();
        }
    }

    internal byte[] Encode()
    {
        try
        {
            var output = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", FormatVersion);
                writer.WriteStartArray("tools");
                foreach (var entry in _entries.Values)
                {
                    writer.WriteStartObject();
                    writer.WriteString("generation", entry.Generation);
                    writer.WritePropertyName("definition");
                    writer.WriteRawValue(entry.Definition.GetRawText());
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            if (output.WrittenCount > MaxSnapshotBytes) throw MemberToolDefinitions.InvalidListing();
            return output.WrittenSpan.ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw MemberToolDefinitions.InvalidListing();
        }
    }

    internal static MemberToolSnapshot Decode(byte[] bytes)
    {
        if (bytes.Length > MaxSnapshotBytes) throw MemberToolDefinitions.InvalidListing();
        try
        {
            // JsonDocument's token parser may defer validation of string values.
            // Validate the encoding before a writer can normalize invalid UTF-8.
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
            // The document adds three container levels around each definition.
            // CompactDefinition checks the ordinary definition depth separately.
            var options = MemberToolDefinitions.StrictJson;
            options.MaxDepth = 67;
            using var document = JsonDocument.Parse(bytes, options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 2
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != FormatVersion
                || !root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array
                || tools.GetArrayLength() > MaxTools)
                throw MemberToolDefinitions.InvalidListing();

            var entries = new Dictionary<string, Entry>(tools.GetArrayLength(), StringComparer.Ordinal);
            var generations = new HashSet<Guid>();
            var listingBytes = 2;
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object || tool.GetPropertyCount() != 2
                    || !tool.TryGetProperty("generation", out var value) || value.ValueKind != JsonValueKind.String
                    || !value.TryGetGuid(out var generation) || generation == Guid.Empty
                    || !generations.Add(generation)
                    || !tool.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object
                    || !definition.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String
                    || nameValue.GetString() is not { } name || string.IsNullOrWhiteSpace(name))
                    throw MemberToolDefinitions.InvalidListing();

                var compact = CompactDefinition(definition, ref listingBytes, entries.Count);
                if (!entries.TryAdd(name, new(generation, compact)))
                    throw MemberToolDefinitions.InvalidListing();
            }
            return new MemberToolSnapshot(entries);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw MemberToolDefinitions.InvalidListing();
        }
    }

    internal int Count => _entries.Count;

    internal IEnumerable<string> Names => _entries.Keys;

    internal Guid? GenerationOf(string name) => _entries.TryGetValue(name, out var entry) ? entry.Generation : null;

    internal JsonElement? DefinitionOf(string name) => _entries.TryGetValue(name, out var entry) ? entry.Definition : null;

    internal bool SameVersions(MemberToolSnapshot other) => _entries.Count == other._entries.Count
        && _entries.All(pair => other.GenerationOf(pair.Key) == pair.Value.Generation);

    private static JsonElement CompactDefinition(JsonElement definition, ref int listingBytes, int previousCount)
    {
        var buffer = new ArrayBufferWriter<byte>();
        // This is bounded JSON evidence, not HTML. Avoid unnecessary expansion of
        // Unicode and compare the byte size of the complete compact listing.
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
            definition.WriteTo(writer);
        listingBytes = checked(listingBytes + buffer.WrittenCount + (previousCount == 0 ? 0 : 1));
        if (listingBytes > MaxListingBytes) throw MemberToolDefinitions.InvalidListing();

        // The element owns its validated bytes and will outlive the source document.
        return JsonElement.Parse(buffer.WrittenSpan, MemberToolDefinitions.StrictJson);
    }
}
