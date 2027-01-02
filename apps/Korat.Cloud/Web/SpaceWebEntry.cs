using System.Security.Cryptography.X509Certificates;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web;

// The normal host only registers employee issuance for an explicitly
// configured service and application. Approval by itself gives no access.
internal sealed class SpaceWebEntry
{
    private readonly bool _canShare;

    internal bool TrustForwardedIp { get; }

    private SpaceWebEntry(bool canShare, bool trustForwardedIp)
    {
        _canShare = canShare;
        TrustForwardedIp = trustForwardedIp;
    }

    internal static SpaceWebEntry Register(WebApplicationBuilder builder, bool useInMemoryStore,
        X509Certificate2? signingCert)
    {
        var client = ClientOptions(builder);
        var pilot = MemberEntryPilot.Read(builder, client);
        if (pilot != null) builder.Services.AddSingleton(pilot);
        return Register(builder, useInMemoryStore, signingCert, pilot != null, client);
    }

    private static SpaceMcpOAuthOptions ClientOptions(WebApplicationBuilder builder) =>
        builder.Configuration.GetSection("Korat:Cloud:SpaceMcpOAuth").Get<SpaceMcpOAuthOptions>() ?? new();

    // Lower-level composition is also exercised by multi-service protocol fixtures.
    internal static SpaceWebEntry Register(WebApplicationBuilder builder, bool useInMemoryStore,
        X509Certificate2? signingCert, bool enableMemberEntry, SpaceMcpOAuthOptions? client = null)
    {
        var ssoRegistered = builder.AddBrowserSignIn();
        var canShare = !useInMemoryStore && ssoRegistered;
        var settings = builder.Configuration;
        if (enableMemberEntry && (!canShare || !OrganizationSsoProof.Configured(settings)
            || !settings.GetValue<bool>(MemberConsentWorkflow.EnabledKey)
            || !settings.GetValue<bool>(MemberConsentWorkflow.RequestsEnabledKey)
            || signingCert is null
            || !Uri.TryCreate(settings["Korat:Cli:PublicOrigin"], UriKind.Absolute, out var origin)
            || origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0
            || origin.PathAndQuery != "/" || origin.Fragment.Length != 0))
            throw new InvalidOperationException("Employee entry requires persistent storage, SSO, consent, requests and a signed HTTPS issuer.");

        builder.AddSpaceAuthorization(useInMemoryStore, signingCert, enableMemberEntry);
        // Review of retained lists and recording new lists have independent lifetimes.
        builder.Services.AddSingleton(MemberToolReviewLimits.Read(settings));
        // Capture owner-review evidence only on explicitly enabled employee
        // installations. Observation never changes a service grant.
        if (enableMemberEntry && settings.GetValue<bool>("Organizations:MemberToolObservationsEnabled"))
        {
            builder.Services.AddSingleton<Korat.Cloud.Mcp.Space.MemberToolObserver>();
            builder.Services.AddSingleton<Korat.Cloud.Mcp.Space.MemberToolStreams>();
        }
        // This switch marks only new admissions, after a coordinated rollout.
        // It cannot turn on employee entry or exempt already covered sessions.
        builder.Services.AddSingleton(new MemberHttpCoverage(enableMemberEntry &&
            settings.GetValue<bool>("Organizations:MemberHttpCoverageEnabled")));
        builder.Services.AddBrowserAuthorizationProtection();
        builder.Services.Configure<CliOptions>(
            builder.Configuration.GetSection(CliOptions.SectionName));

        builder.Services.AddSingleton<IMetadataRepository, EfMetadataRepository>();

        // Auth services (Tasks 4-8 implementations + Task 14 canonical handler + Task 9 security utils).
        builder.Services.AddScoped<IUserProvisioningService, UserProvisioningService>();
        builder.Services.AddScoped<ISessionService, SessionService>();
        builder.Services.AddScoped<ICliTokenService, CliTokenService>();
        // Проверка токенов, выданных провайдером входа. Singleton: держит кеш ключей JWKS и
        // обновляет его сам, поэтому создавать его на запрос значило бы ходить за документом
        // обнаружения на каждое обращение.
        builder.Services.AddSingleton<ISsoTokenValidator, SsoTokenValidator>();
        // Связь «субъект SSO → человек здесь». Scoped: ходит в базу через KoratDbContext.
        builder.Services.AddScoped<ISsoIdentityResolver, SsoIdentityResolver>();
        builder.Services.AddSingleton<IPendingLinkService, PendingLinkService>();
        if (canShare && OrganizationSsoProof.Configured(settings))
            builder.Services.AddScoped<WorkAppReturn>();
        builder.Services.AddSingleton<IOAuthStateProtector, OAuthStateProtector>();
        builder.Services.AddScoped<CanonicalSigninHandler>();
        builder.Services.AddScoped<OrganizationSsoProof>();
        builder.Services.AddScoped<EfOrganizationSharing>();
        builder.Services.AddSpaceBindingCommands();
        builder.Services.AddMemberAccessCommands();
        builder.Services.AddMemberRequestCommands();
        builder.Services.AddPublicationCommands();
        builder.Services.AddMemberConsentCommands();
        builder.Services.AddScoped<OrganizationPublications>();
        builder.Services.AddScoped<MemberConsentWorkflow>();
        builder.Services.AddScoped<IAuthResolver, PolymorphicAuthResolver>();
        // G3: maps identity-resolved UserId to the user's default SpaceId (design §3.3).
        builder.Services.AddScoped<SpaceResolver>();
        builder.Services.AddScoped<ICatalogSpaceReader, CatalogSpaceReader>();
        builder.Services.AddScoped<SpaceSlugService>();

        // SpaceMcpOptions binds "Korat:Cloud:SpaceMcp:AllowedOrigins" (Origin allow-list, S3) as a plain
        // singleton record rather than a full IOptions<T> ceremony.
        builder.Services.AddSingleton(
            builder.Configuration.GetSection("Korat:Cloud:SpaceMcp").Get<SpaceMcpOptions>()
                ?? new SpaceMcpOptions());
        // The Streamable-HTTP responder (POST/GET/DELETE /mcp/{spaceSeg}). Scoped: it depends on the
        // same scoped SpaceSlugService/ICliTokenService per-request lifetime.
        builder.Services.AddScoped<SpaceMcpDispatcher>();
        // The pre-registered MCP OAuth client config. Same plain-singleton binding style as above.
        builder.Services.AddSingleton<SpaceMcpOAuthOptions>(client ?? ClientOptions(builder));

        // The limiter needs the trusted proxy decision and DCR bounds at registration
        // time. As in Program, later changes do not affect these startup limits.
        var trustForwardedIp = builder.Services.AddKoratForwardedHeaders(settings);
        var dcr = settings.GetSection("Korat:Cloud:SpaceMcpDcr").Get<SpaceMcpDcrOptions>() ?? new();
        builder.Services.AddKoratRateLimiting(trustForwardedIp, builder.Environment.IsEnvironment("Testing"),
            dcr.RegisterRateLimitPerMinute, dcr.RegisterSubnetRateLimitPerMinute);
        return new SpaceWebEntry(canShare, trustForwardedIp);
    }

    internal static async Task CheckPilotAsync(IServiceProvider services, bool persistentKeys, CancellationToken ct)
    {
        if (services.GetService<MemberEntryPilot>() == null) return;
        if (!persistentKeys || !services.GetRequiredService<MemberHttpCoverage>().Enabled)
            throw new InvalidOperationException("Employee pilot requires persistent browser keys and session history.");

        var factory = services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var applied = await db.Database.GetAppliedMigrationsAsync(ct);
        if (!db.Database.GetMigrations().SequenceEqual(applied, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee pilot requires the matching database migration history.");
    }

    internal static void UseAuthorizationPipeline(WebApplication app)
    {
        app.UseAuthentication();
        app.UseAntiforgery();
        app.UseRateLimiter();
    }

    internal void Map(WebApplication app)
    {
        var sharingEnabled = _canShare && OrganizationSsoProof.Configured(app.Configuration);
        app.MapSigninInitiationEndpoints();
        // A signed-out browser only needs to know whether this installation offers work sign-in.
        app.MapGet("/api/auth/signin-options", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(new { workSignIn = sharingEnabled && OrganizationSsoProof.Configured(app.Configuration) });
        }).RequireRateLimiting(RateLimiterRegistration.AuthMePolicy);
        if (sharingEnabled) app.MapOrganizationSharing();
        app.MapPersonalCatalog(sharingEnabled);
        app.MapSpaceMcpEndpoints();
        app.MapKoratAuthorizeEndpoints(sharingEnabled);
    }
}
