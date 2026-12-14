using System.Security.Cryptography;
using System.Text.Json;

namespace Korat.Cloud.Web.Downloads;

internal static class VerifiedDownloadEndpoints
{
    public const string RoutePrefix = "/downloads/v1";
    private const string BinaryContentType = "application/octet-stream";

    public static async Task MapVerifiedDownloadEndpointsAsync(this WebApplication app, TimeProvider clock)
    {
        var directory = app.Configuration["Korat:Downloads:Directory"];
        var publicKey = app.Configuration["Korat:Downloads:TrustedPublicKey"];
        if (string.IsNullOrWhiteSpace(directory) && string.IsNullOrWhiteSpace(publicKey))
            return;

        VerifiedDownloadCatalog catalog;
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)
                || string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidDataException("Expected an absolute staging directory and a trusted public key.");

            directory = Path.GetFullPath(directory);
            if (app.Environment.WebRootPath is { } webRoot
                && IsInsideDirectory(directory, Path.GetFullPath(webRoot)))
                throw new InvalidDataException("The staging directory must be outside the static web root.");

            catalog = await VerifiedDownloadCatalog.LoadAsync(directory, publicKey, clock.GetUtcNow());
        }
        catch (InvalidDataException ex)
        {
            app.Logger.LogWarning("The verified download catalog was rejected. {Reason}", ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or CryptographicException or JsonException or ArgumentException)
        {
            // Keep the Hub available and avoid logging paths, key contents, or manifest data.
            app.Logger.LogWarning("The verified download catalog was rejected ({ErrorType}). Download routes are unavailable.",
                ex.GetType().Name);
            return;
        }

        var routes = app.MapGroup(RoutePrefix);
        routes.AddEndpointFilter(async (context, next) =>
        {
            var headers = context.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            if (clock.GetUtcNow() >= catalog.ExpiresAt)
                return Results.NotFound();
            return await next(context);
        });
        routes.MapGet("/manifest.json", () => Results.Bytes(catalog.Manifest, "application/json"));
        routes.MapGet("/manifest.sig", () => Results.Bytes(catalog.Signature, BinaryContentType));
        routes.MapGet("/artifacts/{version}/{platform}", (string version, string platform) =>
            catalog.Find(version, platform) is { } artifact
                ? Results.Bytes(artifact.Bytes, BinaryContentType, artifact.FileName)
                : Results.NotFound());
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
