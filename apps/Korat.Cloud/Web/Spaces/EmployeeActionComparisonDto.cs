using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Cloud.Mcp.Space;

namespace Korat.Cloud.Web.Spaces;

internal sealed record EmployeeActionComparisonDto(
    int Offset,
    int TotalCount,
    bool HasBaseline,
    IReadOnlyList<EmployeeActionRowDto> Rows,
    string? Next,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? UnfilteredTotalCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ChangesOnly = false)
{
    internal const int PageSize = 20;

    internal static EmployeeActionComparisonDto Create(
        MemberToolSnapshot current, MemberToolSnapshot? previous, int offset, Func<int, string> continuation,
        string? query = null, bool changesOnly = false)
    {
        if (offset < 0 || offset % PageSize != 0)
            throw new InvalidDataException("Invalid action comparison offset.");

        // Construction compares the entire bounded union before any page can escape.
        var comparison = new MemberToolComparison(current, previous);
        if (query is not null || changesOnly)
            return Search(comparison, current, previous, offset, continuation, query, changesOnly);

        var page = comparison.GetPage(PageSize);
        if (offset != 0 && offset >= page.TotalCount)
            throw new InvalidDataException("Invalid action comparison offset.");

        for (var start = 0; start < offset; start += PageSize)
            page = comparison.GetPage(PageSize, page.Next);

        var rows = page.Rows.Select(row => EmployeeActionRowDto.Create(row, current, previous)).ToArray();
        return new(offset, page.TotalCount, page.HasBaseline, rows,
            page.Next is null ? null : continuation(offset + PageSize));
    }

    private static EmployeeActionComparisonDto Search(MemberToolComparison comparison,
        MemberToolSnapshot current, MemberToolSnapshot? previous, int offset, Func<int, string> continuation,
        string? query, bool changesOnly)
    {
        // Match only the final display projection, including its suppression rules.
        // Count the entire ordered union, but retain only the requested result page.
        var rows = new List<EmployeeActionRowDto>(PageSize);
        var matchedCount = 0;
        var page = comparison.GetPage(MemberToolComparison.MaxPageSize);
        while (true)
        {
            foreach (var candidate in page.Rows)
            {
                if (changesOnly && candidate.Status is not (MemberToolComparisonStatus.Added or
                    MemberToolComparisonStatus.ChangedDefinition or MemberToolComparisonStatus.Removed)) continue;
                var row = EmployeeActionRowDto.Create(candidate, current, previous);
                if (query is not null && !Matches(row.Name) && !Matches(row.Current?.Title) && !Matches(row.Previous?.Title)) continue;
                if (matchedCount >= offset && rows.Count < PageSize) rows.Add(row);
                matchedCount++;
            }
            if (page.Next is null) break;
            page = comparison.GetPage(MemberToolComparison.MaxPageSize, page.Next);
        }
        if (offset != 0 && offset >= matchedCount)
            throw new InvalidDataException("Invalid action comparison offset.");

        return new(offset, matchedCount, page.HasBaseline, rows,
            offset + PageSize < matchedCount ? continuation(offset + PageSize) : null, page.TotalCount, changesOnly);

        bool Matches(string? text) => query is not null && text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    public override string ToString() =>
        $"{nameof(EmployeeActionComparisonDto)} {{ Offset = {Offset}, TotalCount = {TotalCount}, HasBaseline = {HasBaseline} }}";
}

internal sealed record EmployeeActionRowDto(
    string? Name,
    string Status,
    IReadOnlyList<string> Changes,
    EmployeeActionSourceDto? Current,
    EmployeeActionSourceDto? Previous)
{
    internal static EmployeeActionRowDto Create(
        MemberToolComparisonRow row, MemberToolSnapshot current, MemberToolSnapshot? previous)
    {
        var name = EmployeeActionSourceDto.DisplayText(row.Name, MemberToolComparison.MaxNameLength);
        var status = row.Status switch
        {
            MemberToolComparisonStatus.NoBaseline => "noBaseline",
            MemberToolComparisonStatus.Added => "added",
            MemberToolComparisonStatus.Removed => "removed",
            MemberToolComparisonStatus.EqualDefinition => "same",
            MemberToolComparisonStatus.EqualDefinitionAfterGenerationChange => "sameAfterGap",
            MemberToolComparisonStatus.ChangedDefinition => "changed",
            _ => throw new InvalidDataException("Invalid action comparison status.")
        };

        var changes = new List<string>(5);
        if (row.Status == MemberToolComparisonStatus.ChangedDefinition)
        {
            if (row.Changes.HasFlag(MemberToolDefinitionChanges.InputSchema)) changes.Add("inputSchema");
            if (row.Changes.HasFlag(MemberToolDefinitionChanges.OutputSchema)) changes.Add("outputSchema");
            if (row.Changes.HasFlag(MemberToolDefinitionChanges.Titles)) changes.Add("titles");
            if (row.Changes.HasFlag(MemberToolDefinitionChanges.Annotations)) changes.Add("annotations");
            if (row.Changes.HasFlag(MemberToolDefinitionChanges.Other)) changes.Add("other");
        }

        return new(name, status, changes,
            EmployeeActionSourceDto.Create(row.CurrentHints, name is null ? null : current.DefinitionOf(name)),
            EmployeeActionSourceDto.Create(row.BaselineHints, name is null ? null : previous?.DefinitionOf(name)));
    }

    public override string ToString() =>
        $"{nameof(EmployeeActionRowDto)} {{ NameIsSuppressed = {Name is null}, Status = {Status} }}";
}

internal sealed record EmployeeActionSourceDto(
    string? Title,
    bool? ReadOnlyHint,
    bool? DestructiveHint,
    bool? IdempotentHint,
    bool? OpenWorldHint)
{
    private const int MaxTitleLength = 160;

    internal static EmployeeActionSourceDto? Create(MemberToolSourceHints? hints, JsonElement? definition)
    {
        if (hints is not { } source) return null;

        var title = PropertyOf(definition, "title") ?? PropertyOf(PropertyOf(definition, "annotations"), "title");
        return new(title is { ValueKind: JsonValueKind.String } value
                ? DisplayText(value.GetString(), MaxTitleLength)
                : null,
            source.ReadOnlyHint, source.DestructiveHint, source.IdempotentHint, source.OpenWorldHint);
    }

    private static JsonElement? PropertyOf(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property)
            ? property
            : null;

    // Preserve exact UTF-16 text, or suppress it completely. Reject control and
    // formatting characters, invisible fillers/selectors and nonstandard scalar
    // values that make it difficult to distinguish names in a plain-text display.
    internal static string? DisplayText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength) return null;

        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse
                || (Rune.IsWhiteSpace(rune) && rune.Value != ' ')
                || rune == Rune.ReplacementChar
                || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0
                    or >= 0x180B and <= 0x180F
                    or >= 0xFE00 and <= 0xFE0F
                    or >= 0xE0100 and <= 0xE01EF)
                return null;
        }

        return value;
    }

    public override string ToString() => $"{nameof(EmployeeActionSourceDto)} {{ TitleIsSuppressed = {Title is null} }}";
}
