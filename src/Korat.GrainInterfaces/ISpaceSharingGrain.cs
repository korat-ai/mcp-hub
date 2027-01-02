namespace Korat.GrainInterfaces;

// The web host constructs this proof after sign-in. It is not authority to
// write. The store validates the session, login and current owner on each turn.
[GenerateSerializer]
public sealed record SpaceSharingCaller(
    [property: Id(0)] Guid AccountId,
    [property: Id(1)] string Issuer,
    [property: Id(2)] string Subject,
    [property: Id(3)] Guid LoginId,
    [property: Id(4)] Guid SessionId,
    [property: Id(5)] DateTimeOffset ProofExpiresAt)
{
    public override string ToString() => nameof(SpaceSharingCaller);
}

public enum SpaceSharingStatus { Unavailable, Applied, Replayed, Invalid, Unauthenticated, Conflict, Busy }

[GenerateSerializer]
public sealed record SpaceSharingResult(
    [property: Id(0)] SpaceSharingStatus Status,
    [property: Id(1)] Guid BindingId = default,
    [property: Id(2)] Guid? InvitationId = null,
    [property: Id(3)] string? SpaceId = null);

// The Space already exists when the first command creates an organization.
// Both attachment and detachment must use the exact same Space key.
public interface ISpaceSharingGrain : IGrainWithStringKey
{
    Task<SpaceSharingResult> EnableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid? organizationId, string? organizationName, CancellationToken cancellationToken);

    Task<SpaceSharingResult> DisableAsync(SpaceSharingCaller caller, Guid operationId,
        Guid organizationId, Guid bindingId, CancellationToken cancellationToken);

    Task<SpaceSharingResult> InviteAsync(SpaceSharingCaller caller, Guid operationId,
        Guid organizationId, Guid bindingId, Guid recipientId, CancellationToken cancellationToken);
}

public interface ISharingInvitationGrain : IGrainWithGuidKey
{
    Task<SpaceSharingResult> AnswerAsync(SpaceSharingCaller caller, Guid operationId, bool accept,
        CancellationToken cancellationToken);

    Task<SpaceSharingResult> RevokeAsync(SpaceSharingCaller caller, Guid operationId,
        CancellationToken cancellationToken);
}
