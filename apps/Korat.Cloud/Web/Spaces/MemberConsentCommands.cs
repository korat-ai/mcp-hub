using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

[GenerateSerializer]
internal sealed record MemberConsentResult(
    [property: Id(0)] SharingFailure? Failure,
    [property: Id(1)] bool CanReturn = false);

internal interface IMemberConsentGrain : IGrainWithGuidKey
{
    Task<MemberConsentResult> SaveAsync(SpaceSharingCaller caller, MemberConsentCommand command,
        string traceId, string sourceIp, CancellationToken ct);
}

internal delegate Task<bool> MemberConsentCommands(SharingActor caller, MemberConsentCommand command,
    HttpContext context, CancellationToken ct);

internal static class MemberConsentRegistration
{
    internal static void AddMemberConsentCommands(this IServiceCollection services) =>
        services.AddScoped<MemberConsentCommands>(sp =>
        {
            var cluster = sp.GetRequiredService<IClusterClient>();
            var log = sp.GetRequiredService<IAuditLog>();
            return async (caller, command, context, ct) =>
            {
                if (command.AttemptId == Guid.Empty) throw new SharingRejected(SharingFailure.Invalid);
                if (log is not ITransactionalAuditLog audit) throw new SharingRejected(SharingFailure.Busy);
                var (trace, source) = audit.CaptureRequest(context);
                var proof = new SpaceSharingCaller(caller.Identity.User.Value, caller.Identity.Issuer,
                    caller.Identity.Subject, caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
                try
                {
                    var grain = cluster.GetGrain<IMemberConsentGrain>(command.AttemptId);
                    var result = await grain.SaveAsync(proof, command, trace, source, ct);
                    if (result.Failure is { } reason) throw new SharingRejected(reason);
                    return result.CanReturn;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
                     GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
                {
                    throw new SharingRejected(SharingFailure.Busy);
                }
            };
        });
}
