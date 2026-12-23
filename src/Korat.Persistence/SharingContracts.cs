using System.Text.Json.Serialization;
using Korat.Domain.Organizations;

namespace Korat.Persistence;

// Construct only after the web sign-in proof has been validated. Neither the subject,
// the link nor the session is taken from a route or a request body.
public sealed record SharingActor(LinkedIdentity Identity, Guid LoginId, Guid SessionId, DateTimeOffset ProofExpiresAt)
{
    public override string ToString() => nameof(SharingActor);
}

public abstract record SharingOperation(Guid OperationId);
public sealed record EnableSharing(Guid OperationId, string SpaceId, Guid? OrganizationId, string? OrganizationName)
    : SharingOperation(OperationId);
public sealed record DisableSharing(Guid OperationId, string SpaceId, Guid OrganizationId, Guid BindingId)
    : SharingOperation(OperationId);
public sealed record InviteAccount(Guid OperationId, string SpaceId, Guid OrganizationId, Guid BindingId, Guid RecipientId)
    : SharingOperation(OperationId);
public sealed record AnswerInvitation(Guid OperationId, Guid InvitationId, bool Accept) : SharingOperation(OperationId);
public sealed record RevokeInvitation(Guid OperationId, Guid InvitationId) : SharingOperation(OperationId);

public enum SharingFailure { Invalid, Unauthenticated, Unavailable, Conflict, Busy }
public sealed class SharingRejected(SharingFailure reason) : Exception("Sharing operation unavailable.")
{
    public SharingFailure Reason => reason;
}
public sealed record SharingReceipt(string Action, string SpaceId, Guid BindingId, Guid? InvitationId, bool Replayed);

public sealed record SharingOrganization(Guid Id, string Name)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharingDirectoryStatus? Directory { get; init; }
}
public sealed record SharingSpace(string SpaceId, string Name, Guid? OrganizationId, Guid? BindingId, bool NeedsReset);
// Owner-only observation of this accepted invitation. Never authorizes a service or client.
public sealed record SharingAssignmentCheck(string State, DateTimeOffset CheckedAt);
public sealed record SharingInvite(Guid Id, string SpaceId, string SpaceName, Guid OrganizationId, string OrganizationName,
    Guid RecipientId, string Status, DateTimeOffset ExpiresAt)
{
    public string? RecipientName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharingAssignmentCheck? AssignmentCheck { get; init; }
}
public sealed record SharingOverview(Guid AccountId, IReadOnlyList<SharingOrganization> Organizations,
    IReadOnlyList<SharingSpace> OwnedSpaces, IReadOnlyList<SharingInvite> Sent, IReadOnlyList<SharingInvite> Received);

// This is a path to a Space, never a capability or service grant. Consumers must
// re-read and match BOTH opaque IDs at each authorization and delivery boundary.
public sealed record SpaceAssignment(Guid BindingId, Guid AssignmentId, OrganizationSession Member);
