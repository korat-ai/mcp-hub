using System.Diagnostics;
using System.Diagnostics.Metrics;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Korat.Cloud.Observability;

internal enum MemberToolResponseOutcome
{
    Withheld,
    WriteInterrupted,
    WriteReturnedConfirmed,
    WriteReturnedConfirmationUnknown,
}

/// <summary>Opt-in operational signals for authenticated Space-MCP tool requests.</summary>
public sealed class SpaceMcpTelemetry(bool enabled) : IDisposable
{
    internal const string ExportToolOutcomesKey = "Korat:Cloud:SpaceMcp:ExportToolOutcomes";
    internal const string ExportToolLatencyKey = "Korat:Cloud:SpaceMcp:ExportToolLatency";
    internal const string ExportToolLogsKey = "Korat:Cloud:SpaceMcp:ExportToolLogs";
    internal const string SourceName = "Korat.Cloud.SpaceMcp";
    internal const string CallSpanName = "korat.space_mcp.tool.call";
    internal const string CallsName = "korat.space_mcp.tool.calls";
    internal const string DurationName = "korat.space_mcp.tool.duration";
    internal const string LatencyName = "korat.space_mcp.tool.latency.v1";
    internal const string MemberResponsesName = "korat.space_mcp.member.tool_responses";
    internal const string OutcomeKey = "korat.outcome";
    internal const string ReasonKey = "korat.reason";
    internal const string ResponseKey = "korat.response";
    internal const string DispatchReasonKey = "korat.dispatch.reason";

    private const string Unknown = "unknown";
    private static readonly ActivitySource Source = new(SourceName);
    private static readonly Meter Meter = new(SourceName);
    private static readonly Counter<long> Calls =
        Meter.CreateCounter<long>(CallsName, "{call}", "Authenticated Space-MCP tool calls.");
    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>(DurationName, "s", "Space-MCP tool call handling time after authentication and parsing.");
    private static readonly Counter<long> MemberResponses =
        Meter.CreateCounter<long>(MemberResponsesName, "{response}", "Buffered member Space-MCP tool response outcomes.");

    private readonly ServiceProvider? _toolLogServices;
    private readonly ILogger? _toolLogger;

    internal SpaceMcpTelemetry(bool enabled, ServiceProvider toolLogServices) : this(enabled)
    {
        try
        {
            _toolLogger = toolLogServices.GetRequiredService<ILoggerFactory>().CreateLogger(SourceName);
            _toolLogServices = toolLogServices;
        }
        catch (Exception)
        {
            try { toolLogServices.Dispose(); }
            catch (Exception) { /* Preserve the original initialization failure. */ }
            throw;
        }
    }

    internal bool Enabled { get; } = enabled;
    internal bool ToolLogsEnabled => _toolLogger is not null;

    public void Dispose() => _toolLogServices?.Dispose();

    internal static void AddCloudTelemetry(IServiceCollection services, IConfiguration configuration)
    {
        var hasCollector = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var exportToolOutcomes = hasCollector
            && bool.TryParse(configuration[ExportToolOutcomesKey], out var requested) && requested;
        var exportToolLatency = exportToolOutcomes
            && bool.TryParse(configuration[ExportToolLatencyKey], out var latencyRequested) && latencyRequested;
        var exportToolLogs = exportToolOutcomes
            && bool.TryParse(configuration[ExportToolLogsKey], out var logsRequested) && logsRequested;
        services.AddSingleton(provider =>
        {
            if (exportToolLogs)
            {
                try
                {
                    return new SpaceMcpTelemetry(exportToolOutcomes,
                        CreateToolLogServices(configuration, options => options.AddOtlpExporter((_, processor) =>
                            processor.ExportProcessorType = ExportProcessorType.Batch)));
                }
                catch (Exception)
                {
                    try
                    {
                        provider.GetService<ILogger<SpaceMcpTelemetry>>()?.LogWarning(
                            "Space MCP tool log export could not be initialized and has been disabled.");
                    }
                    catch (Exception) { /* An application logging failure must not prevent fallback. */ }
                }
            }

            return new SpaceMcpTelemetry(exportToolOutcomes);
        });
        if (!hasCollector)
            return;

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("korat-cloud"))
            .WithTracing(tracing =>
            {
                tracing.AddSource(KoratTelemetry.SourceName).AddOtlpExporter();
                if (exportToolOutcomes)
                    tracing.AddSource(SourceName);
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(KoratTelemetry.SourceName).AddOtlpExporter();
                if (exportToolOutcomes)
                    metrics.AddMeter(SourceName);
                if (exportToolLatency)
                    AddToolLatencyViews(metrics);
            });
    }

    internal static ServiceProvider CreateToolLogServices(IConfiguration configuration,
        Action<OpenTelemetryLoggerOptions> addExporter)
    {
        // Resolve OTLP options in this factory's own service collection. It has no
        // application providers. Own this collection explicitly so we can dispose
        // even if resolving its logger factory fails partway through initialization.
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Information);
            logging.AddOpenTelemetry(options =>
            {
                options.IncludeScopes = false;
                options.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("korat-cloud", autoGenerateServiceInstanceId: false));
                addExporter(options);
            });
        });
        return services.BuildServiceProvider();
    }

    private static void AddToolLatencyViews(MeterProviderBuilder metrics)
    {
        // Capture the exact instrument before the provider starts listening. Matching views
        // replace the implicit stream, so keep the original duration aggregation explicitly.
        var duration = Duration;
        metrics.AddView(instrument => ReferenceEquals(instrument, duration) ? new MetricStreamConfiguration() : null);
        metrics.AddView(instrument => ReferenceEquals(instrument, duration)
            ? new ExplicitBucketHistogramConfiguration
            {
                Name = LatencyName,
                TagKeys = [OutcomeKey],
                // Changing these bounds requires a new stream version for rolling upgrades.
                Boundaries =
                [
                    0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.125, 0.15, 0.2, 0.25, 0.275, 0.3,
                    0.4, 0.5, 0.75, 1, 1.5, 2, 3, 5, 10, 15, 30, 60,
                ],
            }
            : null);
    }

    internal void Record(SpaceMcpPrincipal principal, SpaceMcpToolCallReason reason, long started,
        string? serverId = null, string? toolId = null)
    {
        if (!Enabled)
            return;

        var (outcome, reasonName) = Classify(reason);
        var elapsed = Stopwatch.GetElapsedTime(started);
        if (_toolLogger is not null)
        {
            try
            {
                // The log is independent of span sampling and owns its attribute
                // collection, so span and metric listeners cannot modify it.
                _toolLogger.Log(LogLevel.Information, new EventId(0, CallSpanName),
                    CallAttributes(principal, outcome, reasonName, serverId, toolId), null,
                    static (_, _) => CallSpanName);
            }
            catch (Exception)
            {
                // A failure of the dedicated log provider must not prevent other signals or alter MCP results.
            }
        }

        try
        {
            var outcomeTag = new KeyValuePair<string, object?>(OutcomeKey, outcome);
            Calls.Add(1, outcomeTag);
            Duration.Record(elapsed.TotalSeconds, outcomeTag);
            var tags = CallAttributes(principal, outcome, reasonName, serverId, toolId);
            using var activity = Source.StartActivity(CallSpanName, ActivityKind.Internal,
                Activity.Current?.Context ?? default, tags, startTime: DateTimeOffset.UtcNow - elapsed);
            if (outcome == "failed")
                activity?.SetStatus(ActivityStatusCode.Error);
        }
        catch (Exception)
        {
            // A listener or exporter failure must never change the outcome returned by MCP.
        }
    }

    private static ActivityTagsCollection CallAttributes(SpaceMcpPrincipal principal, string outcome,
        string reasonName, string? serverId, string? toolId) => new()
    {
        { OutcomeKey, outcome },
        { ReasonKey, reasonName },
        { "korat.space.id", principal.SpaceId.Value },
        { "korat.caller.user.id", (principal.Member?.AccountId ?? principal.Owner.Value).ToString("D") },
        { "korat.caller.consumer.id", principal.ConsumerIdentity.Value },
        { "korat.application.id", principal.ApplicationId ?? Unknown },
        { "korat.upstream.identity", Unknown },
        { "mcp.server.id", serverId ?? Unknown },
        { "mcp.tool.id", toolId ?? Unknown },
    };

    internal void RecordMemberResponse(MemberToolResponseOutcome outcome, SpaceMcpToolCallReason reason)
    {
        if (!Enabled)
            return;

        var responseName = outcome switch
        {
            MemberToolResponseOutcome.Withheld => "withheld",
            MemberToolResponseOutcome.WriteInterrupted => "write_interrupted",
            MemberToolResponseOutcome.WriteReturnedConfirmed => "write_returned_confirmed",
            MemberToolResponseOutcome.WriteReturnedConfirmationUnknown => "write_returned_confirmation_unknown",
            _ => null,
        };
        if (responseName is null)
            return;

        try
        {
            MemberResponses.Add(1,
                new KeyValuePair<string, object?>(ResponseKey, responseName),
                new KeyValuePair<string, object?>(DispatchReasonKey, Classify(reason).Reason));
        }
        catch (Exception)
        {
            // A listener or exporter failure must never change the outcome returned by MCP.
        }
    }

    private static (string Outcome, string Reason) Classify(SpaceMcpToolCallReason reason) =>
        reason switch
        {
            SpaceMcpToolCallReason.Completed => ("succeeded", "completed"),
            SpaceMcpToolCallReason.AccessRequested => ("succeeded", "access_requested"),
            SpaceMcpToolCallReason.AlreadyGranted => ("succeeded", "already_granted"),
            SpaceMcpToolCallReason.SessionRequired => ("denied", "session_required"),
            SpaceMcpToolCallReason.SessionMismatch => ("denied", "session_mismatch"),
            SpaceMcpToolCallReason.NotInitialized => ("denied", "not_initialized"),
            SpaceMcpToolCallReason.UnresolvedTool => ("denied", "unresolved_tool"),
            SpaceMcpToolCallReason.GrantUnavailable => ("denied", "grant_unavailable"),
            SpaceMcpToolCallReason.InvalidRequest => ("failed", "invalid_request"),
            SpaceMcpToolCallReason.BackendUnavailable => ("failed", "backend_unavailable"),
            SpaceMcpToolCallReason.BackendError => ("failed", "backend_error"),
            SpaceMcpToolCallReason.MalformedBackendResponse => ("failed", "malformed_backend_response"),
            _ => ("failed", "internal_error"),
        };
}
