using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.Extensions.Options;

namespace Korat.Cloud.Web.Spaces;

[GenerateSerializer, JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AssignPublication(
    [property: Id(0)] Guid AccountId,
    [property: Id(1)] Guid OperationId,
    [property: Id(2)] Guid BindingId,
    [property: Id(3)] string ServerId,
    [property: Id(4)] Guid SourceRevision,
    [property: Id(5), JsonRequired] Guid? PublisherAssignmentId,
    [property: Id(6)] Guid ReviewerAssignmentId,
    [property: Id(7)] Guid RecipientAssignmentId,
    [property: Id(8)] Guid? ProfileRevision = null)
{
    public override string ToString() => nameof(AssignPublication);
}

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
            var requestEndpoint = ListingRequestEndpoint(ctx);
            var profileVersion = ctx.Request.Headers["X-Korat-Codex-Profile"];
            var codexEndpoint = profileVersion.Count == 1 && profileVersion[0] == "1" ? requestEndpoint : null;
            var (resource, profile) = await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                .ResolveListingAsync(Caller(ctx), id, codexEndpoint, ct);
            if (resource is null) return Results.NotFound();
            var listing = resource.Listing;
            // PublicationListingDto also participates in the consent fingerprint.
            // Keep the additive guide address confined to this HTTP response.
            if (requestEndpoint != null && profile != null) return Results.Ok(new
            {
                listing.AccountId, listing.Id, listing.Name, listing.SpaceName, listing.OrganizationName,
                listing.Mode, listing.Revision, listing.ApprovedAt, RequestEndpoint = requestEndpoint, CodexWorkProfile = profile
            });
            return requestEndpoint is null ? Results.Ok(listing) : Results.Ok(new
            {
                listing.AccountId, listing.Id, listing.Name, listing.SpaceName, listing.OrganizationName,
                listing.Mode, listing.Revision, listing.ApprovedAt, RequestEndpoint = requestEndpoint
            });
        });
        writes.MapPost("/services/assign", (HttpContext ctx, AssignPublication request) =>
            ChangePublicationAsync(ctx, request.AccountId, request.OperationId, "assign", null, request));
        foreach (var action in new[] { "submit", "approve", "reject", "withdraw" })
        {
            writes.MapPost("/services/{id:guid}/" + action, (HttpContext ctx, Guid id, Decision body) =>
                ChangePublicationAsync(ctx, body.AccountId, body.OperationId, action, id, null));
        }
    }

    private static string? ListingRequestEndpoint(HttpContext ctx)
    {
        // Older browser tabs validate the exact listing fields. Only a client
        // that explicitly supports the guide receives the additive field.
        var version = ctx.Request.Headers["X-Korat-Request-Guide"];
        if (version.Count != 1 || version[0] != "1") return null;

        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!bool.TryParse(config[MemberConsentWorkflow.EnabledKey], out var consentEnabled) || !consentEnabled ||
            !bool.TryParse(config[MemberConsentWorkflow.RequestsEnabledKey], out var requestsEnabled) || !requestsEnabled ||
            !OrganizationSsoProof.Configured(config)) return null;

        var origin = ctx.RequestServices.GetRequiredService<IOptions<CliOptions>>().Value.PublicOrigin;
        const string prefix = "https://";
        if (origin is null || !origin.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            origin.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
            uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            return null;

        // Uri normalizes dot segments and empty user information. Verify the original
        // authority so only a bare HTTPS origin with an optional root slash qualifies.
        var address = origin.EndsWith('/') ? origin[..^1] : origin;
        if (address.AsSpan(prefix.Length).IndexOfAny('/', '@') >= 0) return null;

        // The authorize endpoint compares the configured origin literally after trimming
        // the final slash. Preserve its spelling, including the configured port.
        return address + "/mcp";
    }

    private static async Task<IResult> ChangePublicationAsync(HttpContext ctx, Guid accountId, Guid operationId,
        string action, Guid? id, AssignPublication? request)
    {
        var caller = Caller(ctx);
        if (caller.Identity.User.Value != accountId) return Results.Conflict();
        if (operationId == Guid.Empty || id == Guid.Empty) return Results.BadRequest();
        if (ctx.RequestServices.GetRequiredService<IAuditLog>() is not ITransactionalAuditLog audit)
            throw new SharingRejected(SharingFailure.Busy);
        var apply = ctx.RequestServices.GetRequiredService<PublicationCommands>();
        await apply(caller, operationId, action, id, request, audit.CaptureRequest(ctx), ctx.RequestAborted);
        return Results.NoContent();
    }
}
