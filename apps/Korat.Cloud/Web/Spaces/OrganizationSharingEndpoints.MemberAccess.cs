using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

internal static partial class OrganizationSharingEndpoints
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record MemberAccessDecision(Guid AccountId, Guid OperationId, string? Version);

    private static void MapMemberAccess(RouteGroupBuilder group, RouteGroupBuilder writes)
    {
        const string access = "/organizations/{organizationId:guid}/members/{memberId:guid}/access";
        group.MapGet(access, async (HttpContext ctx, Guid organizationId, Guid memberId, Guid accountId,
            int? directoryOffset, EfOrganizationSharing store, CancellationToken ct) =>
        {
            var caller = MemberAccessCaller(ctx, accountId);
            return Results.Ok(await store.ReadMemberAccessAsync(caller, organizationId, memberId, ct,
                directoryOffset ?? 0, OrganizationPublications.CurrentForMemberImpactAsync));
        });
        writes.MapPost(access + "/pause", (HttpContext ctx, Guid organizationId, Guid memberId,
            MemberAccessDecision body) => DecideMemberAccessAsync(ctx, organizationId, memberId, body, true));
        writes.MapPost(access + "/resume", (HttpContext ctx, Guid organizationId, Guid memberId,
            MemberAccessDecision body) => DecideMemberAccessAsync(ctx, organizationId, memberId, body, false));
    }

    private static SharingActor MemberAccessCaller(HttpContext ctx, Guid expected)
    {
        if (ctx.Request.Headers.ContainsKey("Authorization"))
            throw new SharingRejected(SharingFailure.Unauthenticated);
        var caller = Caller(ctx);
        if (caller.Identity.User.Value != expected) throw new SharingRejected(SharingFailure.Conflict);
        return caller;
    }

    private static async Task<IResult> DecideMemberAccessAsync(HttpContext ctx, Guid organizationId, Guid memberId,
        MemberAccessDecision body, bool pause)
    {
        var actor = MemberAccessCaller(ctx, body.AccountId);
        if (organizationId == Guid.Empty || memberId == Guid.Empty || body.OperationId == Guid.Empty ||
            body.Version is not { Length: 64 } || !body.Version.All(char.IsAsciiHexDigitUpper))
            throw new SharingRejected(SharingFailure.Invalid);
        if (ctx.RequestServices.GetRequiredService<IAuditLog>() is not ITransactionalAuditLog audit)
            throw new SharingRejected(SharingFailure.Busy);
        var origin = audit.CaptureRequest(ctx);
        var apply = ctx.RequestServices.GetRequiredService<MemberAccessCommands>();
        await apply(actor, organizationId, memberId,
            new(body.OperationId, body.Version, pause, origin.TraceId, origin.SourceIp), ctx.RequestAborted);
        return Results.NoContent();
    }
}
