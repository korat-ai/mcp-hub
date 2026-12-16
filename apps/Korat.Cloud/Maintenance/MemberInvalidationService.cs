using System.Diagnostics.Metrics;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;

namespace Korat.Cloud.Maintenance;

// Recovery must outlive the ability to issue new approvals. Keep it separate
// from both the browser switches and the worker that discovers expired rows.
internal sealed class MemberInvalidationService(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<MemberInvalidationService> logger) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Busy = TimeSpan.FromMilliseconds(100);
    private static readonly Counter<long> Turns = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.turns", "{turn}", "Scheduled employee session recovery attempts.");
    private static readonly Counter<long> PublisherStops = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.publisher.stops", "{observation}", "Local publisher stop records seen on saved recovery pages.");
    private static readonly Counter<long> HttpStops = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.http.stops", "{observation}", "Local HTTP stop evidence seen on saved recovery pages.");
    private static readonly Counter<long> ResponseHandles = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.response.handles", "{observation}", "Employee response history per handle on saved recovery pages.");
    private static readonly Counter<long> ReceiverStops = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.receiver.stops", "{observation}", "Original Space receivers on saved recovery pages.");
    private static readonly Counter<long> Registrations = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.registrations", "{observation}", "Employee consumer registrations on saved recovery pages.");

    private static readonly Counter<long> TransferHandles = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.transfer.handles", "{observation}", "Inter-node transfer history per handle on saved recovery pages.");
    private static readonly Counter<long> OpeningHistories = KoratTelemetry.Meter.CreateCounter<long>(
        "korat.member.recovery.openings", "{observation}", "Original opening history at the end of a saved grant scan.");

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Organizations:MemberRecoveryEnabled")) return;

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<MemberInvalidationQueue>();
        services.TryAddScoped(sp => new MemberSessionInvalidation(
            sp.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
            sp.GetRequiredService<IClusterClient>(),
            sp.GetRequiredService<SessionTerminator>()));
        var completion = configuration.GetValue<bool>("Organizations:MemberCompletionEnabled");
        services.TryAddScoped(sp => new MemberInvalidationRunner(
            sp.GetRequiredService<MemberInvalidationQueue>(),
            sp.GetRequiredService<MemberSessionInvalidation>(),
            sp.GetRequiredService<OrganizationPublications>()) { CompletionEnabled = completion });
        services.AddHostedService<MemberInvalidationService>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = Idle;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(delay, clock, stoppingToken);
            delay = Idle;
            try
            {
                // Await one page at a time. Leave room inside the default
                // 30-second claim for the checkpoint after a 10-second page.
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(20));
                await using var scope = scopes.CreateAsyncScope();
                var runner = scope.ServiceProvider.GetRequiredService<MemberInvalidationRunner>();
                var turn = await runner.RunOnceAsync(budget.Token);
                if (turn is null)
                {
                    Record("idle");
                    continue;
                }
                if (!turn.Saved)
                {
                    Record("lost_claim");
                    logger.LogWarning("Member recovery lost its claim before saving progress.");
                    continue;
                }

                // A saved checkpoint allows the next organization to run.
                // No turn, even an empty pass, proves remote shutdown.
                delay = Busy;
                RecordObservations(PublisherStops, turn.Page.PendingPublisherStops, "pending");
                RecordObservations(PublisherStops, turn.Page.ConfirmedPublisherStops, "confirmed");
                RecordObservations(HttpStops, turn.Page.PendingHttpStops, "pending");
                RecordObservations(HttpStops, turn.Page.ConfirmedHttpStops, "confirmed");
                RecordObservations(HttpStops, turn.Page.HttpWithoutRegisteredWork, "no_registered_work");
                RecordObservations(ResponseHandles, turn.Page.PendingResponses, "pending");
                RecordObservations(ResponseHandles, turn.Page.ReturnedResponses, "returned");
                RecordObservations(ResponseHandles, turn.Page.HandlesWithoutResponses, "no_writes");
                RecordObservations(ResponseHandles, turn.Page.UnknownResponses, "unknown");
                RecordObservations(ReceiverStops, turn.Page.PendingReceivers, "pending");
                RecordObservations(ReceiverStops, turn.Page.BlockedReceivers, "blocked");
                RecordObservations(ReceiverStops, turn.Page.DrainedReceivers, "drained");
                RecordObservations(ReceiverStops, turn.Page.UnknownReceivers, "unknown");
                RecordObservations(Registrations, turn.Page.ClosedRegistrations, "closed");
                RecordObservations(Registrations, turn.Page.UnknownRegistrations, "unknown");
                RecordObservations(TransferHandles, turn.Page.HandlesWithoutTransfers, "no_transfers");
                RecordObservations(TransferHandles, turn.Page.SettledTransfers, "all_settled");
                RecordObservations(TransferHandles, turn.Page.PendingTransfers, "pending");
                RecordObservations(TransferHandles, turn.Page.UnknownTransfers, "unknown");
                if (turn.Page.Openings is { } history)
                    RecordObservations(OpeningHistories, 1, history switch
                    {
                        MemberOpeningRecovery.OpeningHistory.NoOpenings => "no_openings",
                        MemberOpeningRecovery.OpeningHistory.Recorded => "recorded",
                        MemberOpeningRecovery.OpeningHistory.AwaitingRetirement => "awaiting_retirement",
                        _ => "unknown"
                    });
                Record(turn.Completed ? "completed" :
                    turn.Page.Openings is MemberOpeningRecovery.OpeningHistory.Unknown or
                        MemberOpeningRecovery.OpeningHistory.AwaitingRetirement ||
                    turn.Page.PendingTransfers > 0 || turn.Page.UnknownTransfers > 0 ||
                    turn.Page.Unknown > 0 || turn.Page.PendingResponses > 0 || turn.Page.UnknownRegistrations > 0 ||
                    turn.Page.PendingReceivers > 0 || turn.Page.UnknownReceivers > 0 ? "uncertain" : "checkpointed");
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // A claim interrupted before save becomes eligible again on
                // expiry. Do not leak peer or database details into the log.
                Record("failed");
                logger.LogWarning("Member recovery interrupted ({FailureType}). Will retry.", ex.GetType().Name);
            }
        }
    }

    private static void Record(string outcome)
    {
        try { Turns.Add(1, new KeyValuePair<string, object?>("korat.outcome", outcome)); }
        catch (Exception) { /* A failing meter listener must not interrupt recovery. */ }
    }

    private static void RecordObservations(Counter<long> counter, int count, string outcome)
    {
        if (count == 0) return;
        try { counter.Add(count, new KeyValuePair<string, object?>("korat.outcome", outcome)); }
        catch (Exception) { /* Recovery must continue even when the exporter fails. */ }
    }
}
