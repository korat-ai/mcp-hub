using Korat.Cloud.Web.Spaces;
using Korat.Domain;

namespace Korat.Cloud.Mcp.Space;

// Internal to the serving process. The observer ID is minted for one live
// backend connection. It must never be restored from the saved evidence.
internal sealed record MemberToolScope(MemberServicePin Pin, ConsumerId Consumer, string SessionId, Guid ObserverId)
{
    public override string ToString() => nameof(MemberToolScope);
}

internal enum MemberToolStatus { Unavailable, Unsupported, Pending, Current }
internal enum MemberToolOperation { Begin, Restart, Complete, Fail, Invalidate, Read }

internal sealed record MemberToolReading(MemberToolStatus Status, Guid Revision = default,
    Guid? SnapshotId = null, MemberToolSnapshot? Snapshot = null)
{
    internal static readonly MemberToolReading Unavailable = new(MemberToolStatus.Unavailable);
    internal static readonly MemberToolReading Unsupported = new(MemberToolStatus.Unsupported);
    public override string ToString() => Status.ToString();
}

// This optional recorder cannot grant permission or change discovery results.
// Each call uses a separate database transaction. Never hold a scope open while
// waiting for upstream pages.
internal sealed class MemberToolObserver(IServiceScopeFactory scopes)
{
    internal Task<MemberToolReading> BeginAsync(MemberToolScope scope, CancellationToken ct) =>
        ExecuteAsync(scope, MemberToolOperation.Begin, default, null, ct);

    internal Task<MemberToolReading> RefreshAsync(MemberToolScope scope, Guid invalidation, CancellationToken ct) =>
        ExecuteAsync(scope, invalidation == Guid.Empty ? MemberToolOperation.Restart : MemberToolOperation.Begin,
            invalidation, null, ct);

    internal Task<MemberToolReading> CompleteAsync(MemberToolScope scope, Guid revision,
        MemberToolDefinitions definitions, CancellationToken ct) =>
        ExecuteAsync(scope, MemberToolOperation.Complete, revision, definitions, ct);

    internal Task<MemberToolReading> FailAsync(MemberToolScope scope, Guid revision, CancellationToken ct) =>
        ExecuteAsync(scope, MemberToolOperation.Fail, revision, null, ct);

    internal Task<MemberToolReading> InvalidateAsync(MemberToolScope scope, Guid revision, CancellationToken ct) =>
        ExecuteAsync(scope, MemberToolOperation.Invalidate, revision, null, ct);

    internal Task<MemberToolReading> ReadAsync(MemberToolScope scope, CancellationToken ct) =>
        ExecuteAsync(scope, MemberToolOperation.Read, default, null, ct);

    private async Task<MemberToolReading> ExecuteAsync(MemberToolScope scope, MemberToolOperation operation,
        Guid revision, MemberToolDefinitions? definitions, CancellationToken ct)
    {
        if (scope.ObserverId == Guid.Empty || scope.Pin.ActivationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(scope.SessionId)) return MemberToolReading.Unavailable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using var request = scopes.CreateAsyncScope();
            var publications = request.ServiceProvider.GetRequiredService<OrganizationPublications>();
            return await publications.ObserveMemberToolsAsync(scope, operation, revision, definitions, limit.Token);
        }
        catch (Exception)
        {
            // A serialization conflict, incomplete installation or unrepresentable
            // definition supplies no evidence. Don't retry an older observation
            // over a newer one, or put the payload in a diagnostic.
            return MemberToolReading.Unavailable;
        }
    }
}
