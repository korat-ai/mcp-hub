using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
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

// Opt-in reporter for the latency histogram and its rolling-upgrade coverage.
public sealed class LatencyReporter
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [SkippableFact]
    public async Task ExportToLocalCollector()
    {
        var role = Environment.GetEnvironmentVariable("REPORTER_ROLE");
        var directory = Environment.GetEnvironmentVariable("REPORTER_DIR");
        if (role is null && directory is null)
            throw new SkipException("Run through the latency collector check in tests/operations/telemetry.");

        var (baseline, changed) = role switch
        {
            "a" => (2, 3),
            "b" => (7, 6),
            "replacement" => (17, 4),
            "legacy" => (11, 3),
            "off" => (23, 3),
            _ => throw new InvalidOperationException("Missing or invalid latency reporter role."),
        };
        ReporterFixture.ValidateEnvironment(directory);

        var outcomesEnabled = role != "off";
        var latencyRequested = role != "legacy";
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        Assert.Equal(outcomesEnabled ? "true" : null, config[SpaceMcpTelemetry.ExportToolOutcomesKey]);
        Assert.Equal(latencyRequested ? "true" : null, config[SpaceMcpTelemetry.ExportToolLatencyKey]);
        using var provider = ReporterFixture.BuildProvider(config);
        var meter = provider.GetRequiredService<MeterProvider>();
        var tracer = provider.GetRequiredService<TracerProvider>();
        var telemetry = provider.GetRequiredService<SpaceMcpTelemetry>();
        Assert.Equal(outcomesEnabled, telemetry.Enabled);

        // Observe the original duration instrument to derive exact bucket counts
        // independently of the SDK aggregation and OTLP export. Capture bounded
        // outcomes only, so scheduling jitter is accounted for without emitting IDs.
        var observations = new List<Observation>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == SpaceMcpTelemetry.SourceName &&
                instrument.Name == SpaceMcpTelemetry.DurationName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == SpaceMcpTelemetry.OutcomeKey && tag.Value is string outcome &&
                    outcome is "succeeded" or "failed" or "denied")
                    observations.Add(new Observation(outcome, seconds));
        });
        listener.Start();

        var canary = $"MONITOR_TEST_PRIVATE_{role}_";
        var principal = new SpaceMcpPrincipal(new UserId(Guid.NewGuid()), new SpaceId(canary + "space"),
            new ConsumerId(canary + "consumer"))
        {
            ApplicationId = canary + "application",
        };
        var server = canary + "server";
        var tool = canary + "tool";

        var slow = role is "b" or "replacement";
        var succeededTicks = Stopwatch.Frequency * (slow ? 260 : 110) / 1000;
        var failedTicks = Stopwatch.Frequency * (slow ? 2500 : 1250) / 1000;
        var deniedTicks = Stopwatch.Frequency * 70;

        EmitBatch(baseline, "baseline");
        await ReporterFixture.WaitForPhase(directory!, "changed", 240);

        EmitBatch(changed, "changed");
        await ReporterFixture.WaitForPhase(directory!, "repeat", 240);

        Assert.Empty(observations);
        ReporterFixture.FlushAndSignal(meter, tracer, directory!, "repeat");

        void EmitBatch(int count, string phase)
        {
            KoratTelemetry.ToolCalls.Add(count);
            for (var i = 0; i < count; i++)
            {
                // The first call may include JIT overhead. Start with an
                // observation already beyond the last explicit bucket.
                Emit(SpaceMcpToolCallReason.GrantUnavailable, deniedTicks);
                Emit(SpaceMcpToolCallReason.Completed, succeededTicks);
                Emit(SpaceMcpToolCallReason.BackendError, failedTicks);
            }

            Assert.Equal(outcomesEnabled ? count * 3 : 0, observations.Count);
            using (var stream = new FileStream(Path.Combine(directory!, phase + ".json"),
                       FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, observations, WebJson);
            observations.Clear();
            ReporterFixture.FlushAndSignal(meter, tracer, directory!, phase);
        }

        void Emit(SpaceMcpToolCallReason reason, long durationTicks)
        {
            telemetry.Record(principal, reason, Stopwatch.GetTimestamp() - durationTicks, server, tool);
        }
    }

    private sealed record Observation(string Outcome, double Seconds);
}
