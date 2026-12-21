using Korat.Domain.Organizations;

namespace Korat.Persistence.DirectoryImport;

/// <summary>Retain the operation ID and frozen content together across replicas and restarts.</summary>
public sealed record ApprovedDirectoryExport(Guid OperationId, ScimExportManifest Manifest,
    IReadOnlyList<ReadOnlyMemory<byte>> UserPages, IReadOnlyList<ReadOnlyMemory<byte>> GroupPages);

/// <summary>The source must authenticate, authorize and approve every read independently of the agreement.</summary>
public interface IApprovedDirectoryExportSource
{
    Task<ApprovedDirectoryExport?> ReadAsync(DirectorySource source, CancellationToken ct);
}

public enum DirectoryAutomationOutcome
{
    Unavailable, NotIncluded, NotYetActive, Expired, Revoked, Busy, NoChanges, Completed,
    InvalidExport, SourceUnavailable, WriteUnconfirmed
}

public sealed record DirectoryAutomationResult(DirectoryAutomationOutcome Outcome, long? PolicyRevision = null);

/// <summary>One opt-in schedule for a configured importer. Manual imports and suspensions use it directly.</summary>
public sealed class DirectoryAutomationJob
{
    private readonly ScimDirectoryImporter _importer;
    private readonly DirectoryAutomationTarget _target;
    private readonly IDirectoryAutomationPolicy _policy;
    private readonly IApprovedDirectoryExportSource _source;
    private readonly TimeProvider _clock;
    private int _busy;
    private DirectoryAttempt? _lastAttempt;

    internal DirectoryAutomationTarget Target => _target;
    internal DirectoryAttempt? LastAttempt => Volatile.Read(ref _lastAttempt);

    public DirectoryAutomationJob(ScimDirectoryImporter importer, Guid installation,
        IDirectoryAutomationPolicy policy, IApprovedDirectoryExportSource source, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(importer);
        if (installation == Guid.Empty) throw new ArgumentException("Missing installation.", nameof(installation));
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(clock);
        _importer = importer;
        _target = new(importer.Source, installation);
        _policy = policy;
        _source = source;
        _clock = clock;
    }

    /// <summary>
    /// Start immediately, then wait for ticks. Stop on cancellation or an uncertain write.
    /// The host owns shutdown and reconciliation before restarting a stopped schedule.
    /// </summary>
    public async Task RunAsync(TimeSpan interval, Action<DirectoryAutomationResult> observe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observe);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("The automation job is already running.");
        try
        {
            using var timer = new PeriodicTimer(interval, _clock);
            do
            {
                var result = await AttemptAsync(ct);
                observe(result);
                if (result.Outcome == DirectoryAutomationOutcome.WriteUnconfirmed) return;
            } while (await timer.WaitForNextTickAsync(ct));
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    public async Task<DirectoryAutomationResult> RunOnceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0) return new(DirectoryAutomationOutcome.Busy);
        try
        {
            return await AttemptAsync(ct);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<DirectoryAutomationResult> AttemptAsync(CancellationToken ct)
    {
        var result = await ExecuteAsync(ct);
        // Publish one immutable observation before notifying the host. A busy caller or
        // cancellation without a result must not overwrite the last completed attempt.
        DateTimeOffset finishedAt;
        try
        {
            finishedAt = _clock.GetUtcNow();
        }
        catch (Exception)
        {
            // A failed timestamp must not mask a committed or uncertain write, or leave
            // an older success visible in place of the outcome we cannot timestamp.
            Volatile.Write(ref _lastAttempt, null);
            return result;
        }
        Volatile.Write(ref _lastAttempt, new DirectoryAttempt(finishedAt, result.Outcome));
        return result;
    }

    private async Task<DirectoryAutomationResult> ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Denied(ct) is { } beforeRead) return new(beforeRead);
        ApprovedDirectoryExport? export;
        try
        {
            ct.ThrowIfCancellationRequested();
            export = await _source.ReadAsync(_target.Source, ct);
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return new(DirectoryAutomationOutcome.SourceUnavailable);
        }

        ct.ThrowIfCancellationRequested();
        if (Denied(ct) is { } afterRead) return new(afterRead);
        if (export is null) return new(DirectoryAutomationOutcome.NoChanges);
        if (export.OperationId == Guid.Empty || export.Manifest?.Source != _target.Source)
            return new(DirectoryAutomationOutcome.InvalidExport);

        var guard = new DirectoryWriteGuard(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (Denied(ct) is { } outcome) throw new Paused(outcome);
        });

        try
        {
            var revision = await _importer.ApplyScheduledAsync(export, guard, ct);
            return new(DirectoryAutomationOutcome.Completed, revision);
        }
        catch (Paused paused)
        {
            ct.ThrowIfCancellationRequested();
            return new(paused.Outcome);
        }
        catch (Exception ex)
        {
            // Keep raw provider errors and export contents out of operator-facing results.
            ct.ThrowIfCancellationRequested();
            return new(!guard.Submitted && ex is (InvalidDataException or ArgumentException)
                ? DirectoryAutomationOutcome.InvalidExport : DirectoryAutomationOutcome.WriteUnconfirmed);
        }
    }

    private DirectoryAutomationOutcome? Denied(CancellationToken ct)
    {
        var outcome = EvaluateAgreement();
        // Cancellation can race with an exception or a normal result from the provider.
        ct.ThrowIfCancellationRequested();
        return outcome;
    }

    private DirectoryAutomationOutcome? EvaluateAgreement()
    {
        try
        {
            var decision = _policy.Evaluate(_target);
            if (decision is null || decision.Target != _target)
                return DirectoryAutomationOutcome.Unavailable;
            var now = _clock.GetUtcNow();
            return decision.State switch
            {
                DirectoryAutomationState.Enabled when decision.ValidUntil <= decision.ValidFrom => DirectoryAutomationOutcome.Unavailable,
                DirectoryAutomationState.Enabled when now < decision.ValidFrom => DirectoryAutomationOutcome.NotYetActive,
                DirectoryAutomationState.Enabled when now >= decision.ValidUntil => DirectoryAutomationOutcome.Expired,
                DirectoryAutomationState.Enabled => null,
                DirectoryAutomationState.NotIncluded => DirectoryAutomationOutcome.NotIncluded,
                DirectoryAutomationState.NotYetActive => DirectoryAutomationOutcome.NotYetActive,
                DirectoryAutomationState.Expired => DirectoryAutomationOutcome.Expired,
                DirectoryAutomationState.Revoked => DirectoryAutomationOutcome.Revoked,
                _ => DirectoryAutomationOutcome.Unavailable
            };
        }
        catch (Exception)
        {
            return DirectoryAutomationOutcome.Unavailable;
        }
    }

    private sealed class Paused(DirectoryAutomationOutcome outcome) : Exception
    {
        public DirectoryAutomationOutcome Outcome { get; } = outcome;
    }
}
