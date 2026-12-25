using System.Security.Cryptography;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Auth.Security;
using Microsoft.AspNetCore.DataProtection;

namespace Korat.Cloud.Web.Spaces;

internal static partial class OrganizationSharingEndpoints
{
    private sealed class EmployeeGrantRoute;

    // The same startup opt-in as observation. The profile advertises availability
    // only. Neither this flag nor an account ID permits reading a grant.
    internal static bool EmployeeGrantReviewEnabled(IServiceProvider services) =>
        services.GetService<MemberToolObserver>() is not null &&
        MemberRequestsEnabled(services.GetRequiredService<IConfiguration>());

    private static void MapEmployeeGrantReview(RouteGroupBuilder group)
    {
        const string path = "/employee-grants";
        group.MapGet(path, (HttpContext ctx, CancellationToken ct) => EmployeeGrantsAsync(ctx, null, ct))
            .WithMetadata(new MemberRequestRoute(), new EmployeeGrantRoute());
        group.MapGet(path + "/by-request/{requestId}", (HttpContext ctx, string requestId, CancellationToken ct) =>
                EmployeeGrantsAsync(ctx, null, ct, requestId: Guid.TryParse(requestId, out var id) ? id : Guid.Empty))
            .WithMetadata(new MemberRequestRoute(), new EmployeeGrantRoute());
        group.MapGet(path + "/{activationId}", (HttpContext ctx, string activationId, CancellationToken ct) =>
                EmployeeGrantsAsync(ctx, Guid.TryParse(activationId, out var id) ? id : Guid.Empty, ct))
            .WithMetadata(new MemberRequestRoute(), new EmployeeGrantRoute());
        group.MapGet(path + "/{activationId}/actions", (HttpContext ctx, string activationId, CancellationToken ct) =>
                EmployeeGrantsAsync(ctx, Guid.TryParse(activationId, out var id) ? id : Guid.Empty, ct, actions: true))
            .WithMetadata(new MemberRequestRoute(), new EmployeeGrantRoute());
        group.MapPost(path + "/{activationId}/actions/search", (HttpContext ctx, string activationId, CancellationToken ct) =>
                EmployeeGrantsAsync(ctx, Guid.TryParse(activationId, out var id) ? id : Guid.Empty, ct, actions: true, search: true))
            .WithMetadata(new MemberRequestRoute(), new EmployeeGrantRoute())
            .RequireAntiforgeryValidation();
    }

    private static async Task<IResult> EmployeeGrantsAsync(HttpContext ctx, Guid? activationId, CancellationToken ct,
        bool actions = false, bool search = false, Guid? requestId = null)
    {
        var caller = Caller(ctx);
        var query = ctx.Request.Query;
        if (query.Any(p => p.Value.Count != 1) ||
            !Guid.TryParse(query["accountId"], out var account) || account == Guid.Empty)
            return Results.BadRequest();
        if (caller.Identity.User.Value != account) return Results.Conflict();
        var publications = ctx.RequestServices.GetRequiredService<OrganizationPublications>();
        if (requestId is { } original)
        {
            if (original == Guid.Empty || query.Count != 1) return Results.BadRequest();
            var detail = await publications.ReviewEmployeeGrantsAsync(caller, null, null, null, ct,
                ctx.RequestServices.GetService<IClusterClient>(), requestId: original);
            return Results.Ok(new { accountId = account, requestId = original, detail.CheckedAt, detail.RecheckAt,
                grant = detail.Grants.Single(), detail.ActionList });
        }
        if (activationId is { } id)
        {
            var grantId = query["grantId"].ToString();
            var hasCursor = actions && !search && query.ContainsKey("after");
            if (id == Guid.Empty || query.Count != (hasCursor ? 3 : 2) ||
                !Guid.TryParseExact(grantId, "N", out var grant) || grant == Guid.Empty || grant.ToString("N") != grantId)
                return Results.BadRequest();
            EmployeeActionRequest? request = null;
            if (actions)
            {
                var dataProtection = ctx.RequestServices.GetRequiredService<IDataProtectionProvider>();
                var separateTitles = EmployeeActionRequest.ReadSeparateTitlesHeader(ctx.Request);
                request = search
                    ? await EmployeeActionRequest.ParseSearchAsync(ctx.Request, dataProtection, separateTitles, ct)
                    : EmployeeActionRequest.Parse(dataProtection, hasCursor ? query["after"].ToString() : null, separateTitles);
            }
            var detail = await publications.ReviewEmployeeGrantsAsync(caller, null, id, grantId, ct,
                ctx.RequestServices.GetService<IClusterClient>(), request);
            if (actions)
                return Results.Bytes(detail.ActionResponse!, "application/json; charset=utf-8");
            return Results.Ok(new { accountId = account, detail.CheckedAt, detail.RecheckAt,
                grant = detail.Grants.Single(), detail.ActionList });
        }

        // A page can end on an ineligible candidate. Never expose its ID, or
        // accept a cursor minted for a different owner or linked identity.
        var protector = ctx.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Korat.OrganizationSharing.EmployeeGrantPage.v1");
        var prefix = $"{account:N}/{caller.LoginId:N}/";
        Guid? after = null;
        if (query.TryGetValue("after", out var cursor))
        {
            if (query.Count != 2 || cursor.ToString().Length is 0 or > 512) return Results.BadRequest();
            try
            {
                var value = protector.Unprotect(cursor.ToString());
                if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(value.AsSpan(prefix.Length), "N", out var position) || position == Guid.Empty)
                    return Results.BadRequest();
                after = position;
            }
            catch (CryptographicException) { return Results.BadRequest(); }
        }
        else if (query.Count != 1) return Results.BadRequest();

        var page = await publications.ReviewEmployeeGrantsAsync(caller, after, null, null, ct);
        return Results.Ok(new
        {
            accountId = account, page.CheckedAt, page.RecheckAt, page.Grants,
            next = page.After is { } last ? protector.Protect(prefix + last.ToString("N")) : null
        });
    }
}
