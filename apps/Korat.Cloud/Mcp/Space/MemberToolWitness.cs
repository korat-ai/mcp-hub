using System.Text.Json.Serialization;
using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;
using Korat.Mcp;

namespace Korat.Cloud.Mcp.Space;

internal sealed record MemberToolReadStamp(MemberToolScope Scope, Guid Revision, MemberToolWorkerStamp Worker);

// An observation is eligible only if both ends of its complete page read saw
// the same serving worker, established stream and grant change version.
// Keep only the observation's identity, never the definitions or page data.
internal sealed record MemberToolWitness(MemberToolScope Scope, Guid Revision, Guid SnapshotId,
    MemberToolWorkerStamp Stamp)
{
    // Bound when this complete observation is installed on the member activation.
    internal string? ConnectionId { get; init; }
    internal MemberTransferTarget? Receiver { get; init; }
    [JsonIgnore]
    internal string? SnapshotDigest { get; init; }

    public override string ToString() => nameof(MemberToolWitness);

    private static readonly TimeSpan StampBudget = TimeSpan.FromMilliseconds(250);

    internal MemberToolWitnessKey? InstalledKey() =>
        Receiver is { } receiver && !string.IsNullOrWhiteSpace(ConnectionId)
            ? new(Scope.Pin, Scope.Consumer.Value, receiver.Handle, receiver.ReceiverId, Scope.SessionId,
                ConnectionId, Scope.ObserverId, Revision, SnapshotId, Stamp.StreamId)
            : null;

    internal static MemberToolWitness? Create(MemberToolScope scope, MemberToolReading completed,
        MemberToolReadStamp? before, MemberToolReadStamp? after)
    {
        if (before is null || after is null || !ReferenceEquals(before.Scope, scope) ||
            !ReferenceEquals(after.Scope, scope) || before.Revision != completed.Revision ||
            after.Revision != completed.Revision || before.Worker != after.Worker ||
            before.Worker.ExecutionId == Guid.Empty || before.Worker.StreamId == Guid.Empty ||
            before.Worker.ActivationVersion == Guid.Empty || before.Worker.ChangeVersion == Guid.Empty ||
            completed.Status != MemberToolStatus.Current ||
            completed.Revision == Guid.Empty || completed.SnapshotId is not { } snapshot ||
            snapshot == Guid.Empty || !scope.Confirms(completed.Revision)) return null;
        return new(scope, completed.Revision, snapshot, before.Worker) { SnapshotDigest = completed.SnapshotDigest };
    }

    internal MemberToolWorkerStamp? Confirm(MemberToolScope scope, MemberToolReading current,
        MemberToolWitnessKey expected) =>
        ReferenceEquals(Scope, scope) && scope.Pin == expected.Pin && scope.Consumer.Value == expected.ConsumerId &&
        scope.SessionId == expected.SessionId && scope.ObserverId == expected.ObserverId &&
        current.Status == MemberToolStatus.Current && current.Revision == Revision && current.SnapshotId == SnapshotId &&
        current.SnapshotDigest == SnapshotDigest &&
        Revision == expected.Revision && SnapshotId == expected.SnapshotId && Stamp.StreamId == expected.StreamId &&
        scope.Confirms(Revision) ? Stamp : null;

    // Cancellation of a grain call is cooperative. Bound the wait itself as
    // well, so an unavailable witness cannot hold up ordinary discovery.
    internal static async Task<MemberToolWorkerStamp?> ReadStampAsync(
        Func<CancellationToken, Task<MemberToolWorkerStamp?>>? read, CancellationToken ct,
        MemberToolObservationCapacity.Admission? admission = null)
    {
        if (read is null || ct.IsCancellationRequested) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StampBudget);
        try
        {
            var actual = admission is null ? read(limit.Token) : admission.StartStamp(read, limit.Token);
            var stamp = await actual.WaitAsync(limit.Token);
            return limit.IsCancellationRequested ? null : stamp;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

internal sealed record MemberToolListing(IReadOnlyList<ToolInfo> Tools, MemberToolDefinitions? Definitions)
{
    internal MemberToolWitness? Witness { get; init; }
}
