using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Security;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

internal static partial class OrganizationSharingEndpoints
{
    private static readonly object CallerKey = new();

    // The expected account is a stale-tab guard, never the source of identity.
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Enable(Guid AccountId, Guid OperationId, Guid? OrganizationId, string? OrganizationName);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Disable(Guid AccountId, Guid OperationId, Guid OrganizationId, Guid BindingId);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Invite(Guid AccountId, Guid OperationId, Guid OrganizationId, Guid BindingId, Guid RecipientId);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Decision(Guid AccountId, Guid OperationId);

    public static void MapOrganizationSharing(this WebApplication app)
    {
        var group = app.MapGroup("/api/organization-sharing")
            .RequireRateLimiting(RateLimiterRegistration.AuthDefaultPolicy)
            .AddEndpointFilter(async (context, next) =>
            {
                var ctx = context.HttpContext;
                ctx.Response.Headers.CacheControl = "private, no-store";
                if (ctx.GetEndpoint()?.Metadata.GetMetadata<EmployeeGrantRoute>() is not null &&
                    !EmployeeGrantReviewEnabled(ctx.RequestServices)) return Results.NotFound();
                if (ctx.GetEndpoint()?.Metadata.GetMetadata<MemberRequestRoute>() is not null &&
                    CheckMemberRequests(ctx) is { } denied) return denied;
                if (!ctx.Request.Cookies.ContainsKey(CanonicalSigninHandler.SessionCookieName))
                    return Results.Unauthorized();
                var proof = ctx.RequestServices.GetRequiredService<OrganizationSsoProof>();
                var actor = await proof.ResolveAsync(ctx, ctx.RequestAborted);
                if (actor is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
                ctx.Items[CallerKey] = actor;
                try { return await next(context); }
                catch (SharingRejected ex)
                {
                    return ex.Reason switch
                    {
                        SharingFailure.Invalid => Results.BadRequest(),
                        SharingFailure.Unauthenticated => Results.StatusCode(StatusCodes.Status403Forbidden),
                        SharingFailure.Conflict => Results.Conflict(),
                        SharingFailure.Busy => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
                        _ => Results.NotFound()
                    };
                }
            });

        group.MapGet("", async (HttpContext ctx, EfOrganizationSharing store, CancellationToken ct) =>
            Results.Ok(await store.OverviewAsync(Caller(ctx), ct)));

        group.MapGet("/removals/{bindingId:guid}/{assignmentId:guid?}", async (HttpContext ctx,
            Guid bindingId, Guid? assignmentId, Guid accountId, Guid organizationId, string spaceId,
            Guid? after, CancellationToken ct) =>
        {
            if (ctx.Request.Headers.ContainsKey("Authorization"))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var caller = Caller(ctx);
            if (caller.Identity.User.Value != accountId) return Results.Conflict();
            if (bindingId == Guid.Empty || assignmentId == Guid.Empty || organizationId == Guid.Empty ||
                after == Guid.Empty || string.IsNullOrWhiteSpace(spaceId) || spaceId.Length > 64)
                return Results.BadRequest();
            return await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                .ReadRemovalHistoryAsync(caller, organizationId, spaceId, bindingId, assignmentId, after, ct);
        });

        var writes = group.MapGroup("").RequireAntiforgeryValidation();
        MapMemberAccess(group, writes);
        MapServices(group, writes);
        MapMemberRequests(group, writes);
        MapEmployeeGrantReview(group);
        writes.MapPost("/spaces/{spaceId}/enable", (HttpContext ctx, string spaceId, Enable body) =>
            ApplyAsync(ctx, body.AccountId, new EnableSharing(body.OperationId, spaceId,
                body.OrganizationId, body.OrganizationName)));
        writes.MapPost("/spaces/{spaceId}/disable", (HttpContext ctx, string spaceId, Disable body) =>
            ApplyAsync(ctx, body.AccountId, new DisableSharing(body.OperationId, spaceId,
                body.OrganizationId, body.BindingId)));
        writes.MapPost("/spaces/{spaceId}/invite", (HttpContext ctx, string spaceId, Invite body) =>
            ApplyAsync(ctx, body.AccountId, new InviteAccount(body.OperationId, spaceId,
                body.OrganizationId, body.BindingId, body.RecipientId)));
        writes.MapPost("/invitations/{id:guid}/accept", (HttpContext ctx, Guid id, Decision body) =>
            ApplyAsync(ctx, body.AccountId, new AnswerInvitation(body.OperationId, id, true)));
        writes.MapPost("/invitations/{id:guid}/decline", (HttpContext ctx, Guid id, Decision body) =>
            ApplyAsync(ctx, body.AccountId, new AnswerInvitation(body.OperationId, id, false)));
        writes.MapPost("/invitations/{id:guid}/revoke", (HttpContext ctx, Guid id, Decision body) =>
            ApplyAsync(ctx, body.AccountId, new RevokeInvitation(body.OperationId, id)));
    }

    private static SharingActor Caller(HttpContext ctx) => (SharingActor)ctx.Items[CallerKey]!;

    private static async Task<IResult> ApplyAsync(HttpContext ctx, Guid expected, SharingOperation operation)
    {
        var actor = Caller(ctx);
        if (actor.Identity.User.Value != expected) return Results.Conflict();
        var audit = ctx.RequestServices.GetRequiredService<IAuditLog>();
        var receipt = operation is EnableSharing or DisableSharing
            ? await ctx.RequestServices.GetRequiredService<SpaceBindingCommands>()(actor, operation, ctx.RequestAborted)
            : await ctx.RequestServices.GetRequiredService<EfOrganizationSharing>()
                .ApplyAsync(actor, operation, ctx.RequestAborted);
        // Record each confirmed request, including an idempotent retry after an audit outage.
        // The immutable change in the same transaction is the source of mutation counts.
        await audit.RecordAsync(new AuditEvent(
            Action: AuditActions.OrganizationSharing, TargetType: "space_binding",
            TargetId: receipt.BindingId.ToString("N"), SpaceId: receipt.SpaceId,
            ActorType: AuditActorTypes.User, ActorId: actor.Identity.User.ToString(), AuthKind: "sso",
            DetailsJson: AuditDetails.Json(new
            {
                action = receipt.Action, operationId = operation.OperationId,
                invitationId = receipt.InvitationId, replay = receipt.Replayed
            })), required: true, ctx.RequestAborted);
        return Results.NoContent();
    }
}
