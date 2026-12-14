using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Orleans;
using Orleans.Serialization;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class SpaceMcpTelemetryTests
{
    private const string RequestJson = """
        {"jsonrpc":"2.0","id":"private-rpc-id","method":"tools/call","params":{"name":"runbooks__read","arguments":{"note":"private-arguments"}}}
        """;
    private const string SessionHeader = "Mcp-Session-Id";
    private const string PrivateSession = "private-session-id";

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(" ", "true", false)]
    [InlineData("http://collector.example.invalid:4317", null, false)]
    [InlineData("http://collector.example.invalid:4317", "false", false)]
    [InlineData("http://collector.example.invalid:4317", "invalid-flag", false)]
    [InlineData("http://collector.example.invalid:4317", "true", true)]
    public void ToolOutcomesRequireCollectorAndExplicitOptIn(string? collector, string? enabled, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector,
            [SpaceMcpTelemetry.ExportToolOutcomesKey] = enabled,
        }).Build();
        var services = new ServiceCollection();
        SpaceMcpTelemetry.AddCloudTelemetry(services, configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expected, provider.GetRequiredService<SpaceMcpTelemetry>().Enabled);
        if (string.IsNullOrWhiteSpace(collector))
        {
            Assert.Null(provider.GetService<TracerProvider>());
            Assert.Null(provider.GetService<MeterProvider>());
        }
    }

    [Fact]
    public async Task SessionGateAndToolOutcomesEmitOnlyAllowlistedFieldsAndPreserveResponses()
    {
        using var signals = new RecordedSignals();
        var firstUser = Principal("synthetic-client");
        var secondUser = Principal("synthetic-client");
        var unspecifiedApp = Principal(null);
        var grain = new TestGrain
        {
            Binding = new(firstUser.ConsumerIdentity.Value, firstUser.SpaceId.Value),
            Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","result":{"content":[{"type":"text","text":"private-output"}]}}""",
                SpaceMcpToolCallReason.Completed, "trusted-server", new string('a', 64)),
        };

        var disabled = await Submit(Dispatcher(grain, enabled: false), firstUser);
        Assert.Equal((200, grain.Result.Response), disabled);
        Assert.Empty(signals.Spans);
        Assert.Empty(signals.Measurements);
        Assert.Equal(1, grain.LegacyCalls);

        Assert.Equal(disabled, await Submit(Dispatcher(grain), firstUser));
        Assert.Equal((404, ""), await Submit(Dispatcher(grain), secondUser));
        Assert.Equal((400, ""), await Submit(Dispatcher(grain), unspecifiedApp, session: null));
        Assert.Equal(1, grain.ObservedCalls);

        grain.Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","error":{"code":-32000,"message":"Server unavailable."}}""",
            SpaceMcpToolCallReason.GrantUnavailable, "trusted-server", new string('a', 64));
        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), firstUser));

        grain.Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","error":{"code":-32001,"message":"private-backend-error"}}""",
            SpaceMcpToolCallReason.BackendError, "trusted-server", new string('a', 64));
        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), firstUser));

        grain.DispatchFault = new InvalidOperationException("private-exception-text");
        Assert.Equal((500, ""), await Submit(Dispatcher(grain), firstUser));
        // The observed grain dispatch is never retried on the original RPC after a fault.
        Assert.Equal(1, grain.LegacyCalls);
        Assert.Equal(4, grain.ObservedCalls);

        Assert.Equal(["completed", "session_mismatch", "session_required", "grant_unavailable", "backend_error", "internal_error"],
            signals.Spans.Select(span => span[SpaceMcpTelemetry.ReasonKey]));
        Assert.Equal(firstUser.Owner.Value.ToString("D"), signals.Spans[0]["korat.caller.user.id"]);
        Assert.Equal(secondUser.Owner.Value.ToString("D"), signals.Spans[1]["korat.caller.user.id"]);
        Assert.Equal(firstUser.ConsumerIdentity.Value, signals.Spans[0]["korat.caller.consumer.id"]);
        Assert.Equal(secondUser.ConsumerIdentity.Value, signals.Spans[1]["korat.caller.consumer.id"]);
        Assert.Equal("synthetic-client", signals.Spans[0]["korat.application.id"]);
        Assert.Equal("unknown", signals.Spans[2]["korat.application.id"]);
        Assert.Equal("unknown", signals.Spans[1]["mcp.server.id"]);
        Assert.Equal("unknown", signals.Spans[1]["mcp.tool.id"]);

        foreach (var span in signals.Spans)
        {
            Assert.Equal("unknown", span["korat.upstream.identity"]);
            Assert.Equal(new[]
            {
                "korat.application.id", "korat.caller.consumer.id", "korat.caller.user.id", "korat.outcome",
                "korat.reason", "korat.space.id", "korat.upstream.identity", "mcp.server.id", "mcp.tool.id",
            }, span.Keys.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(span.Values, value => value?.ToString()?.Contains("private-", StringComparison.Ordinal) == true);
        }

        Assert.Equal(signals.Spans.Count * 2, signals.Measurements.Count);
        foreach (var (instrument, value, tags) in signals.Measurements)
        {
            var tag = Assert.Single(tags);
            Assert.Equal(SpaceMcpTelemetry.OutcomeKey, tag.Key);
            Assert.Contains((string)tag.Value!, new[] { "succeeded", "denied", "failed" });
            if (instrument == SpaceMcpTelemetry.CallsName)
                Assert.Equal(1, value);
            else
            {
                Assert.Equal(SpaceMcpTelemetry.DurationName, instrument);
                Assert.True(value >= 0);
            }
        }
    }

    [Fact]
    public async Task ThrowingTelemetryListenerLeavesOneSuccessfulDispatch()
    {
        var user = Principal("synthetic-client");
        var grain = new TestGrain
        {
            Binding = new(user.ConsumerIdentity.Value, user.SpaceId.Value),
            Result = new("""{"jsonrpc":"2.0","id":"private-rpc-id","result":{}}""", SpaceMcpToolCallReason.Completed),
        };
        using var listener = new MeterListener
        {
            InstrumentPublished = (meter, observer) =>
            {
                if (meter.Name == SpaceMcpTelemetry.CallsName)
                    observer.EnableMeasurementEvents(meter);
            },
        };
        var listenerCalls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            listenerCalls++;
            throw new InvalidOperationException("synthetic listener fault");
        });
        listener.Start();

        Assert.Equal((200, grain.Result.Response), await Submit(Dispatcher(grain), user));
        Assert.Equal(1, listenerCalls);
        Assert.Equal(1, grain.ObservedCalls);
        Assert.Equal(0, grain.LegacyCalls);
    }

    [Fact]
    public void ToolOutcomeRoundTripsThroughOrleansSerialization()
    {
        var services = new ServiceCollection();
        services.AddSerializer(builder => builder.AddAssembly(typeof(SpaceMcpToolCallResult).Assembly));
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<Serializer<SpaceMcpToolCallResult>>();
        var result = new SpaceMcpToolCallResult("""{"id":1,"result":{}}""",
            SpaceMcpToolCallReason.Completed, "synthetic-server", "synthetic-tool-id");

        Assert.Equal(result, serializer.Deserialize(serializer.SerializeToArray(result)));
    }

    [Fact]
    public void LegacyRelayHasNoMetricDimensionsOrRawToolAndDirectionFields()
    {
        using var signals = new RecordedSignals(KoratTelemetry.SourceName);

        new OpenTelemetryToolCallSink().Record(new("space", "server", "private-tool", "private-direction"));

        var metric = Assert.Single(signals.Measurements);
        Assert.Equal("korat.mcp.tool_calls", metric.Instrument);
        Assert.Equal(1, metric.Value);
        Assert.Empty(metric.Tags);
        var span = Assert.Single(signals.Spans);
        Assert.Equal(new[] { "korat.relay.direction", "korat.space.id", "mcp.server.id" },
            span.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("unknown", span["korat.relay.direction"]);
    }

    [Fact]
    public async Task StaleResolvedToolWithNoActiveGrantIsDeniedBeforeBackendAdmission()
    {
        var caller = Principal("synthetic-client");
        var server = new McpServer { Id = McpServerId.New(), SpaceId = caller.SpaceId };
        var grantQueries = 0;
        var repository = Stub<IMetadataRepository>((method, args) => method.Name switch
        {
            nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(server),
            nameof(IMetadataRepository.GetActiveGrantAsync) => MissingGrant(args!),
            _ => throw new NotSupportedException(method.Name),
        });
        var grain = InitializedGrain(caller, repository);
        Catalog(grain).SetGranted(server.Id.Value, "runbooks", "Synthetic", [new("runbooks__read", "read", "runbooks", null, null)]);

        var result = await grain.DispatchToolCallAsync(RequestJson);

        Assert.Equal(1, grantQueries);
        Assert.Equal(SpaceMcpToolCallReason.GrantUnavailable, result.Reason);
        Assert.Equal(server.Id.Value, result.ServerId);
        Assert.Equal("3316348dbadfb7b11c7c2ea235949419e23f9fa898ad2c198f999617912a9925", result.ToolId);
        Assert.Equal(JsonRpcMessage.Error(JsonRpcMessage.Parse(RequestJson).Id, -32000, "Server unavailable."), result.Response);
        Assert.False(Catalog(grain).HasGrantedServer(server.Id.Value));

        Task<Grant?> MissingGrant(object?[] args)
        {
            Assert.Equal(caller.SpaceId, args[0]);
            Assert.Equal(caller.ConsumerIdentity, args[1]);
            Assert.Equal(server.Id, args[2]);
            grantQueries++;
            return Task.FromResult<Grant?>(null);
        }
    }

    [Theory]
    [InlineData(true, KoratErrorCode.AccessDenied, SpaceMcpToolCallReason.GrantUnavailable)]
    [InlineData(false, KoratErrorCode.AccessDenied, SpaceMcpToolCallReason.GrantUnavailable)]
    [InlineData(false, KoratErrorCode.ServerUnavailable, SpaceMcpToolCallReason.BackendUnavailable)]
    public async Task LazyAdmissionKeepsAuthorizationOutcomeAfterInitialGrantCheck(
        bool pending, KoratErrorCode denial, SpaceMcpToolCallReason expected)
    {
        var caller = Principal("synthetic-client");
        var server = new McpServer { Id = McpServerId.New(), SpaceId = caller.SpaceId };
        var grantReads = 0;
        var repository = Stub<IMetadataRepository>((method, _) => method.Name switch
        {
            nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(server),
            nameof(IMetadataRepository.GetActiveGrantAsync) => ReadGrant(),
            _ => throw new NotSupportedException(method.Name),
        });
        AdmissionResult admissionResult = pending
            ? new AdmissionResult.Pending(AccessRequestId.New())
            : new AdmissionResult.Denied(KoratError.Message(denial));
        var admissionCalls = 0;
        var admission = Stub<ISessionAdmission>((method, args) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            Assert.Equal(server.Id, args![0]);
            Assert.Equal(caller.ConsumerIdentity, Assert.IsType<ConsumerPrincipal>(args[1]).ConsumerId);
            Assert.Equal(1, grantReads);
            admissionCalls++;
            return Task.FromResult(admissionResult);
        });
        var grain = InitializedGrain(caller, repository, admission);
        Catalog(grain).SetGranted(server.Id.Value, "runbooks", "Synthetic", [new("runbooks__read", "read", "runbooks", null, null)]);

        var result = await grain.DispatchToolCallAsync(RequestJson);

        Assert.Equal(1, admissionCalls);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(JsonRpcMessage.Error(JsonRpcMessage.Parse(RequestJson).Id, -32000, "Server unavailable."), result.Response);

        Task<Grant?> ReadGrant()
        {
            grantReads++;
            return Task.FromResult<Grant?>(new Grant { ApprovedDefinitionDigest = McpServerDefinition.Digest(server) });
        }
    }

    [Fact]
    public async Task DuplicateToolFieldReturnsTheSameRpcErrorWithTelemetryEnabled()
    {
        const string duplicate = """
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"one","name":"two"}}
            """;
        var caller = Principal("synthetic-client");
        var grain = InitializedGrain(caller);
        using var signals = new RecordedSignals();

        var ordinary = await Submit(Dispatcher(grain, enabled: false), caller, request: duplicate);
        var observed = await Submit(Dispatcher(grain), caller, request: duplicate);

        Assert.Equal((200, JsonRpcMessage.Error(JsonRpcMessage.Parse(duplicate).Id, -32603, "internal error")), ordinary);
        Assert.Equal(ordinary, observed);
        Assert.Equal("failed", Assert.Single(signals.Spans)[SpaceMcpTelemetry.OutcomeKey]);
    }

    [Theory]
    [InlineData("""{"id":"backend","result":{"content":[]}}""", SpaceMcpToolCallReason.Completed)]
    [InlineData("""{"id":"backend","result":{"isError":true,"content":[{"type":"text","text":"private-result"}]}}""", SpaceMcpToolCallReason.BackendError)]
    [InlineData("""{"id":"backend","error":{"code":-32001,"message":"private-error","data":{"message":"private-data"}}}""", SpaceMcpToolCallReason.BackendError)]
    [InlineData("""{"id":"backend","result":[] }""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":"invalid"}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"isError":"true"}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"isError":null}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[null,42]}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[{}],"isError":true}}""", SpaceMcpToolCallReason.MalformedBackendResponse)]
    [InlineData("""{"id":"backend","result":{"content":[],"structuredContent":{"status":"ok"},"isError":false}}""", SpaceMcpToolCallReason.Completed)]
    public void BackendStatusDoesNotAlterTheReframedResult(string json, SpaceMcpToolCallReason expected)
    {
        var msg = JsonRpcMessage.Parse(RequestJson);
        var (response, reason) = SpaceMcpAggregatorGrain.ReframeToolResponse(msg, "server", JsonRpcMessage.Parse(json));

        Assert.Equal(expected, reason);
        var actual = System.Text.Json.Nodes.JsonNode.Parse(response)!;
        Assert.Equal("2.0", actual["jsonrpc"]!.GetValue<string>());
        Assert.Equal("private-rpc-id", actual["id"]!.GetValue<string>());
        var backend = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        if (backend["result"] is System.Text.Json.Nodes.JsonArray)
        {
            Assert.Equal(JsonRpcMessage.Error(msg.Id, -32603, "malformed backend response"), response);
        }
        else
        {
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(backend["result"], actual["result"]));
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(backend["error"], actual["error"]));
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initialized")]
    private static extern ref bool Initialized(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spaceId")]
    private static extern ref SpaceId Space(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_consumerIdentity")]
    private static extern ref ConsumerId Consumer(SpaceMcpAggregatorGrain grain);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_catalog")]
    private static extern ref AggregateCatalog Catalog(SpaceMcpAggregatorGrain grain);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_binding")]
    private static extern ref SpaceMcpBinding? Binding(SpaceMcpAggregatorGrain grain);

    private static SpaceMcpAggregatorGrain InitializedGrain(
        SpaceMcpPrincipal caller, IMetadataRepository? repository = null, ISessionAdmission? admission = null)
    {
        // Seed only session-local state. No silo, relay session or upstream is started.
        var grain = new SpaceMcpAggregatorGrain(admission!, null!, null!, repository!, null!, null!,
            NullLogger<SpaceMcpAggregatorGrain>.Instance);
        Initialized(grain) = true;
        Space(grain) = caller.SpaceId;
        Consumer(grain) = caller.ConsumerIdentity;
        Binding(grain) = new(caller.ConsumerIdentity.Value, caller.SpaceId.Value);
        return grain;
    }

    private static SpaceMcpPrincipal Principal(string? client)
    {
        var space = SpaceId.New();
        var user = new UserId(Guid.NewGuid());
        return new(user, space, SpaceMcpConsumerIdentity.DeriveOAuth(client ?? "fixture", user, space))
        {
            ApplicationId = client,
        };
    }

    private static SpaceMcpDispatcher Dispatcher(ISpaceMcpAggregatorGrain grain, bool enabled = true) => new(
        null!, null!, null!, Stub<IClusterClient>((method, _) =>
            method.Name == nameof(IClusterClient.GetGrain) ? grain : throw new NotSupportedException(method.Name)),
        new SpaceMcpOptions(), null!, null!, NullLogger<SpaceMcpDispatcher>.Instance, new(enabled));

    private static async Task<(int Status, string Body)> Submit(
        SpaceMcpDispatcher dispatcher, SpaceMcpPrincipal user, string? session = PrivateSession, string request = RequestJson)
    {
        var ctx = new DefaultHttpContext();
        if (session is not null)
            ctx.Request.Headers[SessionHeader] = session;
        using var body = new MemoryStream();
        ctx.Response.Body = body;
        await dispatcher.HandleSessionPostAsync(ctx, user, JsonRpcMessage.Parse(request), request, CancellationToken.None);
        return (ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static T Stub<T>(Func<MethodInfo, object?[]?, object?> invoke) where T : class
    {
        var stub = DispatchProxy.Create<T, InterfaceStub>();
        ((InterfaceStub)(object)stub).Handler = invoke;
        return stub;
    }

    public class InterfaceStub : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private sealed class TestGrain : ISpaceMcpAggregatorGrain
    {
        public SpaceMcpBinding? Binding { get; init; }
        public SpaceMcpToolCallResult Result { get; set; } = null!;
        public Exception? DispatchFault { get; set; }
        public int LegacyCalls { get; private set; }
        public int ObservedCalls { get; private set; }

        public Task<SpaceMcpBinding?> GetBindingAsync() => Task.FromResult(Binding);

        public Task<string?> DispatchAsync(string jsonRpc)
        {
            LegacyCalls++;
            return Task.FromResult(Result.Response);
        }

        public Task<SpaceMcpToolCallResult> DispatchToolCallAsync(string jsonRpc)
        {
            ObservedCalls++;
            return DispatchFault is { } fault ? Task.FromException<SpaceMcpToolCallResult>(fault) : Task.FromResult(Result);
        }

        public Task<string> InitializeAsync(SpaceMcpSessionContext ctx, string json) => throw new NotSupportedException();
        public Task<long> NextListChangedAsync(long knownCursor) => throw new NotSupportedException();
        public Task<SpaceMcpNotifications> NextNotificationsAsync(long knownCursor, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task TerminateAsync() => throw new NotSupportedException();
        public Task OnDeliveryAsync(string sessionId, byte[] payload, uint enc, string? reason) =>
            throw new NotSupportedException();
    }

    private sealed class RecordedSignals : IDisposable
    {
        public List<Dictionary<string, object?>> Spans { get; } = [];
        public List<(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = [];
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters;

        public RecordedSignals(string sourceName = SpaceMcpTelemetry.SourceName)
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = span =>
                {
                    Spans.Add(span.TagObjects.ToDictionary());
                },
            };
            ActivitySource.AddActivityListener(_activities);

            _meters = new MeterListener
            {
                InstrumentPublished = (metric, listener) =>
                {
                    if (metric.Meter.Name == sourceName)
                        listener.EnableMeasurementEvents(metric);
                },
            };
            _meters.SetMeasurementEventCallback<long>((metric, value, tags, _) => Measurements.Add((metric.Name, value, tags.ToArray())));
            _meters.SetMeasurementEventCallback<double>((metric, value, tags, _) => Measurements.Add((metric.Name, value, tags.ToArray())));
            _meters.Start();
        }

        public void Dispose()
        {
            _meters.Dispose();
            _activities.Dispose();
        }
    }
}
