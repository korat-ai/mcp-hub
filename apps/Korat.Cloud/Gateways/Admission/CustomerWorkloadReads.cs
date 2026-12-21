using System.Runtime.CompilerServices;

namespace Korat.Cloud.Gateways.Admission;

// The trusted source verifies its own connection and account independently.
// Neither credentials nor a caller-selected principal cross the read boundary.
internal sealed record WorkloadSourceIdentity(WorkloadRoute Route, Guid Binding, Guid UpstreamPrincipal,
    Guid ConnectionId, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(WorkloadSourceIdentity);
}

// A completed lookup with no current approval reports a missing identity.
// It is distinct from a lost reply, which cannot prove that the worker stopped.
internal sealed record WorkloadSourceReply(WorkloadSourceIdentity? Identity, Guid ResourceId,
    ReadOnlyMemory<byte> Payload, bool Stopped = false)
{
    public override string ToString() => nameof(WorkloadSourceReply);
}

internal interface IWorkloadReadSource
{
    WorkloadSourceIdentity Identity { get; }
    CancellationToken Revoked { get; }

    // Enforce ownership and the response limit at the source. A reply confirms
    // execution ended and identifies the connection and resource actually used.
    Task<WorkloadSourceReply> ReadAsync(Guid resourceId, int responseLimit, CancellationToken ct);
}

internal sealed partial class LocalWorkloadAdmission
{
    // A retired connector cannot be attached to a fresh handle. Weak keys
    // let the marker disappear when the connector is no longer reachable.
    private readonly ConditionalWeakTable<IWorkloadReadSource, object> _openedSources = new();

    internal sealed class ReadConnection(IWorkloadReadSource source, WorkloadSourceIdentity identity,
        CancellationToken revoked, WorkloadDeadline deadline)
    {
        public IWorkloadReadSource Source { get; } = source;
        public WorkloadSourceIdentity Identity { get; } = identity;
        public CancellationToken Revoked { get; } = revoked;
        public WorkloadDeadline Deadline { get; } = deadline;
        public bool Live => Deadline.Remaining() > TimeSpan.Zero && !Revoked.IsCancellationRequested;
    }

    public WorkloadDecision OpenCustomerReadSession(WorkloadRoute route, IWorkloadReadSource source,
        out WorkloadSession? session)
    {
        session = null;
        if (_authority is not null) return WorkloadDecision.Unavailable;
        var decision = CaptureConnection(route, source, out var connection);
        return decision == WorkloadDecision.Admitted ? OpenSessionCore(route, connection, out session) : decision;
    }

    public async Task<(WorkloadDecision Decision, WorkloadSession? Session)> OpenCustomerReadSessionAsync(
        WorkloadRoute route, IWorkloadReadSource source, CancellationToken ct = default)
    {
        var decision = CaptureConnection(route, source, out var connection);
        return decision == WorkloadDecision.Admitted
            ? await OpenVerifiedSessionAsync(route, connection, ct) : (decision, null);
    }

    private WorkloadDecision CaptureConnection(WorkloadRoute route, IWorkloadReadSource source,
        out ReadConnection? connection)
    {
        connection = null;
        if (_sessionLimits is null) return WorkloadDecision.Unavailable;
        if (route?.Caller?.Customer is null || source is null) return WorkloadDecision.Denied;

        // Snapshot once outside the gate. A later getter must never replace
        // the trusted identity, extend the deadline or swap the token.
        var started = _time.GetTimestamp();
        var utc = _time.GetUtcNow();
        WorkloadSourceIdentity identity;
        CancellationToken revoked;
        try
        {
            identity = source.Identity;
            revoked = source.Revoked;
        }
        catch (Exception)
        {
            return WorkloadDecision.Denied;
        }
        if (identity is null || identity.Route != route || identity.ConnectionId == Guid.Empty
            || !revoked.CanBeCanceled || revoked.IsCancellationRequested || identity.ExpiresAt <= utc)
            return WorkloadDecision.Denied;

        var deadline = new WorkloadDeadline(_time, started, utc, identity.ExpiresAt - utc);
        connection = new(source, identity, revoked, deadline);
        return WorkloadDecision.Admitted;
    }

    internal const int ResourceIdBytes = 16;

    internal WorkloadDecision AdmitCustomerRead(WorkloadSession session, WorkloadRoute route,
        int responseLimit, out Lease? lease, out ReadConnection? connection)
    {
        var work = new SessionWork(session, WorkloadSessionOperation.Call, customerRead: true);
        var decision = AdmitCore(route, ResourceIdBytes, responseLimit, work, out lease);
        connection = lease is null ? null : work.Connection;
        return decision;
    }
}
