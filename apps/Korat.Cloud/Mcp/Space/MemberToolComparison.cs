using System.Text.Json;

namespace Korat.Cloud.Mcp.Space;

internal enum MemberToolComparisonStatus
{
    NoBaseline,
    Added,
    Removed,
    EqualDefinition,
    EqualDefinitionAfterGenerationChange,
    ChangedDefinition
}

[Flags]
internal enum MemberToolDefinitionChanges
{
    None = 0,
    InputSchema = 1,
    OutputSchema = 2,
    Titles = 4,
    Annotations = 8,
    Other = 16
}

internal readonly record struct MemberToolSourceHints(
    bool? ReadOnlyHint,
    bool? DestructiveHint,
    bool? IdempotentHint,
    bool? OpenWorldHint);

internal sealed record MemberToolComparisonRow(
    string? Name,
    MemberToolComparisonStatus Status,
    MemberToolDefinitionChanges Changes,
    MemberToolSourceHints? CurrentHints,
    MemberToolSourceHints? BaselineHints)
{
    internal bool NameIsSuppressed => Name is null;

    public override string ToString() =>
        $"{nameof(MemberToolComparisonRow)} {{ Status = {Status}, Changes = {Changes}, NameIsSuppressed = {NameIsSuppressed} }}";
}

internal sealed record MemberToolComparisonPage(
    IReadOnlyList<MemberToolComparisonRow> Rows,
    int TotalCount,
    bool HasBaseline,
    MemberToolComparison.Continuation? Next)
{
    public override string ToString() =>
        $"{nameof(MemberToolComparisonPage)} {{ Rows = {Rows.Count}, TotalCount = {TotalCount}, HasBaseline = {HasBaseline} }}";
}

/// <summary>
/// Compares two complete saved snapshots. The caller must establish their shared,
/// authorized observation scope and successful validation before construction.
/// A null baseline means its absence was established, not that it could not be read.
/// Names are untrusted source strings; the limit bounds the internal result and
/// any future display or serialization needs its own disclosure policy.
/// </summary>
internal sealed class MemberToolComparison
{
    internal const int MaxPageSize = 200;
    internal const int MaxNameLength = 256;

    private readonly MemberToolComparisonRow[] _rows;
    private readonly bool _hasBaseline;
    private readonly object _identity = new();

    internal MemberToolComparison(MemberToolSnapshot current, MemberToolSnapshot? baseline)
    {
        ArgumentNullException.ThrowIfNull(current);
        _hasBaseline = baseline is not null;
        // Validate the entire bounded union before serving page one. Some JSON
        // numbers can be parsed but cannot be compared by JsonElement.DeepEquals.
        // Retain only the derived rows, never the source snapshots or a partial diff.
        try
        {
            _rows = current.Names.Union(baseline?.Names ?? [], StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(name => CompareName(name, current, baseline)).ToArray();
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            throw MemberToolDefinitions.InvalidListing();
        }
    }

    internal MemberToolComparisonPage GetPage(int pageSize, Continuation? continuation = null)
    {
        if (pageSize is < 1 or > MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        var start = continuation?.OffsetFor(_identity) ?? 0;
        var end = Math.Min(start + pageSize, _rows.Length);
        var next = end < _rows.Length ? new Continuation(_identity, end) : null;
        return new(Array.AsReadOnly(_rows[start..end]), _rows.Length, _hasBaseline, next);
    }

    /// <summary>
    /// In-process continuation scoped to one comparison instance. It retains
    /// only an identity marker and position, and cannot keep the evidence alive.
    /// </summary>
    internal sealed class Continuation(object identity, int offset)
    {
        private readonly object _identity = identity;
        private readonly int _offset = offset;

        internal int OffsetFor(object identity)
        {
            if (!ReferenceEquals(identity, _identity))
                throw new ArgumentException("Continuation belongs to a different comparison.", "continuation");
            return _offset;
        }
    }

    private static MemberToolComparisonRow CompareName(string name, MemberToolSnapshot latest, MemberToolSnapshot? previous)
    {
        var current = latest.DefinitionOf(name);
        var baseline = previous?.DefinitionOf(name);
        var changes = MemberToolDefinitionChanges.None;
        MemberToolComparisonStatus status;
        if (previous is null)
            status = MemberToolComparisonStatus.NoBaseline;
        else if (current is null)
            status = MemberToolComparisonStatus.Removed;
        else if (baseline is null)
            status = MemberToolComparisonStatus.Added;
        else if (JsonElement.DeepEquals(current.Value, baseline.Value))
            status = latest.GenerationOf(name) == previous.GenerationOf(name)
                ? MemberToolComparisonStatus.EqualDefinition
                : MemberToolComparisonStatus.EqualDefinitionAfterGenerationChange;
        else
        {
            status = MemberToolComparisonStatus.ChangedDefinition;
            changes = FindChanges(current.Value, baseline.Value);
        }

        return new(
            name.Length <= MaxNameLength ? name : null,
            status,
            changes,
            SourceHints(current),
            SourceHints(baseline));
    }

    private static MemberToolDefinitionChanges FindChanges(JsonElement current, JsonElement baseline)
    {
        // Snapshot validation excludes duplicate properties. Index the prior fields
        // once so extension-heavy definitions need no repeated linear JSON lookups.
        var remaining = new Dictionary<string, JsonElement>(baseline.GetPropertyCount(), StringComparer.Ordinal);
        foreach (var property in baseline.EnumerateObject())
            remaining.Add(property.Name, property.Value);

        var changes = MemberToolDefinitionChanges.None;
        foreach (var property in current.EnumerateObject())
        {
            var name = property.Name;
            JsonElement? prior = remaining.Remove(name, out var value) ? value : null;
            if (!SameValue(property.Value, prior))
                changes |= ClassifyChange(name, property.Value, prior);
        }
        foreach (var (name, prior) in remaining)
            changes |= ClassifyChange(name, null, prior);

        return changes;
    }

    private static MemberToolDefinitionChanges ClassifyChange(string property, JsonElement? current, JsonElement? baseline) =>
        property switch
        {
            "inputSchema" => MemberToolDefinitionChanges.InputSchema,
            "outputSchema" => MemberToolDefinitionChanges.OutputSchema,
            "title" => MemberToolDefinitionChanges.Titles,
            "annotations" => SameValue(PropertyOf(current, "title"), PropertyOf(baseline, "title"))
                ? MemberToolDefinitionChanges.Annotations
                : MemberToolDefinitionChanges.Annotations | MemberToolDefinitionChanges.Titles,
            _ => MemberToolDefinitionChanges.Other
        };

    private static bool SameValue(JsonElement? current, JsonElement? baseline) =>
        current is { } currentValue && baseline is { } baselineValue
            ? JsonElement.DeepEquals(currentValue, baselineValue)
            : current is null && baseline is null;

    private static JsonElement? PropertyOf(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property)
            ? property
            : null;

    private static MemberToolSourceHints? SourceHints(JsonElement? definition)
    {
        if (definition is null) return null;
        var annotations = PropertyOf(definition, "annotations");
        return new MemberToolSourceHints(
            BooleanHint(annotations, "readOnlyHint"),
            BooleanHint(annotations, "destructiveHint"),
            BooleanHint(annotations, "idempotentHint"),
            BooleanHint(annotations, "openWorldHint"));
    }

    private static bool? BooleanHint(JsonElement? annotations, string name) =>
        PropertyOf(annotations, name)?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
}
