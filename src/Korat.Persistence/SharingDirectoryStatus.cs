using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence;

public sealed record SharingDirectorySnapshot(DateTimeOffset ObservedAt, DateTimeOffset ValidUntil, string State);
public sealed record SharingDirectoryAttempt(DateTimeOffset FinishedAt, string Outcome);

/// <summary>
/// Only for a verified local administrator. The durable snapshot and the most recent process-local
/// attempt are independent observations. Neither an attempt nor a replay extends directory access.
/// </summary>
public sealed record SharingDirectoryStatus(DateTimeOffset CheckedAt,
    SharingDirectorySnapshot? Snapshot, SharingDirectoryAttempt? LastAttempt)
{
    internal static SharingDirectoryStatus? Read(OrganizationDirectory directory, DateTimeOffset now,
        DirectoryAutomationMonitor? monitor)
    {
        SharingDirectorySnapshot? snapshot = null;
        if (directory.State.LastSnapshot is { } observed && directory.SnapshotValidUntil is { } until)
        {
            var state = observed > now ? "unconfirmed" : directory.HasCurrentSnapshot(now) ? "current" : "stale";
            snapshot = new(observed.ToUniversalTime(), until, state);
        }

        var run = monitor?.LastAttempt(directory.Configuration.Source);
        var attempt = run is null ? null : new SharingDirectoryAttempt(run.FinishedAt, Code(run.Outcome));
        return snapshot is null && attempt is null ? null : new(now, snapshot, attempt);
    }

    private static string Code(DirectoryAutomationOutcome outcome) => outcome switch
    {
        DirectoryAutomationOutcome.NotIncluded => "notIncluded",
        DirectoryAutomationOutcome.NotYetActive => "notYetActive",
        DirectoryAutomationOutcome.Expired => "expired",
        DirectoryAutomationOutcome.Revoked => "revoked",
        DirectoryAutomationOutcome.NoChanges => "noChanges",
        DirectoryAutomationOutcome.Completed => "completed",
        DirectoryAutomationOutcome.InvalidExport => "invalidExport",
        DirectoryAutomationOutcome.SourceUnavailable => "sourceUnavailable",
        DirectoryAutomationOutcome.WriteUnconfirmed => "writeUnconfirmed",
        _ => "unavailable"
    };
}
