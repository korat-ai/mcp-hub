using System.Security.Cryptography;
using System.Text.Json;

namespace Korat.Cloud.Web.Downloads;

internal static class VerifiedDownloadEndpoints
{
    public const string RoutePrefix = "/downloads/v1";
    public const string SdkRoutePrefix = "/downloads/sdk/v1";
    private const string BinaryContentType = "application/octet-stream";

    public static bool IsDownloadPath(PathString path) =>
        path.StartsWithSegments(RoutePrefix) || path.StartsWithSegments(SdkRoutePrefix);

    public static async Task MapVerifiedDownloadEndpointsAsync(this WebApplication app, TimeProvider clock)
    {
        var cli = await TryLoadCatalogAsync(app, clock, "Korat:Downloads", VerifiedDownloadCatalog.LoadAsync);
        if (cli is not null)
        {
            var routes = MapCatalogRoutes(app, clock, RoutePrefix, cli);
            routes.MapGet("/artifacts/{version}/{platform}", (string version, string platform) =>
                ArtifactResult(cli, version, platform));
        }

        var sdkCatalog = await TryLoadCatalogAsync(app, clock, "Korat:Downloads:Sdks", VerifiedDownloadCatalog.LoadSdksAsync);
        if (sdkCatalog is not null)
        {
            var routes = MapCatalogRoutes(app, clock, SdkRoutePrefix, sdkCatalog);
            routes.MapGet("/artifacts/{sdk}/{version}", (string sdk, string version) =>
                ArtifactResult(sdkCatalog, version, sdk));
        }
    }

    private static async Task<VerifiedDownloadCatalog?> TryLoadCatalogAsync(WebApplication app, TimeProvider clock,
        string configurationSection, Func<string, string, DateTimeOffset, Task<VerifiedDownloadCatalog>> loadCatalog)
    {
        var directory = app.Configuration[configurationSection + ":Directory"];
        var publicKey = app.Configuration[configurationSection + ":TrustedPublicKey"];
        if (string.IsNullOrWhiteSpace(directory) && string.IsNullOrWhiteSpace(publicKey))
            return null;

        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)
                || string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidDataException("Expected an absolute staging directory and a trusted public key.");

            directory = Path.GetFullPath(directory);
            if (app.Environment.WebRootPath is { } webRoot
                && IsInsideDirectory(directory, Path.GetFullPath(webRoot)))
                throw new InvalidDataException("The staging directory must be outside the static web root.");

            return await loadCatalog(directory, publicKey, clock.GetUtcNow());
        }
        catch (InvalidDataException ex)
        {
            app.Logger.LogWarning("The verified download catalog ({Catalog}) was rejected. {Reason}",
                configurationSection, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or CryptographicException or JsonException or ArgumentException)
        {
            // Keep the Hub available and avoid logging paths, key contents, or manifest data.
            app.Logger.LogWarning("The verified download catalog ({Catalog}) was rejected ({ErrorType}). Download routes are unavailable.",
                configurationSection, ex.GetType().Name);
            return null;
        }
    }

    private static RouteGroupBuilder MapCatalogRoutes(WebApplication app, TimeProvider clock,
        string routePrefix, VerifiedDownloadCatalog catalog)
    {
        var routes = app.MapGroup(routePrefix);
        routes.AddEndpointFilter(async (context, next) =>
        {
            var headers = context.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            if (clock.GetUtcNow() >= catalog.ExpiresAt)
                return Results.NotFound();
            return await next(context);
        });
        // The signature can come from another replica during a rollout. Bind it to this snapshot.
        var signatureHashHeader = routePrefix == SdkRoutePrefix
            ? "Korat-SDK-Signature-SHA256"
            : "Korat-CLI-Signature-SHA256";
        var signatureHash = Convert.ToHexStringLower(SHA256.HashData(catalog.Signature.Span));
        routes.MapGet("/manifest.json", (HttpResponse response) =>
        {
            response.Headers[signatureHashHeader] = signatureHash;
            return Results.Bytes(catalog.Manifest, "application/json");
        });
        routes.MapGet("/manifest.sig", () => Results.Bytes(catalog.Signature, BinaryContentType));
        return routes;
    }

    private static IResult ArtifactResult(VerifiedDownloadCatalog catalog, string version, string target) =>
        catalog.Find(version, target) is { } artifact
            ? Results.Bytes(artifact.Bytes, BinaryContentType, artifact.FileName)
            : Results.NotFound();

    private static bool IsInsideDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
