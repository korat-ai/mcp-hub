namespace Korat.Domain.Persistence;

// Captured once. A replacement session, current account or current publication
// cannot stand in for the binding that began this execution.
public sealed record MemberHttpExecutionBinding(
    string SessionId, Guid ExecutionId, string ConnectionId, string Handle,
    Guid OrganizationId, Guid AccountId, string ConsumerId, Guid ActivationId,
    Guid ActivationVersion, string GrantId, string SpaceId, string ServerId,
    string Transport, Guid ExecutionBinding, string DefinitionDigest)
{
    public override string ToString() => nameof(MemberHttpExecutionBinding);
}

// A null reservation denies work. A reservation with no binding preserves
// the ordinary owner or legacy path. Neither grants dispatch permission.
public sealed record HttpExecutionReservation(MemberHttpExecutionBinding? Binding)
{
    public UntrackedHttpChangeSource? LegacyChanges { get; init; }
}

// An untracked employee opening may invalidate a sibling's observation.
// It has no execution ID and cannot establish or acknowledge a worker.
public sealed record UntrackedHttpChangeSource(string SessionId, string ConnectionId, string ServerId,
    Guid ActivationId, Guid ActivationVersion, string GrantId)
{
    public override string ToString() => nameof(UntrackedHttpChangeSource);
}

public interface IMemberHttpExecutionStore
{
    Task<HttpExecutionReservation?> ReserveHttpExecutionAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget? target, Guid executionId, CancellationToken ct = default);
    Task<bool> ConfirmHttpExecutionAsync(MemberHttpExecutionBinding binding, CancellationToken ct = default);
}
