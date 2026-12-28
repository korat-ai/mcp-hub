using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Security;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;

namespace Korat.Cloud.Web.Spaces;

internal sealed record CatalogSpaceSnapshot(IReadOnlyList<McpServer> Servers, IReadOnlyList<Node> Nodes);

internal interface ICatalogSpaceReader
{
    Task<CatalogSpaceSnapshot> ReadAsync(SpaceId spaceId, CancellationToken ct);
}

internal sealed class CatalogSpaceReader(IClusterClient cluster) : ICatalogSpaceReader
{
    public async Task<CatalogSpaceSnapshot> ReadAsync(SpaceId spaceId, CancellationToken ct)
    {
        var space = cluster.GetGrain<ISpaceGrain>(spaceId.Value);
        var servers = space.ListMcpServersAsync();
        var nodes = space.ListNodesAsync();
        await Task.WhenAll(servers, nodes).WaitAsync(ct);
        return new(await servers, await nodes);
    }
}

// A catalog entry describes one next action. Neither list conveys a grant.
// The owner receives the default Space ID for client setup. An employee
// receives only the approved summary, never an owner connection target.
internal sealed record OwnedServiceDto(string Id, string Name, string Mode, string Action);
internal sealed record OwnedCatalogDto(string SpaceId, string SpaceName, OwnedServiceDto[] Services);
internal sealed record SharedCatalogDto(string Status, List<PublicationItemDto> Services);
internal sealed record PersonalCatalogDto(Guid AccountId, OwnedCatalogDto Owned, SharedCatalogDto Shared);

internal static class PersonalCatalogEndpoints
{
    public static void MapPersonalCatalog(this WebApplication app, bool sharingEnabled)
    {
        app.MapGet("/api/catalog", (HttpContext context, SpaceResolver spaces,
                ICatalogSpaceReader reader, CancellationToken ct) =>
                ReadAsync(context, spaces, reader, sharingEnabled, ct))
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "private, no-store";
                return await next(context);
            })
            .RequireSpaceOwner()
            .RequireRateLimiting(RateLimiterRegistration.OwnerManagementPolicy);
    }

    private static async Task<IResult> ReadAsync(HttpContext ctx, SpaceResolver spaces, ICatalogSpaceReader reader,
        bool sharingEnabled, CancellationToken ct)
    {
        var account = (UserId)ctx.Items[KoratHttpContextItems.UserIdKey]!;
        var target = await spaces.ResolveDefaultSpaceAsync(account, ct);
        if (target is not { } current)
            return Results.Json(new { error = "no_default_space" }, statusCode: StatusCodes.Status403Forbidden);

        var snapshot = await reader.ReadAsync(current.SpaceId, ct);
        var shared = new SharedCatalogDto("disabled", []);
        if (sharingEnabled)
        {
            shared = new("signIn", []);
            // The additional organization proof is only for the same browser
            // session. Never combine a bearer identity and a cookie identity.
            if (!ctx.Request.Headers.ContainsKey("Authorization"))
            {
                var proof = await ctx.RequestServices.GetRequiredService<OrganizationSsoProof>().ResolveAsync(ctx, ct);
                if (proof is not null)
                {
                    if (proof.Identity.User != account) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    try
                    {
                        var listings = await ctx.RequestServices.GetRequiredService<OrganizationPublications>()
                            .CatalogAsync(proof, ct);
                        shared = new("ready", listings);
                    }
                    catch (SharingRejected)
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                }
            }
        }

        // Keep setup bound to the original account even if the default changed
        // while the grain or the organization database was responding.
        if (await spaces.ResolveDefaultSpaceIdAsync(account, ct) != current.SpaceId)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(new PersonalCatalogDto(account.Value,
            new(current.SpaceId.Value, string.IsNullOrWhiteSpace(current.DisplayName) ? "Personal Space" : current.DisplayName,
                Project(current.SpaceId, snapshot)), shared));
    }

    internal static OwnedServiceDto[] Project(SpaceId space, CatalogSpaceSnapshot snapshot)
    {
        var live = snapshot.Nodes
            .Where(n => n.SpaceId == space && n.Kind == NodeKind.Publisher &&
                NodePresenceRules.EffectiveStatus(n) == NodeStatus.Online && NodeId.IsWellFormed(n.Id.Value))
            .Select(n => n.Id).ToHashSet();

        // Setup connects a client to the hub's own endpoint, which has no encrypted-only servers.
        return snapshot.Servers.Where(s => s.SpaceId == space && s.IsAsserted && !s.EncryptedOnly &&
                s.Status == McpServerStatus.Published && !string.IsNullOrWhiteSpace(s.Id.Value) &&
                !string.IsNullOrWhiteSpace(s.DisplayName) && s.Transport is "Stdio" or McpServerTransports.HttpCloud)
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Id.Value, StringComparer.Ordinal)
            .Select(s => McpServerTransports.IsHttpCloud(s.Transport)
                ? new OwnedServiceDto(s.Id.Value, s.DisplayName, "http", "setup")
                : new OwnedServiceDto(s.Id.Value, s.DisplayName, "local",
                    live.Contains(s.PublisherNodeId) ? "setup" : "offline"))
            .ToArray();
    }
}
