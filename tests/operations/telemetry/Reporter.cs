using System.Diagnostics;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Korat.Auth.Tests.Telemetry;

// Opt-in exporter fixture: emits synthetic observation facts without starting a host.
public sealed class DeliveryReporter
{
    [SkippableFact]
    public async Task ExportToLocalCollector()
    {
        var role = Environment.GetEnvironmentVariable("REPORTER_ROLE");
        var directory = Environment.GetEnvironmentVariable("REPORTER_DIR");
        if (role is null && directory is null)
            throw new SkipException("Run through tests/operations/telemetry/check.py.");

        var (baseline, changed) = role switch
        {
            "a" => (2, 3),
            "b" => (7, 6),
            "off" => (11, 13),
            _ => throw new InvalidOperationException("Missing or invalid reporter role."),
        };
        ReporterFixture.ValidateEnvironment(directory);

        var enabled = role != "off";
        // Different reported durations and volumes distinguish a per-call mean
        // from an unweighted average of process means. No delay or call is needed.
        var durationTicks = role == "a" ? Stopwatch.Frequency / 10 : Stopwatch.Frequency / 4;
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        Assert.Equal(enabled ? "true" : null, config[SpaceMcpTelemetry.ExportToolOutcomesKey]);
        using var provider = ReporterFixture.BuildProvider(config);
        var meter = provider.GetRequiredService<MeterProvider>();
        var tracer = provider.GetRequiredService<TracerProvider>();
        var telemetry = provider.GetRequiredService<SpaceMcpTelemetry>();
        Assert.Equal(enabled, telemetry.Enabled);

        // Deliberately recognizable, synthetic span-only identifiers.
        var canary = $"MONITOR_TEST_PRIVATE_{role}_";
        var owner = new UserId(Guid.NewGuid());
        var space = new SpaceId(canary + "space");
        var consumer = new ConsumerId(canary + "consumer");
        var server = canary + "server";
        var tool = canary + "tool";
        var principal = new SpaceMcpPrincipal(owner, space, consumer)
        {
            ApplicationId = canary + "application",
            Member = new(Guid.NewGuid(), canary + "authorization", Guid.NewGuid(),
                canary + "application", canary + "client", space.Value, server,
                canary + "grant", owner.Value, canary + "stamp"),
        };

        EmitBatch(baseline);
        ReporterFixture.FlushAndSignal(meter, tracer, directory!, "baseline");
        await ReporterFixture.WaitForPhase(directory!, "changed", 90);

        EmitBatch(changed);
        if (role == "b")
            telemetry.RecordMemberResponse(MemberToolResponseOutcome.WriteInterrupted, SpaceMcpToolCallReason.Completed);
        ReporterFixture.FlushAndSignal(meter, tracer, directory!, "changed");
        await ReporterFixture.WaitForPhase(directory!, "repeat", 90);

        // Export the same cumulative values again, without any new observations.
        ReporterFixture.FlushAndSignal(meter, tracer, directory!, "repeat");

        void EmitBatch(int count)
        {
            KoratTelemetry.ToolCalls.Add(count);
            for (var i = 0; i < count; i++)
            {
                EmitResponse(MemberToolResponseOutcome.WriteReturnedConfirmed,
                    SpaceMcpToolCallReason.Completed, SpaceMcpToolCallReason.Completed);
                EmitResponse(MemberToolResponseOutcome.Withheld,
                    SpaceMcpToolCallReason.Completed, SpaceMcpToolCallReason.GrantUnavailable);
                EmitResponse(MemberToolResponseOutcome.WriteReturnedConfirmationUnknown,
                    SpaceMcpToolCallReason.Completed, SpaceMcpToolCallReason.Completed);
                EmitResponse(MemberToolResponseOutcome.WriteReturnedConfirmed,
                    SpaceMcpToolCallReason.BackendError, SpaceMcpToolCallReason.BackendError);
            }
        }

        void EmitResponse(MemberToolResponseOutcome response, SpaceMcpToolCallReason dispatch,
            SpaceMcpToolCallReason completion)
        {
            telemetry.RecordMemberResponse(response, dispatch);
            telemetry.Record(principal, completion, Stopwatch.GetTimestamp() - durationTicks, server, tool);
        }

    }
}

internal static class ReporterFixture
{
    internal static void ValidateEnvironment(string? directory)
    {
        Assert.True(directory is not null && Path.IsPathFullyQualified(directory) &&
            Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any(),
            "Reporter requires an empty absolute working directory.");

        var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var target) &&
            target.Scheme == "http" && target.Host == "127.0.0.1" && target.Port > 0 &&
            target.AbsolutePath == "/" && string.IsNullOrEmpty(target.UserInfo) &&
            string.IsNullOrEmpty(target.Query) && string.IsNullOrEmpty(target.Fragment),
            "Reporter requires an HTTP loopback collector endpoint.");
        Assert.True(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL") == "grpc",
            "Reporter requires OTLP/gRPC.");

        // Signal-specific endpoints or proxy settings could redirect the exporter.
        // Keep the resource identity assigned by the SDK and reject external overrides.
        Assert.False(Environment.GetEnvironmentVariables().Keys.OfType<string>().Any(name =>
            name.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase) &&
            name is not ("OTEL_EXPORTER_OTLP_ENDPOINT" or "OTEL_EXPORTER_OTLP_PROTOCOL" or
                "OTEL_METRIC_EXPORT_INTERVAL")), "Unexpected OpenTelemetry settings.");
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)), "Unexpected proxy settings.");
    }

    internal static ServiceProvider BuildProvider(IConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        SpaceMcpTelemetry.AddCloudTelemetry(services, config);
        return services.BuildServiceProvider();
    }

    internal static void FlushAndSignal(MeterProvider meter, TracerProvider tracer, string directory, string phase)
    {
        Assert.True(meter.ForceFlush(10000), "Metrics flush failed.");
        Assert.True(tracer.ForceFlush(10000), "Traces flush failed.");
        using var marker = new FileStream(Path.Combine(directory, phase + ".ready"),
            FileMode.CreateNew, FileAccess.Write);
    }

    internal static async Task WaitForPhase(string directory, string phase, int timeoutSeconds)
    {
        var deadline = Stopwatch.StartNew();
        var marker = Path.Combine(directory, phase + ".go");
        while (!File.Exists(marker))
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(timeoutSeconds), "Timed out awaiting reporter phase.");
            await Task.Delay(100);
        }
    }
}
