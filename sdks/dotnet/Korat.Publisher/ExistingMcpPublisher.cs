using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Korat.Publisher;

public static class ExistingMcpPublisher
{
    public const int MaxDiscoveryPages = 8;
    private const int MaxDiscoveredTools = 256;
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Snapshots an explicit tool allowlist from a connected, host-owned MCP client.</summary>
    public static async Task<PublisherEndpoint> CreateAsync(
        string name,
        McpClient upstream,
        IEnumerable<string> allowedTools,
        int maxConcurrentCalls = 4,
        TimeSpan? callTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(allowedTools);

        string[] names = allowedTools.Take(PublisherEndpoint.MaxTools + 1).ToArray();
        var allowed = names.ToHashSet(StringComparer.Ordinal);
        if (names.Length is 0 or > PublisherEndpoint.MaxTools ||
            allowed.Count != names.Length ||
            names.Any(tool => !PublisherBuilder.IsToolName(tool)))
            throw new ArgumentException("An explicit, unique tool allowlist is required.", nameof(allowedTools));

        var builder = new PublisherBuilder();
        try
        {
            await AddAllowedToolsAsync(builder, upstream, allowed, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The upstream can include its command line, diagnostics or credentials in its errors.
            throw new InvalidOperationException("Publisher could not load the selected upstream tools.");
        }

        return builder.Build(name, maxConcurrentCalls, callTimeout);
    }

    private static async Task AddAllowedToolsAsync(
        PublisherBuilder builder,
        McpClient upstream,
        HashSet<string> allowed,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DiscoveryTimeout);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        for (var pageIndex = 0; pageIndex < MaxDiscoveryPages; pageIndex++)
        {
            var page = await upstream.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, deadline.Token)
                .ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();

            var json = JsonSerializer.SerializeToElement(page, McpJsonUtilities.DefaultOptions);
            if (PublisherEndpoint.ExceedsBodyLimit(json) || page.Tools.Count > MaxDiscoveredTools - seenNames.Count)
                throw new InvalidOperationException();

            foreach (var tool in page.Tools)
            {
                if (!seenNames.Add(tool.Name))
                    throw new InvalidOperationException();
                if (!allowed.Contains(tool.Name))
                    continue;
#pragma warning disable MCPEXP001 // Reject tools that cannot accept a regular MCP call.
                if (tool.Execution?.TaskSupport == ToolTaskSupport.Required)
                    throw new InvalidOperationException();
#pragma warning restore MCPEXP001

                // Forward only the reviewed catalog surface and synchronous calls.
                builder.AddTool(new Tool
                {
                    Name = tool.Name,
                    Title = tool.Title,
                    Description = tool.Description,
                    InputSchema = tool.InputSchema,
                    OutputSchema = tool.OutputSchema,
                    Annotations = tool.Annotations,
                }, (request, ct) => CallAsync(upstream, request, ct));
            }

            cursor = page.NextCursor;
            if (cursor is null)
            {
                if (!allowed.IsSubsetOf(seenNames))
                    throw new InvalidOperationException();

                return;
            }

            if (cursor.Length == 0 || !cursors.Add(cursor))
                break;
        }

        throw new InvalidOperationException();
    }

    private static async ValueTask<CallToolResult> CallAsync(
        McpClient upstream,
        CallToolRequestParams request,
        CancellationToken cancellationToken)
    {
        var response = await CallUpstreamAsync(upstream, request, cancellationToken).ConfigureAwait(false);
#pragma warning disable MCPEXP001 // A task-only response cannot finish a regular MCP call.
        if (response.IsError == true || response.Task is not null)
            return PublisherEndpoint.ToolError("Upstream tool call failed.");
#pragma warning restore MCPEXP001

        return new CallToolResult
        {
            Content = response.Content,
            StructuredContent = response.StructuredContent,
        };
    }

    private static async Task<CallToolResult> CallUpstreamAsync(
        McpClient upstream,
        CallToolRequestParams request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestId = new RequestId(Guid.NewGuid().ToString("N"));
        using var lifetime = new CancellationTokenSource();
        var pending = upstream.SendRequestAsync<CallToolRequestParams, CallToolResult>(
            RequestMethods.ToolsCall,
            new CallToolRequestParams { Name = request.Name, Arguments = request.Arguments },
            requestId: requestId,
            cancellationToken: lifetime.Token).AsTask();

        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A local cancellation alone can stop the caller's wait before the SDK sends its notification.
            using var sendDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await upstream.SendNotificationAsync(NotificationMethods.CancelledNotification,
                    new CancelledNotificationParams { RequestId = requestId },
                    cancellationToken: sendDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The upstream may already be disconnected. Never replay a cancelled call.
            }
            finally
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                // Observe the task even if the downstream stopped waiting earlier.
                await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            throw;
        }
    }
}
