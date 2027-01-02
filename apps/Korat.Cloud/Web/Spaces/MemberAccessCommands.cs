using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.GrainInterfaces;
using Korat.Grains;
using Korat.Persistence;
using Orleans.Runtime;

namespace Korat.Cloud.Web.Spaces;

internal delegate Task MemberAccessCommands(SharingActor caller, Guid organizationId, Guid memberId,
    MemberAccessChange change, CancellationToken ct);

internal static class MemberAccessRegistration
{
    internal static void AddMemberAccessCommands(this IServiceCollection services)
    {
        services.AddScoped<StageMemberAccessAudit>(sp => Audit(sp.GetRequiredService<IAuditLog>()));
        services.AddScoped<MemberAccessCommands>(sp =>
        {
            var client = sp.GetRequiredService<IClusterClient>();
            return (caller, org, member, change, ct) => ApplyAsync(client, caller, org, member, change, ct);
        });
    }

    internal static StageMemberAccessAudit Audit(IAuditLog log) => (db, actor, org, memberId, change, ct) =>
    {
        if (log is not ITransactionalAuditLog audit) throw new SharingRejected(SharingFailure.Busy);
        var entry = new AuditEvent(
            Action: AuditActions.OrganizationMemberAccess, TargetType: "organization",
            TargetId: org.ToString("N"), ActorType: AuditActorTypes.User, ActorId: actor.ToString("N"), AuthKind: "sso",
            DetailsJson: AuditDetails.Json(new { action = change.Pause ? "pause" : "resume", memberId, operationId = change.OperationId }));
        return audit.StageAsync(db, entry, ct, (change.TraceId, change.SourceIp));
    };

    private static async Task ApplyAsync(IClusterClient client, SharingActor caller, Guid org, Guid member,
        MemberAccessChange change, CancellationToken ct)
    {
        var proof = new SpaceSharingCaller(caller.Identity.User.Value, caller.Identity.Issuer, caller.Identity.Subject,
            caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
        SpaceSharingStatus result;
        try
        {
            result = await client.GetGrain<IMemberAccessGrain>(org, member.ToString("N")).SetPauseAsync(proof, change, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is TimeoutException or SiloUnavailableException or OrleansMessageRejectionException ||
             GrainExceptionUnwrap.Find(ex)?.Code == KoratErrorCode.DataStoreUnavailable))
        {
            throw new SharingRejected(SharingFailure.Busy);
        }
        if (result is SpaceSharingStatus.Applied or SpaceSharingStatus.Replayed) return;
        throw new SharingRejected(result switch
        {
            SpaceSharingStatus.Invalid => SharingFailure.Invalid,
            SpaceSharingStatus.Unauthenticated => SharingFailure.Unauthenticated,
            SpaceSharingStatus.Conflict => SharingFailure.Conflict,
            SpaceSharingStatus.Busy => SharingFailure.Busy,
            _ => SharingFailure.Unavailable
        });
    }
}
