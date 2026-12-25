using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Korat.Cloud.Web.Spaces;

internal sealed class EmployeeActionFieldsDto
{
    private const int MaxProperties = 256;
    private const int MaxItems = 3;
    private const int MaxNameLength = 32;

    private static readonly EmployeeActionFieldsDto UnavailableSummary = new() { Unavailable = true };

    private EmployeeActionFieldsDto() { }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Unavailable { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<EmployeeActionFieldDto>? Items { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? OmittedCount { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? OtherChanges { get; private init; }

    internal static EmployeeActionFieldsDto Create(JsonElement current, JsonElement previous, string schemaName)
    {
        if (schemaName is not ("inputSchema" or "outputSchema")) return UnavailableSummary;
        try
        {
            var latest = ReadSchema(current, schemaName);
            var prior = ReadSchema(previous, schemaName);
            if (latest is null || prior is null) return UnavailableSummary;

            var items = new List<EmployeeActionFieldDto>(MaxItems);
            var omittedCount = 0;
            foreach (var name in latest.Properties.Keys.Union(prior.Properties.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var hasPrevious = prior.Properties.TryGetValue(name, out var previousDefinition);
                var hasCurrent = latest.Properties.TryGetValue(name, out var currentDefinition);
                bool? previousRequired = hasPrevious ? prior.Required.Contains(name) : null;
                bool? currentRequired = hasCurrent ? latest.Required.Contains(name) : null;
                var definitionChanged = hasCurrent && hasPrevious && !JsonElement.DeepEquals(previousDefinition, currentDefinition);
                if (!definitionChanged && previousRequired == currentRequired) continue;

                if (items.Count == MaxItems || !IsDisplayName(name))
                    omittedCount++;
                else
                    items.Add(new(name, previousRequired, currentRequired, definitionChanged));
            }

            return new()
            {
                Items = items.AsReadOnly(),
                OmittedCount = omittedCount,
                OtherChanges = HasOtherChanges(latest, prior)
            };
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            // A comparison may reach a number that the complete-definition check
            // skipped after an earlier difference. Never return a partial summary.
            return UnavailableSummary;
        }
    }

    private sealed record Schema(
        Dictionary<string, JsonElement> Properties,
        Dictionary<string, JsonElement> OtherKeywords,
        HashSet<string> Required,
        List<string>? RequiredOrder);

    private static Schema? ReadSchema(JsonElement definition, string schemaName)
    {
        if (definition.ValueKind != JsonValueKind.Object) return null;
        JsonElement schema = default;
        foreach (var property in definition.EnumerateObject())
        {
            if (!property.NameEquals(schemaName)) continue;
            if (schema.ValueKind != JsonValueKind.Undefined) return null;
            schema = property.Value;
        }
        if (schema.ValueKind != JsonValueKind.Object
            || schema.GetPropertyCount() > MaxProperties
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || properties.GetPropertyCount() > MaxProperties)
            return null;

        if (schema.TryGetProperty("type", out var type)
            && (type.ValueKind != JsonValueKind.String || !type.ValueEquals("object"))) return null;

        var fields = new Dictionary<string, JsonElement>(properties.GetPropertyCount(), StringComparer.Ordinal);
        foreach (var field in properties.EnumerateObject())
        {
            if (field.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False)
                || !fields.TryAdd(field.Name, field.Value)) return null;
        }

        var requiredNames = new HashSet<string>(StringComparer.Ordinal);
        List<string>? requiredOrder = null;
        if (schema.TryGetProperty("required", out var required))
        {
            if (required.ValueKind != JsonValueKind.Array || required.GetArrayLength() > MaxProperties) return null;
            requiredOrder = new(required.GetArrayLength());
            foreach (var item in required.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name
                    || !fields.ContainsKey(name) || !requiredNames.Add(name)) return null;
                requiredOrder.Add(name);
            }
        }

        // References and composition keywords are opaque constraints. Only the
        // immediate explicit properties and their required membership are interpreted.
        var remaining = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var schemaKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in schema.EnumerateObject())
        {
            if (!schemaKeys.Add(property.Name)) return null;
            if (property.Name is not ("properties" or "required")) remaining.Add(property.Name, property.Value);
        }

        return new(fields, remaining, requiredNames, requiredOrder);
    }

    private static bool HasOtherChanges(Schema latest, Schema prior)
    {
        // Removing or adding required members explains membership changes. Any
        // reordering among the retained members or an explicit empty array still
        // accounts for structural changes that the individual items cannot express.
        var otherChanges = latest.Required.Count == 0 && prior.Required.Count == 0
            && (latest.RequiredOrder is null) != (prior.RequiredOrder is null);
        var previousCommon = (prior.RequiredOrder ?? []).Where(latest.Required.Contains);
        var currentCommon = (latest.RequiredOrder ?? []).Where(prior.Required.Contains);
        if (!previousCommon.SequenceEqual(currentCommon, StringComparer.Ordinal)) otherChanges = true;

        if (latest.OtherKeywords.Count != prior.OtherKeywords.Count) otherChanges = true;
        foreach (var (name, value) in latest.OtherKeywords)
        {
            if (!prior.OtherKeywords.TryGetValue(name, out var previousValue) || !JsonElement.DeepEquals(value, previousValue))
                otherChanges = true;
        }
        return otherChanges;
    }

    private static bool IsDisplayName(string name)
    {
        if (EmployeeActionSourceDto.DisplayText(name, MaxNameLength) is null) return false;
        var first = true;
        foreach (var rune in name.EnumerateRunes())
        {
            var valid = Rune.IsLetter(rune) || rune.Value == '_'
                || (!first && (Rune.IsDigit(rune) || rune.Value == '-'));
            if (!valid) return false;
            first = false;
        }
        return true;
    }

    public override string ToString() => nameof(EmployeeActionFieldsDto);
}

internal sealed record EmployeeActionFieldDto(
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? PreviousRequired,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? CurrentRequired,
    bool DefinitionChanged)
{
    public override string ToString() => nameof(EmployeeActionFieldDto);
}
