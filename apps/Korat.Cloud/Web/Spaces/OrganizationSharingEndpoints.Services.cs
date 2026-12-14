using System.Text.Json.Serialization;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AssignPublication(Guid AccountId, Guid OperationId, Guid BindingId, string ServerId,
    Guid SourceRevision, [property: JsonRequired] Guid? PublisherAssignmentId,
    Guid ReviewerAssignmentId, Guid RecipientAssignmentId, Guid? ProfileRevision = null);

internal static partial class OrganizationSharingEndpoints
{
    // Share the same fresh SSO proof, rate limiter, private responses and CSRF
    // requirement as Space invitations. No service identifiers convey authority.
    private static void MapServices(RouteGroupBuilder group, RouteGroupBuilder writes)
    {
        group.MapGet("/services", async (HttpContext ctx, CancellationToken ct) =>
            Results.Ok(await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                .OverviewAsync(Caller(ctx), ct)));
        group.MapGet("/services/{id:guid}/listing", async (HttpContext ctx, Guid id, CancellationToken ct) =>
        {
            // This selection is bound exclusively to the browser SSO session.
            if (ctx.Request.Headers.ContainsKey("Authorization"))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var resource = await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                .ResolveRecipientAsync(Caller(ctx), id, ct);
            return resource is null ? Results.NotFound() : Results.Ok(resource.Listing);
        });
        writes.MapPost("/services/assign", (HttpContext ctx, AssignPublication request) =>
            ChangePublicationAsync(ctx, request.AccountId, request.OperationId, "assign", null, request));
        foreach (var action in new[] { "submit", "approve", "reject", "withdraw" })
        {
            writes.MapPost("/services/{id:guid}/" + action, (HttpContext ctx, Guid id, Decision body) =>
                ChangePublicationAsync(ctx, body.AccountId, body.OperationId, action, id, null));
        }
    }

    private static async Task<IResult> ChangePublicationAsync(HttpContext ctx, Guid accountId, Guid operationId,
        string action, Guid? id, AssignPublication? request)
    {
        var caller = Caller(ctx);
        if (caller.Identity.User.Value != accountId) return Results.Conflict();
        await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
            .ApplyAsync(caller, operationId, action, id, request, ctx.RequestAborted);
        return Results.NoContent();
    }
}
