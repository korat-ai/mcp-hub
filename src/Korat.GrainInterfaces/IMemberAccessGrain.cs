namespace Korat.GrainInterfaces;

// Both keys come from the route. The authenticated web host supplies request
// metadata separately from the browser's version and idempotency key.
[GenerateSerializer]
public sealed record MemberAccessChange(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] string? Version,
    [property: Id(2)] bool Pause,
    [property: Id(3)] string TraceId,
    [property: Id(4)] string SourceIp)
{
    public override string ToString() => nameof(MemberAccessChange);
}

// Key: organization id + the member's account id in N format.
public interface IMemberAccessGrain : IGrainWithGuidCompoundKey
{
    Task<SpaceSharingStatus> SetPauseAsync(SpaceSharingCaller caller, MemberAccessChange change,
        CancellationToken cancellationToken);
}
