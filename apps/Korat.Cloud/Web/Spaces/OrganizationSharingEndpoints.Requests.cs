using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

internal static partial class OrganizationSharingEndpoints
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RequestDecision([property: JsonRequired] Guid AccountId, [property: JsonRequired] Guid Version);

    private sealed class MemberRequestRoute;

    // Mounted only in the organization-sharing group. Its filter resolves a fresh
    // SSO browser proof and marks responses private. The writes group also requires
    // antiforgery validation. A bearer token cannot select a different identity.
    private static void MapMemberRequests(RouteGroupBuilder group, RouteGroupBuilder writes)
    {
        const string path = "/service-requests";
        group.MapGet(path, async (HttpContext ctx, CancellationToken ct) =>
        {
            return Results.Ok(await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                .ServiceRequestsAsync(Caller(ctx), ct));
        }).WithMetadata(new MemberRequestRoute());
        foreach (var action in new[] { "approve", "deny", "withdraw", "revoke" })
        {
            writes.MapPost(path + "/{id:guid}/" + action, async (HttpContext ctx, Guid id, RequestDecision body, CancellationToken ct) =>
            {
                if (id == Guid.Empty || body.Version == Guid.Empty) return Results.BadRequest();
                var caller = Caller(ctx);
                if (caller.Identity.User.Value != body.AccountId) return Results.Conflict();
                if (ctx.RequestServices.GetRequiredService<IAuditLog>() is not ITransactionalAuditLog audit)
                    throw new SharingRejected(SharingFailure.Busy);
                var decide = ctx.RequestServices.GetRequiredService<MemberRequestCommands>();
                await decide(caller, id, body.Version, action, audit.CaptureRequest(ctx), ct);
                return Results.NoContent();
            }).WithMetadata(new MemberRequestRoute());
        }
    }

    // Inspect the route before trying SSO so a disabled installation never
    // prompts a signed-in visitor to reauthenticate for an unavailable feature.
    private static bool MemberRequestsEnabled(IConfiguration config) =>
        config.GetValue<bool>(MemberConsentWorkflow.EnabledKey) &&
        config.GetValue<bool>(MemberConsentWorkflow.RequestsEnabledKey) &&
        OrganizationSsoProof.Configured(config);

    private static IResult? CheckMemberRequests(HttpContext ctx)
    {
        if (!MemberRequestsEnabled(ctx.RequestServices.GetRequiredService<IConfiguration>())) return Results.NotFound();
        if (ctx.Request.Headers.ContainsKey("Authorization")) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return null;
    }
}
