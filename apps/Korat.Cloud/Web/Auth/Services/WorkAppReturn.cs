using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Auth.Security;
using Korat.Domain.Auth;
using Korat.GrainInterfaces;
using Microsoft.AspNetCore.DataProtection;
using Orleans;

namespace Korat.Cloud.Web.Auth.Services;

/// <summary>
/// Navigation only. An interrupted work sign-in can outlive a web request and arrive
/// on a different replica. No provider ticket, user session or app grant is stored here.
/// </summary>
internal sealed class WorkAppReturn(
    IClusterClient cluster, IDataProtectionProvider protection, IConfiguration settings,
    TimeProvider time, ILogger<WorkAppReturn> logger)
{
    private const string StartCookie = "__Host-korat-work-app-start";
    private static readonly TimeSpan StartLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(3);

    private static bool AppRequest(string destination) =>
        destination.StartsWith("/connect/authorize?", StringComparison.Ordinal)
        && !destination.Contains('#') && IsSafeReturnUrl.Check(destination);

    // Both the web replicas and the Orleans nodes can change between requests.
    // Protect the destination before leaving the web host, even on a local silo.
    private IDataProtector ForAttempt(Guid id) =>
        protection.CreateProtector("Korat.Auth.WorkAppReturn.v1", id.ToString("N"));

    // Only the initial, validated GET issues a navigation receipt. Store neither
    // the query nor a client identifier in it. This grants no access to the app.
    private ITimeLimitedDataProtector ForStart(string destination) =>
        protection.CreateProtector("Korat.Auth.WorkAppStart.v1",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(destination))))
            .ToTimeLimitedDataProtector();

    internal void RecordStart(HttpContext context)
    {
        var destination = context.Request.Path + context.Request.QueryString;
        if (!AppRequest(destination) || !OrganizationSsoProof.Configured(settings)) return;
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Cookies.Append(StartCookie, ForStart(destination).Protect("GET", StartLifetime),
            new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = StartLifetime
            });
    }

    private bool StartedHere(HttpContext context, string destination)
    {
        if (!context.Request.Cookies.TryGetValue(StartCookie, out var receipt)
            || receipt.Length > 512) return false;
        try
        {
            return ForStart(destination).Unprotect(receipt) == "GET";
        }
        catch (CryptographicException)
        {
            // Another tab started a different app or the receipt expired.
            return false;
        }
    }

    internal async Task<PendingLink> PrepareAsync(HttpContext context, PendingLink link, string destination, CancellationToken ct)
    {
        if (link.Provider != LoginProvider.KoratSso || !OrganizationSsoProof.Configured(settings)
            || !AppRequest(destination)) return link;

        var attempt = Guid.NewGuid();
        if (!StartedHere(context, destination)) return link with { WorkAppAttempt = attempt };
        var stored = await TryAsync(() => cluster.GetGrain<IWorkAppReturnGrain>(attempt)
            .RememberAsync(ForAttempt(attempt).Protect(destination), link.ExpiresAt), false, ct);
        // Even when the service is unavailable, retain the tab correlation.
        // Never reuse an occupied slot. The UI can ask the user to restart from the app.
        return link with { WorkAppAttempt = stored ? attempt : Guid.NewGuid() };
    }

    internal Task<string?> TakeAsync(Guid attempt, DateTimeOffset expiresAt, CancellationToken ct) =>
        TryAsync<string?>(async () =>
        {
            var value = await cluster.GetGrain<IWorkAppReturnGrain>(attempt).TakeAsync();
            if (value is null || time.GetUtcNow() >= expiresAt || !OrganizationSsoProof.Configured(settings)) return null;
            var destination = ForAttempt(attempt).Unprotect(value);
            return AppRequest(destination) ? destination : null;
        }, null, ct);

    internal Task ForgetAsync(Guid attempt, CancellationToken ct) =>
        TryAsync(async () =>
        {
            await cluster.GetGrain<IWorkAppReturnGrain>(attempt).ForgetAsync();
            return true;
        }, false, ct);

    private async Task<T> TryAsync<T>(Func<Task<T>> action, T fallback, CancellationToken ct)
    {
        try
        {
            return await action().WaitAsync(WaitLimit, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A missing return destination must never undo a successful link.
            // Do not include the original query or exception details in telemetry.
            logger.LogWarning("Work sign-in could not resume the original app request.");
            return fallback;
        }
    }
}
