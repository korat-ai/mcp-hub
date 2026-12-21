namespace Korat.Cloud.Gateways.Admission;

internal sealed record WorkloadResponse(WorkloadPartition Recipient, ReadOnlyMemory<byte> Payload, bool Stopped = false);

internal sealed record WorkloadResult(WorkloadDecision Decision, ReadOnlyMemory<byte> Response = default);

internal readonly record struct WorkloadBudgetVersions(long Internal, long CustomerFacing);

// Keep the same origin across RPCs and local lock waits. A delayed timer
// cannot extend the deadline, and a clock moving backwards fails closed.
internal readonly record struct WorkloadDeadline(TimeProvider Clock, long Started, DateTimeOffset Utc, TimeSpan Lifetime)
{
    public TimeSpan Remaining()
    {
        var elapsed = Clock.GetElapsedTime(Started);
        var wall = Clock.GetUtcNow() - Utc;
        var age = elapsed > wall ? elapsed : wall;
        return elapsed < TimeSpan.Zero || wall < TimeSpan.Zero || age >= Lifetime
            ? TimeSpan.Zero : Lifetime - age;
    }
}

// One worker ID per process incarnation. Only an already authorized route may
// enter this adapter. A normal callback return confirms that execution ended,
// including an acknowledged stop. A thrown exception leaves execution uncertain.
internal sealed class CoordinatedWorkloadAdmission(LocalWorkloadAdmission local, IGrainFactory grains,
    Guid worker, WorkloadBudgetVersions versions, TimeProvider time)
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private enum Phase { Reserving, Reserved, StartIssued, Executing, Returned, Finishing }

    public Task<WorkloadResult> RunAsync(WorkloadRoute route, int requestBytes, int responseLimit,
        Func<WorkloadPartition, CancellationToken, Task<WorkloadResponse>> dispatch, CancellationToken ct = default) =>
        RunCoreAsync(route, requestBytes, responseLimit, dispatch, null, ct);

    private sealed record SessionRequest(WorkloadSession Handle, WorkloadSessionOperation Operation,
        Func<WorkloadSessionTarget, CancellationToken, Task<WorkloadSessionResponse>>? Dispatch, Guid? ResourceId = null);

    // The connection supplies its original handle. The trusted adapter resolves
    // the current caller and route independently, even for local reads.
    public Task<WorkloadResult> RunSessionAsync(WorkloadSession session, WorkloadRoute route,
        WorkloadSessionOperation operation, int requestBytes, int responseLimit,
        Func<WorkloadSessionTarget, CancellationToken, Task<WorkloadSessionResponse>> dispatch,
        CancellationToken ct = default) =>
        RunCoreAsync(route, requestBytes, responseLimit, null, new(session, operation, dispatch), ct);

    public Task<WorkloadResult> ReadCustomerAsync(WorkloadSession session, WorkloadRoute route, Guid resourceId,
        int responseLimit, CancellationToken ct = default) =>
        RunCoreAsync(route, LocalWorkloadAdmission.ResourceIdBytes, responseLimit, null,
            new(session, WorkloadSessionOperation.Call, null, resourceId), ct);

    private async Task<WorkloadResult> RunCoreAsync(WorkloadRoute route, int requestBytes, int responseLimit,
        Func<WorkloadPartition, CancellationToken, Task<WorkloadResponse>>? dispatch, SessionRequest? session,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || worker == Guid.Empty || (session is null
                ? dispatch is null : session.Handle is null || session.ResourceId == Guid.Empty
                    || session.ResourceId is null && session.Dispatch is null))
            return new(WorkloadDecision.Denied);

        var setup = new WorkloadDeadline(time, time.GetTimestamp(), time.GetUtcNow(), AdmissionTimeout);
        LocalWorkloadAdmission.ReadConnection? connection = null;
        LocalWorkloadAdmission.Lease? lease;
        var decision = session switch
        {
            null => local.AdmitCoordinated(route, requestBytes, responseLimit, out lease),
            { ResourceId: not null } => local.AdmitCustomerRead(session.Handle, route, responseLimit, out lease, out connection),
            _ => local.AdmitSession(session.Handle, route, session.Operation, requestBytes, responseLimit, out lease),
        };
        if (lease is null) return new(decision);
        using var stop = connection is null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Revoked);
        IWorkloadCapacityGrain? coordinator = null;
        var permit = Guid.Empty;
        var phase = Phase.Reserving;
        WorkloadResult result;
        try
        {
            result = await RunLeaseAsync();
        }
        catch (Exception)
        {
            // Nothing from a failed worker is safe to replay or expose.
            result = new(phase is Phase.Executing or Phase.Returned or Phase.Finishing
                ? WorkloadDecision.Indeterminate
                : stop.IsCancellationRequested ? WorkloadDecision.Denied : WorkloadDecision.Unavailable);
        }
        finally
        {
            local.Cancel(lease);
        }

        // A pending reservation expires on its own. After a start request
        // the slot can persist indefinitely, even if no callback ran. Surface
        // a missing finish to the supervisor. Never release uncertain work.
        if (phase is Phase.Reserved or Phase.StartIssued or Phase.Returned)
        {
            var confirmed = await FinishAsync(coordinator!, permit);
            if (!confirmed && phase != Phase.Reserved) return new(WorkloadDecision.Indeterminate);
        }
        return result;

        async Task<WorkloadResult> RunLeaseAsync()
        {
            var partition = lease.Partition;
            var registration = partition.Registration;
            var pool = new CapacityPool(registration.Organization.Value, registration.Traffic);
            var budgetVersion = pool.Traffic switch
            {
                WorkloadTraffic.Internal => versions.Internal,
                WorkloadTraffic.CustomerFacing => versions.CustomerFacing,
                _ => 0
            };
            if (budgetVersion <= 0) return new(WorkloadDecision.Unavailable);
            if (!local.TryBind(lease, stop)) return new(WorkloadDecision.Denied);
            var request = new CapacityRequest(worker, Guid.NewGuid(), registration.Workload,
                partition.Grant.Route.Caller.Customer, (long)requestBytes + responseLimit,
                (setup.Utc + AdmissionTimeout).ToUnixTimeMilliseconds(), budgetVersion);

            var allowance = setup.Remaining();
            if (allowance <= TimeSpan.Zero) return new(WorkloadDecision.Unavailable);
            using var timeout = new CancellationTokenSource(allowance, time);
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timeout.Token);
            var approval = await local.CheckAuthorityAsync(partition, admission.Token);
            if (approval != WorkloadDecision.Admitted) return new(approval);
            var charge = local.ChargeVerified(lease, setup, admission.Token);
            if (charge != WorkloadDecision.Admitted) return new(charge);
            if (setup.Remaining() <= TimeSpan.Zero || admission.IsCancellationRequested)
                return new(WorkloadDecision.Denied);
            coordinator = pool.Coordinator(grains);
            var reply = await coordinator.ReserveAsync(request, admission.Token).WaitAsync(admission.Token);
            if (reply.Decision != WorkloadDecision.Admitted) return new(reply.Decision);
            permit = reply.Permit;
            if (permit == Guid.Empty) return new(WorkloadDecision.Unavailable);
            phase = Phase.Reserved;
            var lifetime = DateTimeOffset.FromUnixTimeMilliseconds(reply.ExpiresUnixMs) - setup.Utc;
            var execution = setup with { Lifetime = lifetime };
            var handoff = lifetime < AdmissionTimeout ? execution : setup;

            if (!local.TryApplyPermit(lease, execution.Remaining()) || handoff.Remaining() <= TimeSpan.Zero
                || admission.IsCancellationRequested || stop.IsCancellationRequested)
                return new(WorkloadDecision.Denied);
            phase = Phase.StartIssued;
            if (!await coordinator.StartAsync(worker, permit, admission.Token).WaitAsync(admission.Token))
                return new(stop.IsCancellationRequested ? WorkloadDecision.Denied : WorkloadDecision.Unavailable);
            approval = await local.CheckAuthorityAsync(partition, admission.Token);
            if (approval != WorkloadDecision.Admitted) return new(approval);
            if (!local.TryDispatch(lease, handoff, admission.Token, out var target, out var skipDispatch)
                || session is not null && target is null)
                return new(WorkloadDecision.Denied);

            // Never detach or replay work on timeout. The worker sees the token,
            // and the central slot remains charged until actual stop is known.
            WorkloadPartition? recipient = null;
            byte[]? payload = null;
            if (skipDispatch)
            {
                // Even a cache hit and an event read require shared confirmation.
                payload = [];
            }
            else if (session?.ResourceId is { } resourceId)
            {
                if (connection is not { Live: true } || stop.IsCancellationRequested)
                    return new(WorkloadDecision.Denied);
                await using var observation = local.Observe(lease, stop.Token);
                phase = Phase.Executing;
                var receipt = await connection.Source.ReadAsync(resourceId, responseLimit, stop.Token);
                if (receipt is null || receipt.Identity != connection.Identity || receipt.ResourceId != resourceId)
                {
                    // The source no longer attests to this connection. Also
                    // suppress other in-flight reads, even at their final handoff.
                    local.CloseSession(session.Handle);
                    if (receipt is null) return new(WorkloadDecision.Indeterminate);
                    phase = Phase.Returned;
                    return new(WorkloadDecision.Denied);
                }
                phase = Phase.Returned;
                if (!receipt.Stopped && receipt.Payload.Length <= responseLimit)
                    payload = receipt.Payload.ToArray();
            }
            else
            {
                await using var observation = local.Observe(lease, stop.Token);
                phase = Phase.Executing;
                if (session is null)
                {
                    var response = await dispatch!(partition, stop.Token);
                    if (response is null) return new(WorkloadDecision.Indeterminate);
                    phase = Phase.Returned;
                    recipient = response.Recipient;
                    if (!response.Stopped && recipient == partition && response.Payload.Length <= responseLimit)
                        payload = response.Payload.ToArray();
                }
                else
                {
                    var replyData = await session.Dispatch!(target!, stop.Token);
                    if (replyData is null) return new(WorkloadDecision.Indeterminate);
                    // The callback returned, so execution is known to have stopped.
                    // Snapshot its bounded buffer before waiting on the database.
                    phase = Phase.Returned;
                    if (!replyData.Stopped && replyData.Recipient == target && replyData.Payload.Length <= responseLimit)
                        payload = replyData.Payload.ToArray();
                }
            }
            phase = Phase.Finishing;
            if (!await FinishAsync(coordinator, permit))
                return new(WorkloadDecision.Indeterminate);
            // Recheck after the last remote capacity call, even when a local
            // catalog hit or queued event did not need to run a worker.
            approval = await local.CheckAuthorityAsync(partition, stop.Token);
            if (approval != WorkloadDecision.Admitted) return new(approval);
            if (stop.IsCancellationRequested || execution.Remaining() <= TimeSpan.Zero)
                return new(WorkloadDecision.Denied);
            if (session is not null)
                return payload is null ? new(WorkloadDecision.Denied) : local.CompleteSession(lease, target!, payload);
            if (recipient is null || payload is null || !local.TryComplete(lease, recipient, payload.Length))
                return new(WorkloadDecision.Denied);
            return new(WorkloadDecision.Admitted, payload);
        }
    }

    private async Task<bool> FinishAsync(IWorkloadCapacityGrain coordinator, Guid permit)
    {
        // A disconnected caller must not prevent cleanup of known stopped work.
        using var cleanup = new CancellationTokenSource(CleanupTimeout, time);
        try
        {
            return await coordinator.FinishAsync(worker, permit, cleanup.Token).WaitAsync(cleanup.Token);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
