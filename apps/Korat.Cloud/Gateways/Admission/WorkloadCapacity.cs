namespace Korat.Cloud.Gateways.Admission;

// Only the policy adapter constructs this key, after local authorization.
// Keep key extensions stable across config or credential changes.
internal readonly record struct CapacityPool(Guid Organization, WorkloadTraffic Traffic)
{
    internal IWorkloadCapacityGrain Coordinator(IGrainFactory grains) =>
        grains.GetGrain<IWorkloadCapacityGrain>(Organization, Traffic switch
        {
            WorkloadTraffic.Internal => "internal",
            WorkloadTraffic.CustomerFacing => "customer-facing",
            _ => throw new ArgumentOutOfRangeException(nameof(Traffic)),
        });

    internal static CapacityPool FromKey(Guid organization, string? extension) => new(organization, extension switch
    {
        "internal" => WorkloadTraffic.Internal,
        "customer-facing" => WorkloadTraffic.CustomerFacing,
        _ => default,
    });

    internal bool Valid => Organization != Guid.Empty && Enum.IsDefined(Traffic);
}

[GenerateSerializer]
internal sealed record CapacityRequest(
    [property: Id(0)] Guid Worker,
    [property: Id(1)] Guid Attempt,
    [property: Id(2)] Guid Workload,
    [property: Id(3)] Guid? Customer,
    [property: Id(4)] long Bytes,
    [property: Id(5)] long DeadlineUnixMs,
    [property: Id(6)] long BudgetVersion);

[GenerateSerializer]
internal sealed record CapacityReply(
    [property: Id(0)] WorkloadDecision Decision,
    [property: Id(1)] Guid Permit = default,
    [property: Id(2)] long ExpiresUnixMs = 0);

internal interface IWorkloadCapacityStore
{
    Task<CapacityReply> ReserveAsync(CapacityPool pool, CapacityRequest request, CancellationToken ct);
    Task<bool> StartAsync(CapacityPool pool, Guid worker, Guid permit, CancellationToken ct);
    Task<bool> FinishAsync(CapacityPool pool, Guid worker, Guid permit, CancellationToken ct);
    Task<bool> FenceStoppedWorkerAsync(CapacityPool pool, Guid worker, CancellationToken ct);
}

internal interface IWorkloadCapacityGrain : IGrainWithGuidCompoundKey
{
    Task<CapacityReply> ReserveAsync(CapacityRequest request, CancellationToken ct);
    Task<bool> StartAsync(Guid worker, Guid permit, CancellationToken ct);
    Task<bool> FinishAsync(Guid worker, Guid permit, CancellationToken ct);
    // Only for the supervisor after confirmed worker termination. No timer-based inference.
    Task<bool> FenceStoppedWorkerAsync(Guid worker, CancellationToken ct);
}
