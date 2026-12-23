using System.Diagnostics;
using System.Diagnostics.Metrics;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Korat.Auth.Tests.SpaceMcp;

// ActivitySource and Meter listeners operate process-wide, including in the existing telemetry tests.
[CollectionDefinition(nameof(SpaceMcpToolLogTelemetryTests), DisableParallelization = true)]
public sealed class SpaceMcpToolLogTelemetryCollection;

[Collection(nameof(SpaceMcpToolLogTelemetryTests))]
public sealed class SpaceMcpToolLogTelemetryTests
{
    private const string Collector = "http://127.0.0.1:1";
    private const string PrivateValue = "private-synthetic-context";

    [Theory]
    [InlineData(null, "true", "true", false)]
    [InlineData(" ", "true", "true", false)]
    [InlineData(Collector, null, "true", false)]
    [InlineData(Collector, "false", "true", false)]
    [InlineData(Collector, "invalid", "true", false)]
    [InlineData(Collector, "true", null, false)]
    [InlineData(Collector, "true", "false", false)]
    [InlineData(Collector, "true", "invalid", false)]
    [InlineData(Collector, "true", "true", true)]
    public void DedicatedProviderRequiresBothOptInsAndCollector(string? collector, string? outcomes, string? logs,
        bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector,
            [SpaceMcpTelemetry.ExportToolOutcomesKey] = outcomes,
            [SpaceMcpTelemetry.ExportToolLogsKey] = logs,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        SpaceMcpTelemetry.AddCloudTelemetry(services, config);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expected, provider.GetRequiredService<SpaceMcpTelemetry>().ToolLogsEnabled);
        Assert.Empty(provider.GetServices<ILoggerProvider>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InvalidLogBatchSettingsLeaveToolOutcomesEnabled(bool withLogger, bool throwOnWarning)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = Collector,
            [SpaceMcpTelemetry.ExportToolOutcomesKey] = "true",
            [SpaceMcpTelemetry.ExportToolLogsKey] = "true",
            ["OTEL_BLRP_MAX_QUEUE_SIZE"] = "128",
            ["OTEL_BLRP_MAX_EXPORT_BATCH_SIZE"] = "512",
        }).Build();
        var services = new ServiceCollection();
        var warnings = new WarningLogger { ThrowOnWarning = throwOnWarning };
        if (withLogger)
            services.AddSingleton<ILogger<SpaceMcpTelemetry>>(warnings);
        SpaceMcpTelemetry.AddCloudTelemetry(services, config);
        using var provider = services.BuildServiceProvider();

        var telemetry = provider.GetRequiredService<SpaceMcpTelemetry>();
        Assert.True(telemetry.Enabled);
        Assert.False(telemetry.ToolLogsEnabled);
        Assert.Same(telemetry, provider.GetRequiredService<SpaceMcpTelemetry>());

        var calls = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, observer) =>
            {
                if (instrument.Name == SpaceMcpTelemetry.CallsName)
                    observer.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => calls++);
        listener.Start();
        telemetry.Record(Principal("client"), SpaceMcpToolCallReason.Completed, Stopwatch.GetTimestamp());
        Assert.Equal(1, calls);

        if (withLogger)
            Assert.Equal((LogLevel.Warning, "Space MCP tool log export could not be initialized and has been disabled.", (Exception?)null),
                Assert.Single(warnings.Records));
        else
            Assert.Empty(warnings.Records);
    }

    [Fact]
    public void LoggerCreationFailureDisposesThePrivateFactory()
    {
        var factory = new RejectingLoggerFactory();
        var privateServices = new ServiceCollection();
        privateServices.AddSingleton<ILoggerFactory>(_ => factory);
        var privateProvider = privateServices.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => new SpaceMcpTelemetry(true, privateProvider));

        Assert.True(factory.Disposed);
    }

    [Fact]
    public void CompletedAndDeniedAndFailedRecordsUseExactlyTheSafeAttributesWhenSpansAreSampledOut()
    {
        var processor = new CaptureProcessor();
        var logServices = LogServices(processor);
        using (var telemetry = new SpaceMcpTelemetry(true, logServices))
        {
            // Suppress span creation and mutate the trace tags before returning from the sampler.
            // The dedicated log must not depend on those listener-visible tags.
            var samples = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SpaceMcpTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    var tags = Assert.IsType<ActivityTagsCollection>(options.Tags);
                    tags["korat.reason"] = PrivateValue;
                    tags["private"] = PrivateValue;
                    samples++;
                    return ActivitySamplingResult.None;
                },
            };
            ActivitySource.AddActivityListener(listener);

            using var scope = logServices.GetRequiredService<ILoggerFactory>().CreateLogger("scope-fixture").BeginScope(PrivateValue);
            var owner = Principal("registered-client");
            var member = owner with
            {
                Member = new(Guid.NewGuid(), PrivateValue, Guid.NewGuid(), PrivateValue, PrivateValue,
                    owner.SpaceId.Value, PrivateValue, PrivateValue, owner.Owner.Value, PrivateValue),
            };

            // First record has no enclosing activity. Later records also have ambient context
            // carrying private tags, baggage and trace state.
            var previousActivity = Activity.Current;
            Activity.Current = null;
            try
            {
                telemetry.Record(owner, SpaceMcpToolCallReason.Completed, Stopwatch.GetTimestamp(), "server", "tool");
                using var ambient = new Activity("synthetic-parent").SetIdFormat(ActivityIdFormat.W3C)
                    .AddBaggage("private.baggage", PrivateValue).AddTag("private.tag", PrivateValue).Start();
                ambient.TraceStateString = "private=" + PrivateValue;
                telemetry.Record(member, SpaceMcpToolCallReason.GrantUnavailable, Stopwatch.GetTimestamp(), "member-server", "member-tool");
                telemetry.Record(owner with { ApplicationId = null }, SpaceMcpToolCallReason.BackendError,
                    Stopwatch.GetTimestamp());
            }
            finally
            {
                Activity.Current = previousActivity;
            }

            Assert.Equal(3, samples);
            Assert.Equal(3, processor.Records.Count);
            AssertRecord(processor.Records[0], owner, "succeeded", "completed", "server", "tool");
            Assert.Equal(default, processor.Records[0].TraceId);
            AssertRecord(processor.Records[1], member, "denied", "grant_unavailable", "member-server", "member-tool");
            AssertRecord(processor.Records[2], owner with { ApplicationId = null }, "failed", "backend_error", "unknown", "unknown");
        }

        Assert.True(processor.Disposed);
    }

    [Fact]
    public void DefaultTelemetryAndMemberResponseCounterDoNotEmitToolLogs()
    {
        var processor = new CaptureProcessor();
        using var telemetry = new SpaceMcpTelemetry(false, LogServices(processor));
        telemetry.Record(Principal("client"), SpaceMcpToolCallReason.Completed, Stopwatch.GetTimestamp());
        Assert.Empty(processor.Records);

        var enabledProcessor = new CaptureProcessor();
        using var enabled = new SpaceMcpTelemetry(true, LogServices(enabledProcessor));
        enabled.RecordMemberResponse(MemberToolResponseOutcome.Withheld, SpaceMcpToolCallReason.GrantUnavailable);
        Assert.Empty(enabledProcessor.Records);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void FailureInOneObservationPathDoesNotPreventTheOther(bool failLog, bool failMeter)
    {
        var processor = new CaptureProcessor { ThrowOnRecord = failLog };
        using var telemetry = new SpaceMcpTelemetry(true, LogServices(processor));
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, observer) =>
            {
                if (instrument.Name == SpaceMcpTelemetry.CallsName)
                    observer.EnableMeasurementEvents(instrument);
            },
        };
        var calls = 0;
        KeyValuePair<string, object?>[]? callTags = null;
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            calls++;
            callTags = tags.ToArray();
            if (failMeter)
                throw new InvalidOperationException(PrivateValue);
        });
        listener.Start();

        telemetry.Record(Principal("client"), SpaceMcpToolCallReason.Completed, Stopwatch.GetTimestamp());

        Assert.Single(processor.Records);
        Assert.Equal(1, calls);
        Assert.Equal(new KeyValuePair<string, object?>("korat.outcome", "succeeded"), Assert.Single(callTags!));
    }

    private static ServiceProvider LogServices(CaptureProcessor processor) => SpaceMcpTelemetry.CreateToolLogServices(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_RESOURCE_ATTRIBUTES"] = "private.resource=" + PrivateValue,
            ["OTEL_SERVICE_NAME"] = PrivateValue,
        }).Build(), options => options.AddProcessor(processor));

    private static SpaceMcpPrincipal Principal(string client) => new(new UserId(Guid.NewGuid()), SpaceId.New(), new ConsumerId("consumer"))
    {
        ApplicationId = client,
    };

    private static void AssertRecord(CapturedLog log, SpaceMcpPrincipal principal, string outcome, string reason,
        string server, string tool)
    {
        Assert.Equal("korat.space_mcp.tool.call", log.Body);
        Assert.Equal("Korat.Cloud.SpaceMcp", log.Category);
        Assert.Equal(0, log.EventId.Id);
        Assert.Equal("korat.space_mcp.tool.call", log.EventId.Name);
        Assert.Null(log.Exception);
        Assert.Null(log.TraceState);
        Assert.Empty(log.Scopes);
        Assert.Equal(new KeyValuePair<string, object>("service.name", "korat-cloud"), Assert.Single(log.Resource));
        var expected = new Dictionary<string, object?>
        {
            ["korat.outcome"] = outcome,
            ["korat.reason"] = reason,
            ["korat.space.id"] = principal.SpaceId.Value,
            ["korat.caller.user.id"] = (principal.Member?.AccountId ?? principal.Owner.Value).ToString("D"),
            ["korat.caller.consumer.id"] = principal.ConsumerIdentity.Value,
            ["korat.application.id"] = principal.ApplicationId ?? "unknown",
            ["korat.upstream.identity"] = "unknown",
            ["mcp.server.id"] = server,
            ["mcp.tool.id"] = tool,
        };
        Assert.Equal(expected.OrderBy(pair => pair.Key), log.Attributes.OrderBy(pair => pair.Key));
    }

    private sealed record CapturedLog(object? Body, string? Category, EventId EventId, Exception? Exception, string? TraceState,
        ActivityTraceId TraceId, Dictionary<string, object?> Attributes, KeyValuePair<string, object>[] Resource, List<object?> Scopes);

    private sealed class CaptureProcessor : BaseProcessor<LogRecord>
    {
        public List<CapturedLog> Records { get; } = [];
        public bool Disposed { get; private set; }
        public bool ThrowOnRecord { get; init; }

        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<object?>();
            data.ForEachScope(static (scope, list) => list.Add(scope.Scope), scopes);
            Records.Add(new(data.Body, data.CategoryName, data.EventId, data.Exception, data.TraceState, data.TraceId,
                data.Attributes!.ToDictionary(), ParentProvider.GetResource().Attributes.ToArray(), scopes));
            if (ThrowOnRecord)
                throw new InvalidOperationException(PrivateValue);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class WarningLogger : ILogger<SpaceMcpTelemetry>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = [];
        public bool ThrowOnWarning { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Records.Add((logLevel, formatter(state, exception), exception));
            if (ThrowOnWarning)
                throw new InvalidOperationException(PrivateValue);
        }
    }

    private sealed class RejectingLoggerFactory : ILoggerFactory
    {
        public bool Disposed { get; private set; }
        public ILogger CreateLogger(string categoryName) => throw new InvalidOperationException(PrivateValue);
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
    }
}
