namespace Korat.Cloud.Gateways.Admission;

internal sealed record WorkloadResponse(WorkloadPartition Recipient, ReadOnlyMemory<byte> Payload, bool Stopped = false);

internal sealed record WorkloadResult(WorkloadDecision Decision, ReadOnlyMemory<byte> Response = default);

internal readonly record struct WorkloadBudgetVersions(long Internal, long CustomerFacing);

// One worker ID per process incarnation. Only an already authorized route may
// enter this adapter. A normal callback return confirms that execution ended,
// including an acknowledged stop. A thrown exception leaves execution uncertain.
internal sealed class CoordinatedWorkloadAdmission(LocalWorkloadAdmission local, IGrainFactory grains,
    Guid worker, WorkloadBudgetVersions versions, TimeProvider time)
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    public Task<WorkloadResult> RunAsync(WorkloadRoute route, int requestBytes, int responseLimit,
        Func<WorkloadPartition, CancellationToken, Task<WorkloadResponse>> dispatch, CancellationToken ct = default) =>
        RunCoreAsync(route, requestBytes, responseLimit, dispatch, null, ct);

    private sealed record SessionRequest(WorkloadSession Handle, WorkloadSessionOperation Operation,
        Func<WorkloadSessionTarget, CancellationToken, Task<WorkloadSessionResponse>> Dispatch);

    // The connection supplies its original handle. The trusted adapter resolves
    // the current caller and route independently, even for local reads.
    public Task<WorkloadResult> RunSessionAsync(WorkloadSession session, WorkloadRoute route,
        WorkloadSessionOperation operation, int requestBytes, int responseLimit,
        Func<WorkloadSessionTarget, CancellationToken, Task<WorkloadSessionResponse>> dispatch,
        CancellationToken ct = default) =>
        RunCoreAsync(route, requestBytes, responseLimit, null, new(session, operation, dispatch), ct);

    private async Task<WorkloadResult> RunCoreAsync(WorkloadRoute route, int requestBytes, int responseLimit,
        Func<WorkloadPartition, CancellationToken, Task<WorkloadResponse>>? dispatch, SessionRequest? session,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || worker == Guid.Empty || (session is null
                ? dispatch is null : session.Handle is null || session.Dispatch is null))
            return new(WorkloadDecision.Denied);

        var started = time.GetTimestamp();
        var utc = time.GetUtcNow();
        var decision = session is null
            ? local.Admit(route, requestBytes, responseLimit, out var lease)
            : local.AdmitSession(session.Handle, route, session.Operation, requestBytes, responseLimit, out lease);
        if (lease is null) return new(decision);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IWorkloadCapacityGrain? coordinator = null;
        var permit = Guid.Empty;
        var invoked = false;
        var cleanup = false;
        try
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
            coordinator = pool.Coordinator(grains);
            var request = new CapacityRequest(worker, Guid.NewGuid(), registration.Workload,
                partition.Grant.Route.Caller.Customer, (long)requestBytes + responseLimit,
                (utc + AdmissionTimeout).ToUnixTimeMilliseconds(), budgetVersion);

            using var timeout = new CancellationTokenSource(AdmissionTimeout, time);
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var reply = await coordinator.ReserveAsync(request, admission.Token).WaitAsync(admission.Token);
            if (reply.Decision != WorkloadDecision.Admitted) return new(reply.Decision);
            permit = reply.Permit;
            if (permit == Guid.Empty) return new(WorkloadDecision.Unavailable);
            cleanup = true;
            var lifetime = DateTimeOffset.FromUnixTimeMilliseconds(reply.ExpiresUnixMs) - utc;

            if (Remaining(AdmissionTimeout) <= TimeSpan.Zero || Remaining(lifetime) <= TimeSpan.Zero || !await coordinator
                    .StartAsync(worker, permit, admission.Token).WaitAsync(admission.Token))
                return new(WorkloadDecision.Unavailable);
            WorkloadSessionTarget? target = null;
            var skipDispatch = false;
            if (!local.TryBind(lease, stop, Remaining(lifetime))
                || session is not null && (!local.TrySessionTarget(lease, out target, out skipDispatch) || target is null)
                || admission.IsCancellationRequested
                || Remaining(AdmissionTimeout) <= TimeSpan.Zero || Remaining(lifetime) <= TimeSpan.Zero
                || stop.IsCancellationRequested)
                return new(WorkloadDecision.Denied);

            // Never detach or replay work on timeout. The worker sees the token,
            // and the central slot remains charged until actual stop is known.
            WorkloadResponse? response = null;
            byte[]? payload = null;
            if (skipDispatch)
            {
                // Even a cache hit and an event read require shared confirmation.
                payload = [];
            }
            else
            {
                invoked = true;
                cleanup = false;
                if (session is null)
                {
                    response = await dispatch!(partition, stop.Token);
                    if (response is null) return new(WorkloadDecision.Indeterminate);
                }
                else
                {
                    var result = await session.Dispatch(target!, stop.Token);
                    if (result is null) return new(WorkloadDecision.Indeterminate);
                    // The callback returned, so execution is known to have stopped.
                    // Snapshot its bounded buffer before waiting on the database.
                    cleanup = true;
                    if (!result.Stopped && result.Recipient == target && result.Payload.Length <= responseLimit)
                        payload = result.Payload.ToArray();
                }
            }
            cleanup = false;
            if (!await FinishAsync(coordinator, permit))
                return new(WorkloadDecision.Indeterminate);
            if (stop.IsCancellationRequested || Remaining(lifetime) <= TimeSpan.Zero)
                return new(WorkloadDecision.Denied);
            if (session is not null)
                return payload is null ? new(WorkloadDecision.Denied) : local.CompleteSession(lease, target!, payload);
            if (response is null || response.Stopped || !local.TryComplete(lease, response.Recipient, response.Payload.Length))
                return new(WorkloadDecision.Denied);
            return new(WorkloadDecision.Admitted, response.Payload);
        }
        catch (Exception)
        {
            // No payload or exception data crosses this boundary. An unknown
            // worker outcome must be reconciled by the supervisor, never replayed.
            return new(invoked ? WorkloadDecision.Indeterminate : WorkloadDecision.Unavailable);
        }
        finally
        {
            local.Cancel(lease);
            if (cleanup && coordinator is not null) await FinishAsync(coordinator, permit);
        }

        TimeSpan Remaining(TimeSpan lifetime)
        {
            var age = time.GetElapsedTime(started);
            var wall = time.GetUtcNow() - utc;
            if (age < TimeSpan.Zero || wall < TimeSpan.Zero) return TimeSpan.Zero;
            return lifetime - (age > wall ? age : wall);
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
