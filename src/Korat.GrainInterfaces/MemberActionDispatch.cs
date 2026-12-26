using System.Text.Json.Serialization;

namespace Korat.GrainInterfaces;

// Server-only contract for the restricted worker method. An older receiver
// cannot ignore a new field and silently use its service-wide dispatch path.
// The frame travels separately. This record is evidence, never permission.
[GenerateSerializer]
public sealed record MemberActionDispatch(
    [property: Id(0), JsonIgnore] MemberToolDispatchStamp Evidence,
    [property: Id(1), JsonIgnore] Guid AttemptId,
    [property: Id(2), JsonIgnore] long RequestId,
    [property: Id(3), JsonIgnore] DateTimeOffset ExpiresAt,
    [property: Id(4), JsonIgnore] string FrameDigest,
    [property: Id(5), JsonIgnore] string AdmissionDigest,
    [property: Id(6), JsonIgnore] Guid PolicyRevision,
    [property: Id(7), JsonIgnore] Guid Generation,
    [property: Id(8), JsonIgnore] Guid ReceiverId,
    [property: Id(9), JsonIgnore] Guid ObserverId,
    [property: Id(10), JsonIgnore] Guid ObservationRevision,
    [property: Id(11), JsonIgnore] Guid SnapshotId,
    [property: Id(12), JsonIgnore] string SnapshotDigest)
{
    public override string ToString() => nameof(MemberActionDispatch);
}
