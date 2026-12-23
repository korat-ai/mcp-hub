using System.Diagnostics;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Korat.Auth.Tests.Telemetry;

// Opt-in reporter for the dedicated tool outcome log exporter. The installation
// identifiers deliberately overlap while the caller and registration IDs differ.
public sealed class LogReporter
{
    [SkippableFact]
    public void ExportToLocalCollector()
    {
        var role = Environment.GetEnvironmentVariable("REPORTER_ROLE");
        var directory = Environment.GetEnvironmentVariable("REPORTER_DIR");
        if (role is null && directory is null)
            throw new SkipException("Run through the log collector check in tests/operations/telemetry.");

        var roleId = role switch
        {
            "a" => "a",
            "b" => "b",
            "off" => "c",
            "logs-only" => "d",
            _ => throw new InvalidOperationException("Missing or invalid log reporter role."),
        };
        ReporterFixture.ValidateEnvironment(directory);

        // Validate all signal switches before creating any exporters. The negative
        // controls each omit exactly one of the switches required for tool logs.
        var outcomesEnabled = role != "logs-only";
        var logsRequested = role != "off";
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        Assert.Equal(outcomesEnabled ? "true" : null, config[SpaceMcpTelemetry.ExportToolOutcomesKey]);
        Assert.Equal(logsRequested ? "true" : null, config[SpaceMcpTelemetry.ExportToolLogsKey]);
        Assert.Null(config[SpaceMcpTelemetry.ExportToolLatencyKey]);

        var owner = new UserId(Guid.Parse($"0000000{roleId}-0000-0000-0000-000000000001"));
        var employee = Guid.Parse($"0000000{roleId}-0000-0000-0000-000000000002");
        var space = new SpaceId("sp_log_overlap");
        const string server = "srv_log_overlap";
        const string tool = "3316348dbadfb7b11c7c2ea235949419e23f9fa898ad2c198f999617912a9925";
        var sharedClient = $"oauth-{role}-shared";
        var canary = $"PRIVATE_INPUT_{role}_";

        SpaceMcpPrincipal Member(string client, string consumer)
        {
            var pin = new MemberServicePin(Guid.NewGuid(), canary + "authorization", employee,
                canary + "internal_application", client, space.Value, server, canary + "grant",
                owner.Value, canary + "stamp");
            return new SpaceMcpPrincipal(owner, space, new ConsumerId(consumer))
            {
                ApplicationId = pin.ClientId,
                Member = pin,
            };
        }

        var ownerPrincipal = new SpaceMcpPrincipal(owner, space, new ConsumerId("cagg_log_owner"))
        {
            ApplicationId = sharedClient,
        };
        var firstMember = Member(sharedClient, "cagg_log_member_1");
        var secondMember = Member($"oauth-{role}-member-2", "cagg_log_member_2");

        using (var provider = ReporterFixture.BuildProvider(config))
        {
            var meter = provider.GetRequiredService<MeterProvider>();
            var tracer = provider.GetRequiredService<TracerProvider>();
            var telemetry = provider.GetRequiredService<SpaceMcpTelemetry>();
            Assert.Equal(outcomesEnabled, telemetry.Enabled);
            Assert.Equal(outcomesEnabled && logsRequested, telemetry.ToolLogsEnabled);

            var appLogger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Synthetic.Application");
            var observed = new List<(ActivityTraceId TraceId, bool Recorded)>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SpaceMcpTelemetry.SourceName,
                // Observe sampled and unsampled activities without upgrading the SDK's sampling decision.
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
                ActivityStopped = activity => observed.Add((activity.TraceId, activity.Recorded)),
            };
            ActivitySource.AddActivityListener(listener);

            Emit(1, ownerPrincipal, SpaceMcpToolCallReason.Completed, true, server, tool);
            Emit(2, firstMember, SpaceMcpToolCallReason.GrantUnavailable, false);
            Emit(3, secondMember, SpaceMcpToolCallReason.BackendError, true, server, tool);

            if (outcomesEnabled)
                Assert.Equal(new[] { (TraceId(1), true), (TraceId(2), false), (TraceId(3), true) }, observed);
            else
                Assert.Empty(observed);

            ReporterFixture.FlushAndSignal(meter, tracer, directory!, "baseline");
            ReporterFixture.FlushAndSignal(meter, tracer, directory!, "repeat");

            void Emit(int sequence, SpaceMcpPrincipal principal, SpaceMcpToolCallReason reason,
                bool sampled, string? serverId = null, string? toolId = null)
            {
                using var parent = new Activity("Synthetic.Request")
                    .SetIdFormat(ActivityIdFormat.W3C)
                    .SetParentId(TraceId(sequence), ActivitySpanId.CreateRandom(),
                        sampled ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None)
                    .Start();
                Assert.Equal(TraceId(sequence), parent.TraceId);
                Assert.Equal(sampled, parent.Recorded);
                parent.TraceStateString = "private=" + canary + "trace_state";
                parent.AddBaggage("private-baggage", canary + "baggage");
                parent.AddTag("private-tag", canary + "activity");
                using var scope = appLogger.BeginScope(new Dictionary<string, object>
                {
                    ["private-scope"] = canary + "scope",
                });
                appLogger.LogError("Synthetic ordinary application log {PrivateInput}", canary + "application_log");
                telemetry.Record(principal, reason, Stopwatch.GetTimestamp(), serverId, toolId);
            }

            ActivityTraceId TraceId(int sequence) =>
                ActivityTraceId.CreateFromString($"0000000{roleId}{sequence:x24}".AsSpan());
        }

        // Disposal must drain the private batched log provider. There is no sleep
        // or log-specific flush before the receiver verifies the final records.
        using var marker = new FileStream(Path.Combine(directory!, "shutdown.ready"),
            FileMode.CreateNew, FileAccess.Write);
    }
}
