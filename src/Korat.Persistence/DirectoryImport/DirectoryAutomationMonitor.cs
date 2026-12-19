using Korat.Domain.Organizations;

namespace Korat.Persistence.DirectoryImport;

internal sealed record DirectoryAttempt(DateTimeOffset FinishedAt, DirectoryAutomationOutcome Outcome);

/// <summary>
/// A host may register one singleton over its actual, long-lived jobs. Reads are passive, in-memory
/// and local to this process. No history, subscriptions, external identifiers or exports are returned.
/// </summary>
public sealed class DirectoryAutomationMonitor
{
    private readonly Dictionary<DirectorySource, DirectoryAutomationJob> _jobs = new();

    public DirectoryAutomationMonitor(Guid installation, IEnumerable<DirectoryAutomationJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (installation == Guid.Empty) throw new ArgumentException("Missing installation.", nameof(installation));

        foreach (var job in jobs)
        {
            if (job is null || job.Target.Installation != installation || !_jobs.TryAdd(job.Target.Source, job))
                throw new ArgumentException("Expected one local job per directory source.", nameof(jobs));
        }
    }

    internal DirectoryAttempt? LastAttempt(DirectorySource source) => _jobs.GetValueOrDefault(source)?.LastAttempt;
}
