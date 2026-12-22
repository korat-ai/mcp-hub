using System.Text.Json.Nodes;

namespace Korat.Mcp;

/// <summary>
/// Р32: how a namespaced aggregate tool name resolves.
///
/// <para>The CLI aggregator emits every member; the Cloud's Space-MCP endpoint emits only
/// <see cref="Tool"/> and <see cref="RequestAccess"/> and deliberately drops the rest — a shared
/// cloud session has no CLI process to upgrade and no per-session control tools to expose. The
/// enum is shared anyway rather than split: it is one vocabulary with two speakers, and splitting
/// it would mean two <c>RouteKind</c> types whose members must be kept in correspondence by hand,
/// which is the failure this decision exists to remove.</para>
/// </summary>
public enum RouteKind
{
    /// <summary>A live backend tool call.</summary>
    Tool,
    /// <summary>The synthetic "request access to X" stub for an ungranted server.</summary>
    RequestAccess,
    /// <summary>CLI only: the synthetic "update korat" tool, present when an upgrade is available.</summary>
    Upgrade,
    /// <summary>CLI only: compatibility tool listing for hosts that do not hot-reload dynamic tools.</summary>
    ControlListTools,
    /// <summary>CLI only: call an aggregate tool by name, for hosts without refreshed schemas.</summary>
    ControlCallTool,
    /// <summary>CLI only: request access through the compatibility path.</summary>
    ControlRequestAccess,
}

/// <summary>
/// Р32: where a namespaced tool name routes. <see cref="ServerId"/> is always the plain
/// (non-namespaced) <c>McpServerId.Value</c>; <see cref="Slug"/> identifies the backend session in
/// the aggregator's per-slug index; <see cref="OriginalName"/> is the tool name as the backend
/// itself knows it (null for <see cref="RouteKind.RequestAccess"/>).
///
/// <para>Named ToolRoute, not Route: the Cloud host imports
/// <c>Microsoft.AspNetCore.Routing</c>, whose own <c>Route</c> would collide. A bare "Route" was
/// also simply less true — this routes a tool NAME, it is not an HTTP route.</para>
/// </summary>
public sealed record ToolRoute(RouteKind Kind, string? Slug, string? OriginalName, string? ServerId);

/// <summary>
/// Р32: one tool as an aggregator knows it — the namespaced name it is exposed under, the name the
/// backend answers to, and the schema/description to republish.
/// </summary>
public sealed record ToolInfo(
    string NamespacedName,
    string OriginalName,
    string Slug,
    JsonObject? Schema,
    string? Description)
{
    /// <summary>Upstream tool title, distinct from the routing name.</summary>
    public string? Title { get; init; }

    /// <summary>Upstream annotations.title, independent of the top-level title.</summary>
    public string? AnnotationTitle { get; init; }

    // Advisory upstream MCP annotations. Null means the service did not provide a valid value.
    // Neither these hints nor the titles establish authorization or verified tool behavior.
    public bool? ReadOnlyHint { get; init; }
    public bool? DestructiveHint { get; init; }
    public bool? IdempotentHint { get; init; }
    public bool? OpenWorldHint { get; init; }

    /// <summary>Capture the supported upstream metadata and retain the original routing name.</summary>
    public static ToolInfo? FromBackend(string slug, JsonObject tool)
    {
        var name = tool["name"]?.GetValue<string>();
        if (string.IsNullOrEmpty(name)) return null;

        var description = tool["description"]?.GetValue<string>();
        var schema = (tool["inputSchema"] as JsonObject)?.DeepClone() as JsonObject;
        var annotations = tool["annotations"] as JsonObject;
        return new ToolInfo(
            ToolNamespacer.Namespaced(slug, name),
            name,
            slug,
            schema,
            description)
        {
            Title = ReadString(tool["title"]),
            AnnotationTitle = ReadString(annotations?["title"]),
            ReadOnlyHint = ReadBoolean(annotations?["readOnlyHint"]),
            DestructiveHint = ReadBoolean(annotations?["destructiveHint"]),
            IdempotentHint = ReadBoolean(annotations?["idempotentHint"]),
            OpenWorldHint = ReadBoolean(annotations?["openWorldHint"]),
        };
    }

    /// <summary>Build a fresh aggregate tool definition without sharing mutable JSON nodes.</summary>
    public JsonObject ToCatalogTool(string displayName)
    {
        var tool = new JsonObject
        {
            ["name"] = NamespacedName,
            ["description"] = $"[{displayName}] {Description ?? ""}",
            ["inputSchema"] = Schema is not null
                ? (JsonObject)Schema.DeepClone()
                : new JsonObject { ["type"] = "object" }
        };
        if (Title is { } title)
            tool["title"] = title;

        var annotations = new JsonObject();
        if (AnnotationTitle is { } annotationTitle)
            annotations["title"] = annotationTitle;
        if (ReadOnlyHint is { } readOnly)
            annotations["readOnlyHint"] = readOnly;
        if (DestructiveHint is { } destructive)
            annotations["destructiveHint"] = destructive;
        if (IdempotentHint is { } idempotent)
            annotations["idempotentHint"] = idempotent;
        if (OpenWorldHint is { } openWorld)
            annotations["openWorldHint"] = openWorld;
        if (annotations.Count > 0)
            tool["annotations"] = annotations;

        return tool;
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;

    private static bool? ReadBoolean(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) ? result : null;
}
