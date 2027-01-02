using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

[GenerateSerializer]
internal sealed record PublicationCall(
    [property: Id(0)] SpaceSharingCaller Caller,
    [property: Id(1)] Guid OperationId,
    [property: Id(2)] string TraceId,
    [property: Id(3)] string SourceIp)
{
    public override string ToString() => nameof(PublicationCall);
}

// The publication id does not exist until the first transaction commits.
internal interface IPublicationAssignmentGrain : IGrainWithGuidKey
{
    Task<SpaceSharingStatus> AssignAsync(PublicationCall call, AssignPublication request, CancellationToken ct);
}

internal interface IPublicationGrain : IGrainWithGuidKey
{
    Task<SpaceSharingStatus> SubmitAsync(PublicationCall call, CancellationToken ct);
    Task<SpaceSharingStatus> ApproveAsync(PublicationCall call, CancellationToken ct);
    Task<SpaceSharingStatus> RejectAsync(PublicationCall call, CancellationToken ct);
    Task<SpaceSharingStatus> WithdrawAsync(PublicationCall call, CancellationToken ct);
}

internal delegate Task PublicationCommands(SharingActor caller, Guid operationId, string action,
    Guid? publicationId, AssignPublication? request, (string TraceId, string SourceIp) origin, CancellationToken ct);

internal static class PublicationRegistration
{
    internal static void AddPublicationCommands(this IServiceCollection services) =>
        services.AddScoped<PublicationCommands>(sp =>
        {
            var cluster = sp.GetRequiredService<IClusterClient>();
            return (caller, operation, action, id, request, origin, ct) =>
            {
                var proof = new SpaceSharingCaller(caller.Identity.User.Value, caller.Identity.Issuer,
                    caller.Identity.Subject, caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
                return ApplyAsync(cluster, new(proof, operation, origin.TraceId, origin.SourceIp), action, id, request, ct);
            };
        });

    private static async Task ApplyAsync(IClusterClient cluster, PublicationCall call, string action,
        Guid? id, AssignPublication? request, CancellationToken ct)
    {
        SpaceSharingStatus status;
        try
        {
            if (request != null && action == "assign" && id == null)
                status = await cluster.GetGrain<IPublicationAssignmentGrain>(request.BindingId).AssignAsync(call, request, ct);
            else if (request == null && id is { } publication)
            {
                var grain = cluster.GetGrain<IPublicationGrain>(publication);
                status = await (action switch
                {
                    "submit" => grain.SubmitAsync(call, ct),
                    "approve" => grain.ApproveAsync(call, ct),
                    "reject" => grain.RejectAsync(call, ct),
                    "withdraw" => grain.WithdrawAsync(call, ct),
                    _ => throw new SharingRejected(SharingFailure.Invalid)
                });
            }
            else throw new SharingRejected(SharingFailure.Invalid);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
             GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
        {
            throw new SharingRejected(SharingFailure.Busy);
        }
        if (status is SpaceSharingStatus.Applied or SpaceSharingStatus.Replayed) return;
        throw new SharingRejected(status switch
        {
            SpaceSharingStatus.Invalid => SharingFailure.Invalid,
            SpaceSharingStatus.Unauthenticated => SharingFailure.Unauthenticated,
            SpaceSharingStatus.Conflict => SharingFailure.Conflict,
            SpaceSharingStatus.Busy => SharingFailure.Busy,
            _ => SharingFailure.Unavailable
        });
    }
}
