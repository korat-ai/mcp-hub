using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

[GenerateSerializer]
internal readonly record struct MemberRequestResult(
    [property: Id(0)] bool Applied, [property: Id(1)] SharingFailure? Failure = null);

internal interface IMemberRequestGrain : IGrainWithGuidKey
{
    Task<MemberRequestResult> DecideAsync(SpaceSharingCaller caller, Guid version, string action,
        string traceId, string sourceIp, CancellationToken ct);
}

internal delegate Task MemberRequestCommands(SharingActor caller, Guid requestId, Guid version, string action,
    (string TraceId, string SourceIp) origin, CancellationToken ct);

internal static class MemberRequestRegistration
{
    internal static void AddMemberRequestCommands(this IServiceCollection services, IClusterClient? client = null) =>
        services.AddScoped<MemberRequestCommands>(sp =>
        {
            var cluster = client ?? sp.GetRequiredService<IClusterClient>();
            return async (caller, id, version, action, origin, ct) =>
            {
                var proof = new SpaceSharingCaller(caller.Identity.User.Value, caller.Identity.Issuer,
                    caller.Identity.Subject, caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
                MemberRequestResult result;
                try
                {
                    var grain = cluster.GetGrain<IMemberRequestGrain>(id);
                    result = await grain.DecideAsync(proof, version, action, origin.TraceId, origin.SourceIp, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
                     GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
                {
                    throw new SharingRejected(SharingFailure.Busy);
                }

                if (!result.Applied || result.Failure != null)
                    throw new SharingRejected(result.Failure ?? SharingFailure.Busy);
            };
        });
}

// Carry the web host's origin into all events, including the retirement of an
// existing connection in the same transaction. The silo has no HTTP context.
internal sealed class MemberRequestAudit(ITransactionalAuditLog log, (string TraceId, string SourceIp) source)
    : ITransactionalAuditLog
{
    public (string TraceId, string SourceIp) CaptureRequest(HttpContext ctx) => source;

    public Task<Action> StageAsync(KoratDbContext db, AuditEvent auditEvent, CancellationToken ct,
        (string TraceId, string SourceIp)? origin = null) => log.StageAsync(db, auditEvent, ct, source);
}
