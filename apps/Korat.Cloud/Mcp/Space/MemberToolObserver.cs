using System.Text.Json.Serialization;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;

namespace Korat.Cloud.Mcp.Space;

// Internal to the serving process. The observer ID is minted for one live
// backend connection. It must never be restored from the saved evidence.
internal sealed record MemberToolScope(MemberServicePin Pin, ConsumerId Consumer, string SessionId, Guid ObserverId)
{
    public override string ToString() => nameof(MemberToolScope);

    // A database value cannot vouch for an invalidation that never reached
    // storage. Only this live instance can confirm its last successful read.
    private readonly object _gate = new();
    private Guid _starting, _pending, _confirmed;

    private MemberToolScope(MemberToolScope other)
    {
        Pin = other.Pin;
        Consumer = other.Consumer;
        SessionId = other.SessionId;
        ObserverId = other.ObserverId;
        _gate = new();
    }

    internal (Guid Ticket, bool WasCurrent) Start()
    {
        lock (_gate)
        {
            var wasCurrent = _confirmed != Guid.Empty;
            _confirmed = _pending = Guid.Empty;
            return (_starting = Guid.NewGuid(), wasCurrent);
        }
    }

    internal void Started(Guid ticket, Guid revision)
    {
        lock (_gate)
            if (ticket == _starting) _pending = revision;
    }

    internal void Finish(Guid revision, bool success, Guid replacement = default)
    {
        lock (_gate)
        {
            if (_pending != revision || revision == Guid.Empty) return;
            _pending = replacement;
            _confirmed = success ? revision : Guid.Empty;
        }
    }

    internal void Forget(Guid? revision = null)
    {
        lock (_gate)
            if (!revision.HasValue || revision == _pending || revision == _confirmed)
                _starting = _pending = _confirmed = Guid.Empty;
    }

    internal bool Confirms(Guid revision)
    {
        lock (_gate) return revision != Guid.Empty && _confirmed == revision;
    }
}

internal enum MemberToolStatus { Unavailable, Unsupported, Pending, Current }
internal enum MemberToolOperation { Begin, Restart, Complete, CompleteDiscovery, Fail, Invalidate, Change, Read }

internal sealed record MemberToolReading(MemberToolStatus Status, Guid Revision = default,
    Guid? SnapshotId = null, MemberToolSnapshot? Snapshot = null)
{
    internal MemberToolObservationCapacity.Admission? Admission { get; init; }
    [JsonIgnore]
    internal string? SnapshotDigest { get; init; }
    internal static readonly MemberToolReading Unavailable = new(MemberToolStatus.Unavailable);
    internal static readonly MemberToolReading Unsupported = new(MemberToolStatus.Unsupported);
    public override string ToString() => Status.ToString();
}

// This optional recorder cannot grant permission or change discovery results.
// Start reserves the grant, then installs a pending read in a second transaction.
// Never hold a scope open while waiting for upstream pages.
internal sealed class MemberToolObserver(IServiceScopeFactory scopes)
{
    internal Task<MemberToolReading> BeginAsync(MemberToolScope scope, CancellationToken ct) =>
        StartAsync(scope, null, ct);

    internal Task<MemberToolReading> RefreshAsync(MemberToolScope scope, Guid invalidation, CancellationToken ct) =>
        StartAsync(scope, invalidation, ct);

    private async Task<MemberToolReading> StartAsync(MemberToolScope scope, Guid? invalidation, CancellationToken ct)
    {
        var (ticket, current) = scope.Start();
        var continuous = invalidation.HasValue ? invalidation != Guid.Empty : current;
        var result = await ExecuteAsync(scope, continuous ? MemberToolOperation.Begin : MemberToolOperation.Restart,
            invalidation.GetValueOrDefault(), null, ct);
        if (result.Status == MemberToolStatus.Pending) scope.Started(ticket, result.Revision);
        return result;
    }

    internal async Task<MemberToolReading> CompleteAsync(MemberToolScope scope, Guid revision,
        MemberToolDefinitions definitions, CancellationToken ct, bool allowStreamRetry = false)
    {
        var operation = allowStreamRetry ? MemberToolOperation.CompleteDiscovery : MemberToolOperation.Complete;
        var result = await ExecuteAsync(scope, operation, revision, definitions, ct);
        scope.Finish(revision, result.Status == MemberToolStatus.Current,
            result.Status == MemberToolStatus.Pending ? result.Revision : Guid.Empty);
        return result.SnapshotDigest is not null && (ct.IsCancellationRequested || !scope.Confirms(revision))
            ? result with { SnapshotDigest = null } : result;
    }

    internal Task<MemberToolReading> FailAsync(MemberToolScope scope, Guid revision, CancellationToken ct)
    {
        scope.Finish(revision, false);
        return ExecuteAsync(scope, MemberToolOperation.Fail, revision, null, ct);
    }

    internal Task FinishObservationAsync(MemberToolScope scope, MemberToolReading attempt) =>
        attempt.Admission is { } permit && attempt.Revision == permit.Attempt && permit.Matches(scope)
            ? permit.FinishAsync() : Task.CompletedTask;

    internal Task<MemberToolReading> InvalidateAsync(MemberToolScope scope, Guid revision, CancellationToken ct)
    {
        scope.Forget(revision);
        return ExecuteAsync(scope, MemberToolOperation.Invalidate, revision, null, ct);
    }

    // A newly received list_changed concerns this grant even if another
    // session now owns the latest read. A delayed close is still attempt-local.
    internal Task<MemberToolReading> ChangedAsync(MemberToolScope scope, Guid previous) =>
        ExecuteAsync(scope, MemberToolOperation.Change, previous, null, CancellationToken.None);

    internal async Task<MemberToolReading> ReadAsync(MemberToolScope scope, CancellationToken ct)
    {
        var result = await ExecuteAsync(scope, MemberToolOperation.Read, default, null, ct);
        return result.Status == MemberToolStatus.Current && !scope.Confirms(result.Revision)
            ? MemberToolReading.Unavailable : result;
    }

    private async Task<MemberToolReading> ExecuteAsync(MemberToolScope scope, MemberToolOperation operation,
        Guid revision, MemberToolDefinitions? definitions, CancellationToken ct)
    {
        if (scope.ObserverId == Guid.Empty || scope.Pin.ActivationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(scope.SessionId)) return MemberToolReading.Unavailable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        MemberToolReading? reading = null;
        try
        {
            await using var request = scopes.CreateAsyncScope();
            var publications = request.ServiceProvider.GetRequiredService<OrganizationPublications>();
            return reading = await publications.ObserveMemberToolsAsync(scope, operation, revision, definitions, limit.Token);
        }
        catch (Exception)
        {
            if (reading?.Admission is { } unreturned) await unreturned.FinishAsync();
            // A serialization conflict, incomplete installation or unrepresentable
            // definition supplies no evidence. Don't retry an older observation
            // over a newer one, or put the payload in a diagnostic.
            return MemberToolReading.Unavailable;
        }
    }
}
