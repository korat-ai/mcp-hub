using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Korat.Publisher;

public sealed class PublisherBuilder
{
    private static readonly JsonSerializerOptions HandlerJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private readonly Dictionary<string, PublishedTool> _tools = new(StringComparer.Ordinal);

    /// <summary>Registers a handler that takes a JSON object and returns text or a structured JSON object.</summary>
    public PublisherBuilder AddHandler<TRequest, TResult>(
        Tool tool,
        Func<TRequest, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return AddTool(tool, async (request, cancellationToken) =>
        {
            TRequest? input;
            try
            {
                var json = JsonSerializer.SerializeToElement(request.Arguments ?? new Dictionary<string, JsonElement>());
                input = json.Deserialize<TRequest>(HandlerJson);
            }
            catch (JsonException)
            {
                return PublisherEndpoint.ToolError("Invalid tool arguments.");
            }

            if (input is null)
                return PublisherEndpoint.ToolError("Invalid tool arguments.");

            var output = await handler(input, cancellationToken).ConfigureAwait(false);
            if (output is string text)
                return PublisherEndpoint.TextResult(text);

            var jsonOutput = JsonSerializer.SerializeToElement(output, HandlerJson);
            if (jsonOutput.ValueKind != JsonValueKind.Object)
                return PublisherEndpoint.ToolError("The tool did not return a JSON object.");

            var result = PublisherEndpoint.TextResult(jsonOutput.GetRawText());
            result.StructuredContent = jsonOutput;
            return result;
        });
    }

    /// <summary>Freezes the catalog and shares one concurrency limit across its admitted sessions.</summary>
    public PublisherEndpoint Build(string name, int maxConcurrentCalls = 4, TimeSpan? callTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128)
            throw new ArgumentException("The publisher name is too long.", nameof(name));
        if (_tools.Count == 0)
            throw new InvalidOperationException("At least one tool must be published.");
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentCalls, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxConcurrentCalls, 128);

        var timeout = callTimeout ?? TimeSpan.FromSeconds(30);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(callTimeout));

        return new PublisherEndpoint(name, new(_tools, StringComparer.Ordinal), maxConcurrentCalls, timeout);
    }

    internal PublisherBuilder AddTool(
        Tool tool,
        Func<CallToolRequestParams, CancellationToken, ValueTask<CallToolResult>> call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!IsToolName(tool.Name))
            throw new ArgumentException("Expected a valid MCP tool name.", nameof(tool));
        if (tool.InputSchema.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected an MCP input schema object.", nameof(tool));
#pragma warning disable MCPEXP001 // Reject task extensions that this publisher does not negotiate.
        if (tool.Execution is not null)
            throw new ArgumentException("Publisher tools do not advertise task execution.", nameof(tool));
#pragma warning restore MCPEXP001
        if (_tools.Count >= PublisherEndpoint.MaxTools)
            throw new InvalidOperationException("The publisher tool catalog is full.");

        var snapshot = JsonSerializer.SerializeToElement(tool, McpJsonUtilities.DefaultOptions);
        if (!_tools.TryAdd(tool.Name, new PublishedTool(snapshot, call)))
            throw new ArgumentException("The tool name is already published.", nameof(tool));
        return this;
    }

    internal static bool IsToolName(string? name) =>
        name is { Length: > 0 and <= 128 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal sealed record PublishedTool(
        JsonElement Definition,
        Func<CallToolRequestParams, CancellationToken, ValueTask<CallToolResult>> Call);
}
