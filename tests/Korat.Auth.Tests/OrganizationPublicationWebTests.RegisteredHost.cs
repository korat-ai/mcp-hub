using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Korat.Cloud.Gateways;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenIddict.Server;
using Orleans;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // The hosts share the temporary certificate, browser protection, issuer, clock,
    // registered client, database and coverage setting. Only two enable employee entry.
    private static Task WithRegisteredEntryAsync(Func<WebApplication, WebApplication, WebApplication, ReviewClock, Task> run,
        bool dcr = true, IClusterClient? readerCluster = null, bool memberHttpCoverage = false,
        IInterceptor? readerObserver = null, Action<WebApplication>? beforeReaderEntry = null) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var writer = await start(true);
            await using var reader = await start(true, readerCluster, readerObserver, beforeReaderEntry);
            await using var closed = await start(false);
            await run(writer, reader, closed, clock);
            AssertNoClusterCalls(writer);
            AssertNoClusterCalls(closed);
            if (readerCluster is null) AssertNoClusterCalls(reader);
        }, dcr, memberHttpCoverage);

    private delegate Task<WebApplication> StartRegisteredHost(bool multiServiceFixture = false,
        IClusterClient? cluster = null, IInterceptor? observer = null, Action<WebApplication>? beforeEntry = null,
        Action<IConfiguration>? pilot = null, SessionRoutingTable? recoveryTable = null);

    private static Task WithRegisteredDeploymentAsync(Func<StartRegisteredHost, ReviewClock, Task> run,
        bool dcr = true, bool memberHttpCoverage = false, bool useHttps = false,
        Action<IConfiguration>? configureStartup = null, bool maintenance = false, bool budget = false,
        bool capacity = false, Action<IServiceCollection>? configureServices = null, bool useSpaceSharingGrain = false) =>
        WithFreshDatabaseAsync(async connection =>
        {
            // Both registered hosts belong to this disposable installation only.
            if (budget && !maintenance) throw new ArgumentException("A budget requires an isolated maintenance fixture.");
            if (capacity && !budget) throw new ArgumentException("Observation slots require the disposable budget fixture.");
            await using var maintenanceGate = maintenance
                ? new MemberToolMaintenanceGate(Guid.NewGuid(), budget, capacity ? Guid.NewGuid() : null)
                : null;
            await using var maintenancePool = maintenance
                ? CreateMaintenancePool(connection, "employee-recorder") : null;
            using var rsa = RSA.Create(2048);
            var clock = new ReviewClock();
            using var cert = EntryCertificate(rsa, clock.Now);
            using var listener = useHttps ? new PilotWebListener() : null;
            var keys = useHttps ? null : new EphemeralDataProtectionProvider();
            var keyDirectory = useHttps ? Directory.CreateTempSubdirectory("pilot-web-") : null;

            async Task<WebApplication> StartHostAsync(bool multiServiceFixture, IClusterClient? cluster,
                IInterceptor? observer, Action<WebApplication>? beforeEntry, Action<IConfiguration>? pilot,
                SessionRoutingTable? recoveryTable)
            {
                Assert.False(multiServiceFixture && pilot != null);
                var builder = EntryBuilder(listener);
                configureStartup?.Invoke(builder.Configuration);
                builder.Configuration["Korat:Cloud:SpaceMcpDcr:Enabled"] = dcr.ToString();
                builder.Configuration["Organizations:MemberHttpCoverageEnabled"] = memberHttpCoverage.ToString();
                pilot?.Invoke(builder.Configuration);
                var services = builder.Services;
                if (keyDirectory != null)
                    services.AddDataProtection().PersistKeysToFileSystem(keyDirectory).SetApplicationName("Korat.Cloud");
                else
                {
                    services.AddDataProtection().UseEphemeralDataProtectionProvider();
                    services.AddSingleton<IDataProtectionProvider>(keys!);
                }
                services.AddSingleton<TimeProvider>(clock);
                if (maintenanceGate is not null)
                {
                    services.AddSingleton(maintenanceGate);
                    services.AddSingleton<MemberToolRetirement>();
                }
                services.AddDbContextFactory<KoratDbContext>(o =>
                {
                    if (maintenancePool is null) o.UseNpgsql(connection);
                    else o.UseNpgsql(maintenancePool);
                    if (observer is not null) o.AddInterceptors(observer);
                });
                services.AddHttpContextAccessor();
                services.AddSingleton<IAuditLog, AuditLogger>();
                services.AddScoped<IEmailChangeService, EmailChangeService>();
                services.AddSingleton(cluster ?? DispatchProxy.Create<IClusterClient, EntryClusterBoundary>());
                SpaceMcpTelemetry.AddCloudTelemetry(services, builder.Configuration);
                var entry = multiServiceFixture
                    ? SpaceWebEntry.Register(builder, useInMemoryStore: false, cert, enableMemberEntry: true)
                    : SpaceWebEntry.Register(builder, useInMemoryStore: false, cert);
                if (recoveryTable is not null)
                {
                    Assert.NotNull(cluster);
                    services.AddSingleton(recoveryTable);
                    services.AddSingleton<SessionTerminator>();
                    MemberInvalidationService.Register(services, builder.Configuration);
                }
                OrganizationSsoHost.UseSyntheticProvider(builder);
                if (!useSpaceSharingGrain) services.AddLocalBindingFixture();
                services.Configure<OpenIddictServerOptions>(o => o.TimeProvider = clock);
                configureServices?.Invoke(services);

                var app = builder.Build();
                try
                {
                    _ = app.Services.GetRequiredService<ISsoTokenValidator>();
                    await using (var db = Database(app)) await db.Database.MigrateAsync();
                    await SpaceWebEntry.CheckPilotAsync(app.Services, persistentKeys: true, CancellationToken.None);
                    await SpaceMcpOAuthClientSeeder.SeedAsync(app.Services, app.Logger, CancellationToken.None);
                    beforeEntry?.Invoke(app);
                    SpaceWebEntry.UseAuthorizationPipeline(app);
                    entry.Map(app);
                    app.MapGet("/test/csrf", (HttpContext context, IAntiforgery csrf) =>
                        Results.Text(csrf.GetAndStoreTokens(context).RequestToken!));
                    await app.StartAsync();
                    AssertRegistration(app, multiServiceFixture || pilot != null, dcr);
                    return app;
                }
                catch
                {
                    await app.DisposeAsync();
                    throw;
                }
            }

            try { await run(StartHostAsync, clock); }
            finally { keyDirectory?.Delete(recursive: true); }
        });

    private static NpgsqlDataSource CreateMaintenancePool(string connection, string name) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection)
        {
            Pooling = true, MaxPoolSize = 8, ApplicationName = name
        }.ConnectionString);

    private static void AssertNoClusterCalls(WebApplication host) =>
        Assert.Equal(0, ((EntryClusterBoundary)host.Services.GetRequiredService<IClusterClient>()).Calls);

    private static X509Certificate2 EntryCertificate(RSA rsa, DateTimeOffset now) =>
        new CertificateRequest("CN=hub.example.test", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

    private static WebApplicationBuilder EntryBuilder(PilotWebListener? listener = null)
    {
        var builder = OrganizationSsoHost.CreateProviderBuilder("Production", listener);
        var config = builder.Configuration;
        config["Sso:ClientId"] = OrganizationSsoHost.ClientId;
        config["Sso:ClientSecret"] = "synthetic";
        config["Sso:AllowedClients:0"] = OrganizationSsoHost.ClientId;
        config["Korat:Cli:PublicOrigin"] = ConsentOrigin;
        config[MemberConsentWorkflow.EnabledKey] = "true";
        config[MemberConsentWorkflow.RequestsEnabledKey] = "true";
        config["Korat:Cloud:SpaceMcpOAuth:ClientId"] = ConsentClientId;
        config["Korat:Cloud:SpaceMcpOAuth:DisplayName"] = "Synthetic editor";
        config["Korat:Cloud:SpaceMcpOAuth:RedirectUris:0"] = ConsentCallback;
        return builder;
    }

    private static void AssertRegistration(WebApplication app, bool enabled, bool dcr)
    {
        using var scope = app.Services.CreateScope();
        var provider = scope.ServiceProvider;
        Assert.IsType<PolymorphicAuthResolver>(provider.GetRequiredService<IAuthResolver>());
        var server = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;
        Assert.Equal(new Uri(ConsentOrigin), server.Issuer);
        Assert.True(server.UseReferenceAccessTokens && server.UseReferenceRefreshTokens);
        Assert.Equal(TimeSpan.Zero, server.RefreshTokenReuseLeeway);
        Assert.Equal(dcr || enabled ? 1 : 0, server.Handlers.Count(h => h == RefreshTokenReuseDetector.Descriptor));
        Assert.Equal(enabled ? 1 : 0, server.Handlers.Count(h => h == MemberAuthorizationIssuer.CommitDescriptor));
        Assert.Equal(enabled ? 1 : 0, server.Handlers.Count(h => h == MemberTokenExchange.WriteDescriptor));
        Assert.Equal(enabled, provider.GetService<MemberAuthorizationIssuer>() is not null);
        Assert.Equal(enabled, provider.GetService<IMemberServicePolicy>() is MemberServicePolicy);
        Assert.Equal(enabled, provider.GetService<IMemberSessionAuthority>() is MemberSessionAuthority);
    }

    public class EntryClusterBoundary : NoCluster
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Interlocked.Increment(ref _calls);
            return base.Invoke(targetMethod, args);
        }
    }

    // A GET without a session never reaches a backend. Admission runs before
    // content negotiation. Both responses must change with Accept only for
    // admitted credentials. A missing route or a generic 400 cannot satisfy this.
    private static async Task AssertEntryStatusAsync(WebApplication host, string? access, HttpStatusCode expected,
        string? spaceId = null)
    {
        var path = spaceId is null ? "/mcp" : "/mcp/" + spaceId;
        var pattern = spaceId is null ? "/mcp" : "/mcp/{spaceSeg}";
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var route = Assert.Single(routes, e => e.RoutePattern.RawText == pattern &&
            e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("GET"));
        Assert.Equal(RateLimiterRegistration.InferencePreAuthPolicy,
            route.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
        using var client = CreateRenewalClient(host);
        foreach (var stream in new[] { true, false })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
            if (access != null) request.Headers.Authorization = new("Bearer", access);
            using var response = await client.SendAsync(request);
            Assert.Equal(!stream && expected == BadRequest ? MethodNotAllowed : expected, response.StatusCode);
            if (expected == Unauthorized)
                Assert.Equal($"Bearer resource_metadata=\"{ConsentOrigin}/.well-known/oauth-protected-resource{path}\"",
                    Assert.Single(response.Headers.WwwAuthenticate).ToString());
            else
                Assert.Empty(response.Headers.WwwAuthenticate);
            Assert.False(response.Headers.Contains("Mcp-Session-Id"));
        }
    }
}
