using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Korat.Publisher;

public sealed class PublisherEndpoint
{
    public const string ContractVersion = "1";
    public const int MaxTools = 32;
    public const int MaxToolBodyBytes = 128 * 1024;

    private readonly string _name;
    private readonly Dictionary<string, PublisherBuilder.PublishedTool> _tools;
    private readonly JsonElement _catalog;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _callTimeout;

    internal PublisherEndpoint(
        string name,
        Dictionary<string, PublisherBuilder.PublishedTool> tools,
        int maxConcurrentCalls,
        TimeSpan callTimeout)
    {
        _name = name;
        _tools = tools;
        _catalog = SnapshotCatalog(tools.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value.Definition));

        if (ExceedsBodyLimit(_catalog))
            throw new InvalidOperationException("The publisher catalog is too large.");

        _slots = new SemaphoreSlim(maxConcurrentCalls);
        _callTimeout = callTimeout;
    }

    internal static JsonElement SnapshotCatalog(IEnumerable<JsonElement> definitions) =>
        JsonSerializer.SerializeToElement(new ListToolsResult
        {
            Tools = definitions.Select(d => d.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!).ToList(),
        }, McpJsonUtilities.DefaultOptions);

    /// <summary>Serves tools over one admitted message session until disconnect or cancellation.</summary>
    public async Task RunAsync(PublisherMessageTransport transport, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transport.Attach());
        await using var server = McpServer.Create(transport, new()
        {
            ServerInfo = new Implementation { Name = _name, Version = ContractVersion },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) =>
                    ValueTask.FromResult(_catalog.Deserialize<ListToolsResult>(McpJsonUtilities.DefaultOptions)!),
                CallToolHandler = (context, ct) => CallAsync(context.Params, ct),
            },
        });
        await server.RunAsync(session.Token).ConfigureAwait(false);
    }

    private async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? request, CancellationToken cancellationToken)
    {
        if (request?.Name is null || !_tools.TryGetValue(request.Name, out var tool))
            return ToolError("Unknown publisher tool.");
#pragma warning disable MCPEXP001 // Reject task extensions that this publisher does not negotiate.
        if (request.Task is not null)
            return ToolError("Publisher tools do not accept MCP task requests.");
#pragma warning restore MCPEXP001

        var arguments = JsonSerializer.SerializeToElement(request.Arguments);
        if (ExceedsBodyLimit(arguments))
            return ToolError("Tool arguments exceed the size limit.");

        cancellationToken.ThrowIfCancellationRequested();
        if (!_slots.Wait(0, cancellationToken))
            return ToolError("Publisher is at capacity.");

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_callTimeout);
        var callToken = deadline.Token;
        // Keep the slot occupied until the handler exits, even after the client stops waiting.
        var pending = Task.Run(() => InvokeAsync(tool, request, deadline, callToken), CancellationToken.None);
        try
        {
            // Keep the response deadline independent of callbacks registered by the handler.
            var result = await pending.WaitAsync(_callTimeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!callToken.IsCancellationRequested)
                return result;
        }
        catch (TimeoutException)
        {
            // The worker retains its slot and receives cancellation from its own deadline.
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ToolError("Publisher tool call timed out.");
    }

    private async Task<CallToolResult> InvokeAsync(
        PublisherBuilder.PublishedTool tool,
        CallToolRequestParams request,
        CancellationTokenSource deadline,
        CancellationToken callToken)
    {
        try
        {
            callToken.ThrowIfCancellationRequested();
            var result = await tool.Call(request, callToken).ConfigureAwait(false);
            var json = JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions);
            return ExceedsBodyLimit(json) ? ToolError("Tool result exceeds the size limit.") : result;
        }
        catch (Exception)
        {
            return ToolError("Publisher tool call failed.");
        }
        finally
        {
            deadline.Dispose();
            _slots.Release();
        }
    }

    internal static bool ExceedsBodyLimit(JsonElement element) =>
        Encoding.UTF8.GetByteCount(element.GetRawText()) > MaxToolBodyBytes;

    internal static CallToolResult TextResult(string text) => new()
    {
        Content = [new TextContentBlock { Text = text }],
    };

    internal static CallToolResult ToolError(string message) => new()
    {
        Content = [new TextContentBlock { Text = message }],
        IsError = true,
    };
}
