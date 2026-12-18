using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Orleans;
using Microsoft.AspNetCore.Antiforgery;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Security;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Downloads;
using Korat.Cloud.Web.Spaces;
using Korat.Cloud.Web.Mcp;
using Korat.Cloud.Web.Meta;
using Korat.Cloud.Web.Oauth;
using Microsoft.AspNetCore.DataProtection;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Orleans.Serialization;
using NATS.Client.Core;
using Korat.Cloud.Observability;
using Korat.Cloud.Push;

var builder = WebApplication.CreateBuilder(args);
var isTesting = builder.Environment.IsEnvironment("Testing");
var migrateOnly = args.Contains("migrate");
// A migration command always uses the relational provider, including in an isolated test.
// Otherwise a successful test-environment migration would leave the application DB empty.
var useInMemoryStore = isTesting && !migrateOnly;

// ── Error tracking ─────────────────────────────────────────────────────────
// Sentry / GlitchTip integration. DSN-gated: when SENTRY_DSN is unset or empty
// the SDK is a complete no-op — local dev and CI stay silent. Never hardcode DSN.
//
// Release: reuse the same KORAT_GIT_SHA / AssemblyInformationalVersion logic that
// /api/version uses. Environment: SENTRY_ENVIRONMENT env (explicit) falling back to
// ASPNETCORE_ENVIRONMENT. ILogger errors become Sentry events via MinimumEventLevel.
// BeforeSend scrubs auth headers and secrets before any event leaves the process.
// Tracing is disabled (TracesSampleRate = 0) — errors only.
{
    static string? Env(string key) => Environment.GetEnvironmentVariable(key);

    // Derive the same release identifier as /api/version.
    var sentryRelease = Env("KORAT_GIT_SHA");
    if (string.IsNullOrWhiteSpace(sentryRelease))
    {
        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (informational is not null && informational.Contains('+'))
            sentryRelease = informational.Split('+', 2)[1];
    }

    var sentryEnvironment = Env("SENTRY_ENVIRONMENT")
        ?? builder.Configuration["SENTRY_ENVIRONMENT"]
        ?? builder.Environment.EnvironmentName;

    builder.WebHost.UseSentry(o =>
    {
        // DSN from env / config only — never hardcoded. SDK no-ops when empty.
        o.Dsn = Env("SENTRY_DSN") ?? builder.Configuration["SENTRY_DSN"] ?? string.Empty;

        o.Release = sentryRelease;
        o.Environment = sentryEnvironment;

        // ILogger errors → Sentry events. Captures Orleans grain faults and gRPC
        // NodeGatewayService errors that surface through the logging pipeline.
        o.MinimumEventLevel = Microsoft.Extensions.Logging.LogLevel.Error;

        // No tracing / performance (GlitchTip errors-only).
        o.TracesSampleRate = 0;

        // Do not attach user email, username, IP, or other PII.
        o.SendDefaultPii = false;

        // Also suppress server name (instance identity).
        o.ServerName = null;

        // Scrub secrets/PII from every outgoing event before it leaves the process:
        // auth headers, bearer/invite/magic-link tokens, DSNs, connection-string
        // passwords, and emails — from request data AND message/exception/breadcrumb
        // text (multi-tenant: an exception message can carry another user's email).
        // Extracted to the statically-testable SentryScrub.
        o.SetBeforeSend((@event, _) => Korat.Cloud.Observability.SentryScrub.ScrubEvent(@event));
        o.SetBeforeBreadcrumb(Korat.Cloud.Observability.SentryScrub.ScrubBreadcrumb);
    });
}

// ── Horizontal scaling backplane (010-drop-redis-to-postgres) ───────────────
// Multi-instance behaviour is gated on ONE fact: can the host tell us an address that
// peers can dial? That address is what a silo writes into the membership table, so without
// it a second instance is unreachable and "clustering" would be a claim with nothing behind
// it. Hence the gate is the address itself, not the name of the hosting provider.
//
//   Fly        → FLY_PRIVATE_IP      (6PN IPv6, injected by the Fly runtime)
//   Kubernetes → KORAT_ADVERTISED_IP (status.podIP via the downward API)
//   local / CI → neither → UseLocalhostClustering + filesystem DP, unchanged
//
// When clustered, Orleans cluster membership AND Data Protection keys live in Postgres
// (ADO.NET clustering + EF). Postgres is the single durable backplane; Redis is gone
// (relay uses NATS below).
var advertisedAddressRaw = Environment.GetEnvironmentVariable("KORAT_ADVERTISED_IP")
    ?? Environment.GetEnvironmentVariable("FLY_PRIVATE_IP");
var clustered = IPAddress.TryParse(advertisedAddressRaw, out var advertisedIp);

// Orleans ADO.NET clustering resolves its DB provider by invariant name — register Npgsql.
if (clustered)
{
    System.Data.Common.DbProviderFactories.RegisterFactory("Npgsql", Npgsql.NpgsqlFactory.Instance);
}

// ── Relay data plane (009-nats-relay-backplane) ─────────────────────────────
// Gate the cross-machine relay on NATS_URL. Absent → NullRelayBackplane = the original
// in-process relay (single-machine fallback, kept ≥6 months). Present → Core NATS carries
// frames to whichever machine holds the peer node, so co-location is no longer required.
// Orleans stays the control plane (session topology); NATS is byte transport only.
//
// 031-relay-confidentiality (N-1a): NATS_NKEY_SEED is the Ed25519 NKey seed (SU... format)
// for authenticating to the authz-enabled broker.  Absent ⇒ anonymous connect (backward-
// compatible with the pre-authz broker; dev/local/CI setups without the Fly secret keep
// working).  Rollout: set the secret on cloud apps BEFORE deploying the authz broker —
// see deploy/korat-nats/README.md §Rollout order.
var natsUrl = builder.Configuration["NATS_URL"] ?? Environment.GetEnvironmentVariable("NATS_URL");
var natsNkeySeed = builder.Configuration["NATS_NKEY_SEED"] ?? Environment.GetEnvironmentVariable("NATS_NKEY_SEED");
var requireEncryptedBroker = builder.Configuration.GetValue<bool>("Korat:Relay:RequireEncryptedBroker");
var natsOpts = NatsUrl.ForRelay(natsUrl, "korat-cloud", natsNkeySeed, requireEncryptedBroker);
if (natsOpts is not null)
{
    builder.Services.AddSingleton<INatsConnection>(_ => new NatsConnection(natsOpts));
    builder.Services.AddSingleton<IRelayBackplane, NatsRelayBackplane>();
}
else
{
    builder.Services.AddSingleton<IRelayBackplane, NullRelayBackplane>();
}
builder.Services.AddSingleton<ISessionRouteResolver, OrleansSessionRouteResolver>();
builder.Services.AddSingleton<IMcpToolCallSink, OpenTelemetryToolCallSink>();
builder.Services.AddSingleton<McpToolCallInspector>();

SpaceMcpTelemetry.AddCloudTelemetry(builder.Services, builder.Configuration);

// 006-cli-stdio-bridge: gRPC requires HTTP/2. By default Kestrel only negotiates
// HTTP/2 over TLS — over plain http it advertises HTTP/1.1 and rejects gRPC
// clients with HTTP_1_1_REQUIRED. We expose a second plaintext endpoint dedicated
// to HTTP/2 prior-knowledge so the browser UI + REST stay on HTTP/1.1:
//
//   ASPNETCORE_URLS (default http://localhost:5191) → HTTP/1.1, browser/UI/REST
//   Korat:Cloud:GrpcPort (default 5192)             → HTTP/2 only, gRPC gateway
//
// The CLI's gRPC client connects to the GrpcPort; the REST HttpClient stays on
// the main URL. Production runs on TLS, where Fly's edge proxy terminates TLS
// and presents both protocols to the world while the app continues to expose
// two separate cleartext ports internally.
//
// Production binding (Fly): set ASPNETCORE_URLS=http://0.0.0.0:8080 (REST) and
// KORAT_GRPC_PORT=8081 (gRPC). KORAT_BIND_ALL_INTERFACES=1 forces the gRPC
// listener onto 0.0.0.0 instead of loopback so the Fly proxy can reach it.
var grpcPort = int.TryParse(
        builder.Configuration["Korat:Cloud:GrpcPort"] ?? Environment.GetEnvironmentVariable("KORAT_GRPC_PORT"),
        out var parsed)
    ? parsed
    : 5192;
// Resolve the REST URL the host would otherwise listen on so we can preserve it
// alongside the gRPC port. `ConfigureKestrel.Listen(...)` replaces URL-based
// config, so we must re-add the REST URL explicitly when we add the gRPC URL.
var restUrls = (builder.Configuration["urls"]
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
    ?? "http://localhost:5191")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
// In non-Development environments (or when KORAT_BIND_ALL_INTERFACES=1) the gRPC
// listener must bind to 0.0.0.0 so external proxies can reach it. Dev keeps the
// safer loopback default to avoid silently exposing gRPC on a developer's LAN.
var bindAll = Environment.GetEnvironmentVariable("KORAT_BIND_ALL_INTERFACES") == "1"
    || !builder.Environment.IsDevelopment() && !isTesting;
var grpcBindAddress = bindAll ? System.Net.IPAddress.Any : System.Net.IPAddress.Loopback;
builder.WebHost.ConfigureKestrel(options =>
{
    foreach (var url in restUrls)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
            continue;
        var addr = System.Net.IPAddress.TryParse(u.Host, out var ip)
            ? ip
            : System.Net.IPAddress.Loopback;
        options.Listen(addr, u.Port, listen =>
        {
            // REST/UI traffic — leave protocols at the Kestrel default (Http1AndHttp2,
            // which over plain HTTP resolves to HTTP/1.1).
        });
    }
    options.Listen(
        grpcBindAddress,
        grpcPort,
        listen => listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2);
});

builder.Services.Configure<GitHubAuthOptions>(
    builder.Configuration.GetSection(GitHubAuthOptions.SectionName));

builder.Services.Configure<GoogleAuthOptions>(
    builder.Configuration.GetSection(GoogleAuthOptions.SectionName));

builder.Services.Configure<BootstrapOptions>(
    builder.Configuration.GetSection(BootstrapOptions.SectionName));

// 030 (push-to-wake): APNs silent-push sender.
// Gate on KeyId presence: NullPushWakeSender when unconfigured so the wake path degrades
// gracefully to today's immediate ServerUnavailable (nothing breaks while secrets are not yet set).
builder.Services.Configure<ApnsOptions>(builder.Configuration.GetSection(ApnsOptions.SectionName));
var apnsKeyId = builder.Configuration["Korat:Apns:KeyId"];
if (!string.IsNullOrWhiteSpace(apnsKeyId))
{
    // FIX (stale-DNS): register a NAMED HttpClient instead of typed so that
    // ApnsTransport (singleton) can call IHttpClientFactory.CreateClient("apns")
    // per-send. The typed AddHttpClient<TService, TImpl>() pattern captures a single
    // HttpClient into the singleton constructor — bypassing the handler pool's
    // PooledConnectionLifetime DNS refresh. Using the factory per-send keeps the
    // singleton sender but lets the handler pool recycle connections on schedule.
    builder.Services.AddHttpClient(Korat.Cloud.Push.ApnsTransport.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // Keep connections alive — APNs expects persistent HTTP/2 connections.
            // Pool rotates (for DNS refresh) every 10 min.
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        });
    // 031 (mobile-push increment 2): ApnsTransport is the shared ES256/JWT + HTTP/2 plumbing —
    // ONE instance (ONE JWT cache) consumed by BOTH the silent-wake sender and the new alert
    // sender (Task 2), so Apple only ever sees one provider-token rotation cadence.
    builder.Services.AddSingleton<Korat.Cloud.Push.ApnsTransport>();
    builder.Services.AddSingleton<IPushWakeSender, Korat.Cloud.Push.ApnsPushWakeSender>();
}
else
{
    builder.Services.AddSingleton<IPushWakeSender, NullPushWakeSender>();
}

// 031 (mobile-push increment 2): FCM (Android) config — the client is only registered below
// when BOTH ProjectId and ServiceAccountJson are present. Per-platform no-op: a missing FCM
// config must not affect APNs and vice-versa (§4a).
builder.Services.Configure<Korat.Cloud.Push.FcmOptions>(
    builder.Configuration.GetSection(Korat.Cloud.Push.FcmOptions.SectionName));
var fcmProjectId = builder.Configuration["Korat:Fcm:ProjectId"];
var fcmServiceAccountJson = builder.Configuration["Korat:Fcm:ServiceAccountJson"];
if (!string.IsNullOrWhiteSpace(fcmProjectId) && !string.IsNullOrWhiteSpace(fcmServiceAccountJson))
{
    builder.Services.AddSingleton<Korat.Cloud.Push.IFcmMessagingClient, Korat.Cloud.Push.FirebaseFcmMessagingClient>();
}

// 031: IAlertPushSender — the single entry point AccessRequestNotifier calls (Task 6). Routes by
// platform to either the real APNs/FCM sender or a NullAlertPushSender when that platform's
// secrets are absent, so each platform degrades independently (§4a, §6).
builder.Services.AddSingleton<Korat.Cloud.Push.IAlertPushSender>(sp =>
{
    IAlertPushSender apnsAlert = !string.IsNullOrWhiteSpace(apnsKeyId)
        ? ActivatorUtilities.CreateInstance<Korat.Cloud.Push.ApnsAlertSender>(sp)
        : new Korat.Cloud.Push.NullAlertPushSender();
    IAlertPushSender fcmAlert = !string.IsNullOrWhiteSpace(fcmProjectId) && !string.IsNullOrWhiteSpace(fcmServiceAccountJson)
        ? ActivatorUtilities.CreateInstance<Korat.Cloud.Push.FcmAlertSender>(sp)
        : new Korat.Cloud.Push.NullAlertPushSender();
    return new Korat.Cloud.Push.RoutingAlertPushSender(apnsAlert, fcmAlert);
});

// SEC-HIGH-3: in any non-Development / non-Testing environment both GitHub OAuth credentials
// must be set. Without them, federation fails at token exchange with an opaque GitHub error
// ("invalid_client") and the only user-visible symptom is a generic OAuth failure page —
// hard to diagnose without log access. Mirror the SEC-HIGH-1 connection-string + SEC-HIGH-2
// signing-key fail-fast pattern.
var ghClientIdCheck = builder.Configuration["GitHubAuth:ClientId"];
var ghClientSecretCheck = builder.Configuration["GitHubAuth:ClientSecret"];
if (!builder.Environment.IsDevelopment() && !isTesting
    && (string.IsNullOrEmpty(ghClientIdCheck) || string.IsNullOrEmpty(ghClientSecretCheck)))
{
    throw new InvalidOperationException(
        "GitHubAuth:ClientId and GitHubAuth:ClientSecret must both be set in production. " +
        "Federation will fail at token exchange with an opaque 'invalid_client' error otherwise. " +
        $"ClientId present: {!string.IsNullOrEmpty(ghClientIdCheck)}, " +
        $"ClientSecret present: {!string.IsNullOrEmpty(ghClientSecretCheck)}.");
}

// SEC-HIGH-4: in any non-Development / non-Testing environment both Google OAuth credentials
// must be set. Same fail-shape as SEC-HIGH-3 — opaque token-exchange failure otherwise.
var googleClientIdCheck = builder.Configuration["GoogleAuth:ClientId"];
var googleClientSecretCheck = builder.Configuration["GoogleAuth:ClientSecret"];
if (!builder.Environment.IsDevelopment() && !isTesting
    && (string.IsNullOrEmpty(googleClientIdCheck) || string.IsNullOrEmpty(googleClientSecretCheck)))
{
    throw new InvalidOperationException(
        "GoogleAuth:ClientId and GoogleAuth:ClientSecret must both be set in production. " +
        "Federation will fail at token exchange otherwise. " +
        $"ClientId present: {!string.IsNullOrEmpty(googleClientIdCheck)}, " +
        $"ClientSecret present: {!string.IsNullOrEmpty(googleClientSecretCheck)}.");
}

// Persist Data Protection keys so OAuth `state`, antiforgery tokens, and session cookies
// survive app restarts / redeploys AND validate across instances. Two paths:
//
//   on Fly  → Postgres via EF (DbContextXmlRepository over the DbContext factory). All
//             instances share one key ring in the DataProtectionKeys table.
//   off Fly → PersistKeysToFileSystem at Korat:DataProtectionKeyPath (local dev) when set.
//
// SetApplicationName("Korat.Cloud") is set in BOTH branches so antiforgery tokens and
// session cookies minted on one instance are valid on any other instance — the app name
// is mixed into the key-derivation function, so mismatched names silently break cookies.
var dpKeyPath = builder.Configuration["Korat:DataProtectionKeyPath"];
// 032 C7 (#57 Leg 3 item 4): OPTIONAL key-ring protection certificate. Inert until the
// KORAT__DATAPROTECTION__CERTPFXBASE64 secret is set (post-rollout, #55-KEK-style activation).
// When present, NEW ring keys are written cert-encrypted → a DB dump alone can no longer forge
// session cookies once the ring rotates. Old plaintext keys stay readable (no data migration).
// Fail-fast: an unloadable PFX throws here, before the host serves traffic.
var dpProtectionCert = Korat.Cloud.DataProtection.DpCertLoader.TryLoadFromConfig(builder.Configuration);
if (clustered)
{
    // The app registers IDbContextFactory<KoratDbContext> (not a scoped context), so the
    // built-in PersistKeysToDbContext can't resolve a context — wire our factory-based
    // IXmlRepository into KeyManagementOptions instead.
    builder.Services.AddSingleton<Korat.Cloud.DataProtection.DbContextXmlRepository>();
    var dpBuilder = builder.Services.AddDataProtection().SetApplicationName("Korat.Cloud");
    if (dpProtectionCert is not null)
        dpBuilder.ProtectKeysWithCertificate(dpProtectionCert);
    builder.Services.AddOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>()
        .Configure<Korat.Cloud.DataProtection.DbContextXmlRepository>((options, repository) =>
            options.XmlRepository = repository);
}
else if (!string.IsNullOrWhiteSpace(dpKeyPath))
{
    // Single-instance / local path: persist to the mounted /data volume (Fly) or a local dir.
    Directory.CreateDirectory(dpKeyPath);
    var dpBuilder = builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dpKeyPath))
        .SetApplicationName("Korat.Cloud");
    if (dpProtectionCert is not null)
        dpBuilder.ProtectKeysWithCertificate(dpProtectionCert);
}

// Serialize all enums as their string names across every HTTP endpoint so the
// TS client receives "Disabled" / "Active" / "Closed" instead of raw integers.
// Fixes previously-silent mismatches in vanilla JS comparisons (e.g. server.status === 'Disabled').
builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

// Order of precedence:
// 1. DATABASE_URL env var (Fly Postgres / MPG / Supabase / Neon all expose this).
//    Wins over appsettings to make production wiring reliable — Fly attach sets DATABASE_URL,
//    but appsettings.json carries a template (no password) that would otherwise short-circuit.
// 2. ConnectionStrings:Korat from config (appsettings + env var ConnectionStrings__Korat).
//    Used by local dev (appsettings.Development.json supplies password).
// 3. Hardcoded localhost fallback for ad-hoc dev runs.
var connectionString = ConvertDatabaseUrlIfPresent(Environment.GetEnvironmentVariable("DATABASE_URL"))
    ?? builder.Configuration.GetConnectionString("Korat")
    ?? "Host=localhost;Database=korat;Username=korat;Password=korat";

// SEC-HIGH-1: in any non-Development / non-Testing environment the connection string
// must carry a Password (or use OS auth / integrated security). The committed
// appsettings.json carries a TEMPLATE without a password — operator must override via
// the standard ConnectionStrings__Korat env var. Fail-fast so a misconfigured production
// instance does not boot up effectively unauthenticated against the DB.
if (!builder.Environment.IsDevelopment() && !isTesting)
{
    var lower = connectionString.ToLowerInvariant();
    var hasPassword = lower.Contains("password=") || lower.Contains("pwd=") || lower.Contains("integrated security=");
    if (!hasPassword)
    {
        throw new InvalidOperationException(
            "ConnectionStrings:Korat is missing a password. " +
            "Set ConnectionStrings__Korat in the environment with a full connection string. " +
            "The committed appsettings.json carries a template only.");
    }
}

if (useInMemoryStore)
{
    builder.Services.AddDbContextFactory<KoratDbContext>(options =>
        options.UseInMemoryDatabase("korat-test"));
}
else
{
    builder.Services.AddDbContextFactory<KoratDbContext>(options =>
        options.UseNpgsql(connectionString));
}

// Scoped KoratDbContext alongside the factory — required by:
//   (a) OpenIddict's EF Core store (UseDbContext<T>() resolves T from request scope)
//   (b) Task 4-8 auth services (SessionService / MagicLinkService)
//       which constructor-inject KoratDbContext directly.
// AddDbContextFactory was chosen first for grain code with explicit lifecycle control;
// this scoped registration adds per-request DbContext for the HTTP request pipeline.
// Resolves the context from the factory so both registrations share the same connection
// string + options (no drift if connection string changes).
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<KoratDbContext>>().CreateDbContext());

// SEC-HIGH-2: in any non-Development / non-Testing environment the OpenIddict signing
// certificate MUST be configured via one of two sources (in precedence order):
//   1. OpenIddict:SigningKeyPath — path to a PKCS#12 (.pfx) file on disk.
//   2. OpenIddict:SigningKeyBase64 — base64-encoded PKCS#12 bytes (Fly secret name
//      OpenIddict__SigningKeyBase64), suitable for secret-manager environments where
//      mounting a certificate file is impractical.
// Falling through to AddDevelopmentSigningCertificate() in prod would mint ephemeral
// keys regenerated every boot — every JWT invalidates on restart and the only symptom
// is "users keep getting logged out". Fail-fast.
var openIddictHasKey = OpenIddictSigningKey.IsAvailable(builder.Configuration);
if (!builder.Environment.IsDevelopment() && !isTesting && !openIddictHasKey)
{
    var configuredPath = builder.Configuration["OpenIddict:SigningKeyPath"];
    var hasBase64 = !string.IsNullOrEmpty(builder.Configuration["OpenIddict:SigningKeyBase64"]);
    throw new InvalidOperationException(
        "No OpenIddict signing key is configured. " +
        "Set either 'OpenIddict:SigningKeyPath' (path to a .pfx file) or " +
        "'OpenIddict:SigningKeyBase64' (base64-encoded .pfx bytes, Fly secret: OpenIddict__SigningKeyBase64). " +
        $"Configured path: '{configuredPath ?? "(null)"}', base64 present: {hasBase64}. " +
        "Production must use a persisted signing certificate — ephemeral dev certs would " +
        "invalidate every JWT on restart.");
}

// The pilot is off by default. An approval alone never enables employee entry.
var spaceWebEntry = SpaceWebEntry.Register(builder, useInMemoryStore,
    OpenIddictSigningKey.Resolve(builder.Configuration));

builder.Services.AddScoped<IDeviceCodeStore, GrainDeviceCodeStore>();
builder.Services.AddScoped<IMagicLinkService, MagicLinkService>();
builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>();
builder.Services.AddHttpClient<IEmailChangeEmailSender, ResendEmailChangeEmailSender>();
builder.Services.AddScoped<IEmailChangeService, EmailChangeService>();
builder.Services.Configure<ResendOptions>(
    builder.Configuration.GetSection(ResendOptions.SectionName));

// SEC-HIGH: in any non-Development / non-Testing environment the Resend API key must be
// present; without it no email-change verification links are sent, breaking the feature.
// Fail-fast mirrors the SEC-HIGH patterns for connection-string and OAuth credentials.
var resendApiKeyCheck = builder.Configuration["Resend:ApiKey"];
var resendFromEmailCheck = builder.Configuration["Resend:FromEmail"];
if (!builder.Environment.IsDevelopment() && !isTesting
    && (string.IsNullOrWhiteSpace(resendApiKeyCheck)
        || string.IsNullOrWhiteSpace(resendFromEmailCheck)))
{
    throw new InvalidOperationException(
        "Resend:ApiKey and Resend:FromEmail must be set in non-Development / non-Testing environments. " +
        "Without them no verification emails (magic-link, email-change) are sent. " +
        "Set Resend__ApiKey and Resend__FromEmail on the host.");
}

// 005-mvp-relay-minimal: in-process registry that routes RelayFrames between agent and
// publisher nodes for the lifetime of a session. Singleton because both NodeGatewayService
// instances (one per Connect call) must share the same routing state.
builder.Services.AddSingleton<Korat.Cloud.Gateways.SessionRoutingTable>();
// Step-A: shared teardown service (revoke/delete → close live sessions). Singleton so it is
// resolvable from both the gRPC gateway and the minimal-API endpoints over the same routing state.
builder.Services.AddSingleton<Korat.Cloud.Gateways.SessionTerminator>();
// 030 (push-to-wake): wake coordinator — singleton next to SessionRoutingTable.
// Holds per-silo dedup state. Sends APNs silent pushes and polls NodeGrain.Status.
// Degrades gracefully when APNs is unconfigured (NullPushWakeSender → no added latency).
// ClusterNodeGrainLocator is the production adapter that wraps IClusterClient.GetGrain;
// test environments can substitute a lightweight stub instead of mocking IClusterClient.
builder.Services.AddSingleton<Korat.Cloud.Push.INodeGrainLocator, Korat.Cloud.Push.ClusterNodeGrainLocator>();
builder.Services.AddSingleton<Korat.Cloud.Push.NodeWakeCoordinator>();
// Space-MCP increment 1, Task 2 (BLOCKER-3): the shared session-admission gauntlet extracted from
// NodeGatewayService.HandleRequestSessionAsync. Singleton — stateless aside from its injected
// singletons (SessionRoutingTable / NodeWakeCoordinator), shared by the gRPC gateway (NodeTofu)
// and, from Task 4 onward, the Space-MCP aggregator grain (ServerMinted).
builder.Services.AddSingleton<Korat.Cloud.Gateways.Admission.ISessionAdmission, Korat.Cloud.Gateways.Admission.SessionAdmission>();

// 031 (mobile-push increment 2): access-request push notify — fan out to the Space owner's
// push-enabled devices when CreateAccessRequestWithStatusAsync produces a NEW pending request
// (never the idempotent replay). ClusterAccessRequestGrainLocator mirrors
// ClusterNodeGrainLocator — production adapter over IClusterClient; tests substitute a fake.
builder.Services.Configure<Korat.Cloud.Push.AccessRequestNotifyOptions>(
    builder.Configuration.GetSection(Korat.Cloud.Push.AccessRequestNotifyOptions.SectionName));
builder.Services.AddSingleton<Korat.Cloud.Push.IAccessRequestGrainLocator, Korat.Cloud.Push.ClusterAccessRequestGrainLocator>();
builder.Services.AddSingleton<Korat.Cloud.Push.AccessRequestNotifier>();

builder.Services.AddSingleton<Korat.Cloud.Web.Spaces.SsrfGuardedHttpClientFactory>();
// IOutboundHttpClientFactory: seam over the SSRF-guarded factory (PointInvoker testability).
builder.Services.AddSingleton<Korat.Domain.IOutboundHttpClientFactory>(
    sp => sp.GetRequiredService<Korat.Cloud.Web.Spaces.SsrfGuardedHttpClientFactory>());
// SSRF guard: SystemSsrfDnsResolver is a thin DNS wrapper; SsrfGuardedHttpClientFactory above
// creates SSRF-guarded HttpClients with ConnectCallback rebinding defense.
builder.Services.AddSingleton<ISsrfDnsResolver, SystemSsrfDnsResolver>();
builder.Services.AddMemoryCache();

// ── Space-MCP: DCR bounds ─────────────────────────────────────────────────
// DCR bounds. Registered as a FACTORY (not an eagerly-evaluated `builder.Configuration.Get<T>()`
// expression like the plain singletons above) so it resolves against the DI-registered
// IConfiguration — the fully-merged configuration — rather than a snapshot of
// `builder.Configuration` taken at this exact line, which runs BEFORE WithWebHostBuilder's
// ConfigureAppConfiguration overrides are appended. An eager read here is invisible to
// `fixture.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(...))`, the isolated-host
// pattern the DCR bounds tests depend on. Identical result in production (one build, no
// override) — this is purely a testability fix.
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IConfiguration>().GetSection("Korat:Cloud:SpaceMcpDcr")
        .Get<SpaceMcpDcrOptions>()
        ?? new SpaceMcpDcrOptions());
// Registration-flood-DoS hardening: the PRIMARY /connect/register capacity gate counts
// UNCONSENTED DCR clients only (KoratDbContext is request-scoped, so this counter is scoped too:
// one EF query per request/handler invocation).
builder.Services.AddScoped<IUnconsentedDcrClientCounter, UnconsentedDcrClientCounter>();
// Throttles the operator-visible LogWarning DcrEndpoints emits when a cap gate trips. Singleton —
// its whole purpose is one shared "last logged" clock per gate across every /connect/register.
builder.Services.AddSingleton<DcrCapWarningThrottle>();

// ── HTTP MCP OAuth: discovery + dynamic client registration ─────────────────
// RFC 9728/8414 discovery — SsrfGuard-validated at use time on every fetched URL (discovery can
// name a host different from RemoteUrl).
builder.Services.AddSingleton<Korat.Cloud.Mcp.Oauth.McpOAuthDiscoveryService>();
// RFC 7591 dynamic client registration against the discovered registration_endpoint (or manual
// client_id/client_secret fallback, handled by the caller).
builder.Services.AddSingleton<Korat.Cloud.Mcp.Oauth.McpOAuthClientRegistrar>();

// ── Envelope encryption (per-Space DEK + AES-256-GCM) ───────────────────────
// STARTUP VALIDATION: ValidateOnStart calls EnvelopeOptionsValidator before the host accepts
// traffic, failing fast on bad base64 / wrong key length / dotted kekId / ActiveKekId not in Keks.
builder.Services
    .AddOptions<Korat.Cloud.Security.Envelope.EnvelopeOptions>()
    .Bind(builder.Configuration.GetSection(Korat.Cloud.Security.Envelope.EnvelopeOptions.SectionKey))
    .ValidateOnStart();
builder.Services.AddSingleton<
    Microsoft.Extensions.Options.IValidateOptions<Korat.Cloud.Security.Envelope.EnvelopeOptions>,
    Korat.Cloud.Security.Envelope.EnvelopeOptionsValidator>();
// KEK custody seam — ConfigKekProvider (KEK bytes from Fly-secret config) is the default; an
// external-KMS provider becomes a pure DI swap.
builder.Services.AddSingleton<Korat.Cloud.Security.Envelope.IKekProvider, Korat.Cloud.Security.Envelope.ConfigKekProvider>();
builder.Services.AddSingleton<Korat.Cloud.Security.Envelope.SpaceDekProvider>();
// The generalized envelope primitive (per-space DEK + AES-256-GCM, caller-supplied record AAD).
// The interface lives in Korat.Domain.Persistence so Korat.Grains can consume it too, without
// depending on this Cloud host app. Singleton: stateless — shared state lives in SpaceDekProvider.
builder.Services.AddSingleton<IEnvelopeCrypto, Korat.Cloud.Web.Security.EnvelopeCrypto>();

// 032 C1 (#57 Leg 3): tamper-evident audit log. AuditLogger is a SINGLETON (IDbContextFactory
// + IHttpContextAccessor only — no scoped deps) so singleton services (SpaceDekProvider) and
// scoped endpoints/services share one implementation. Fail policy: fail-CLOSED for privileged
// mutations, fail-open + GlitchTip alarm for the hot-path secret.decrypt (032 plan §1.4).
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Korat.Cloud.Security.Audit.IAuditLog, Korat.Cloud.Security.Audit.AuditLogger>();
builder.Services.AddScoped<Korat.Cloud.Security.Audit.AuditVerifier>();

// F1: gRPC MaxReceiveMessageSize must be at least the advertised per-message relay limit so
// legitimate large frames are not transport-rejected below the policy cap. The default gRPC
// receive limit is 4 MB, which is smaller than the advertised 16 MB; frames between 4 MB and
// 16 MB would be ungracefully rejected by the transport before the enforcement path can emit
// PayloadLimitExceeded. Set to the same constant used in PayloadLimitPolicy so the values stay
// in sync. gRPC overhead (framing, metadata) is negligible; this constant is the payload floor.
const int GrpcMaxReceiveMessageSize = (int)PayloadLimitPolicy.DefaultPerMessageBytes;

if (isTesting)
{
    builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = GrpcMaxReceiveMessageSize);
}
else
{
    builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = GrpcMaxReceiveMessageSize);
    // Skipped when IClusterClient is pre-registered (a test host may inject a TestCluster client for isolation).
    if (!builder.Services.Any(d => d.ServiceType == typeof(Orleans.IClusterClient)))
    {
        builder.Host.UseOrleans(siloBuilder =>
        {
            // ── Clustering ───────────────────────────────────────────────────────
            // Gated on FLY_PRIVATE_IP:
            //
            //   on Fly  → ADO.NET (PostgreSQL) cluster membership + 6PN endpoint advertisement.
            //   off Fly → localhost clustering (local dev, CI tests).
            //
            // FLY_PRIVATE_IP is the Fly private IPv6 6PN address (fdaa:…) injected by the
            // Fly runtime. Ports 11111 (silo-to-silo) and 30000 (client gateway) ride the
            // private 6PN network — they are NOT exposed via fly.toml [services] blocks.
            if (clustered)
            {
                siloBuilder.UseAdoNetClustering(o =>
                {
                    o.Invariant = "Npgsql";
                    o.ConnectionString = connectionString;
                });
                siloBuilder.Configure<Orleans.Configuration.ClusterOptions>(o =>
                {
                    // ClusterId and ServiceId must be identical on every silo instance
                    // so Orleans treats them as members of the same cluster. ClusterId is the
                    // ADO.NET membership DeploymentId; dev and prod use separate databases so
                    // each environment MUST carry a distinct ClusterId (e.g. "korat-dev" vs
                    // the Fly app name for prod). Derive from config first, fall back to the
                    // Fly app name (FLY_APP_NAME), then a safe local default.
                    o.ClusterId = builder.Configuration["Korat:Cloud:ClusterId"]
                        ?? Environment.GetEnvironmentVariable("KORAT_CLUSTER_ID")
                        ?? Environment.GetEnvironmentVariable("FLY_APP_NAME")
                        ?? "korat-dev";
                    o.ServiceId = builder.Configuration["Korat:Cloud:ServiceId"] ?? "korat";
                });
                // The listener MUST bind the same address family we advertise. Orleans'
                // ConfigureEndpoints(listenOnAnyHostAddress: true) binds IPv4 Any (0.0.0.0)
                // regardless of the advertised family, so a peer dialling our advertised
                // address finds nothing listening → the cluster connectivity check fails and
                // the joining silo crashes.
                //
                // Fly's 6PN is IPv6-only (fdaa:…); a Kubernetes podIP is normally IPv4. Deriving
                // the bind address from the advertised one covers both without a host-specific
                // branch. Note this failure mode is invisible on a single silo: one instance
                // never dials itself, so a wrong family only surfaces when the SECOND one joins.
                var listenAny = advertisedIp!.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Any
                    : IPAddress.Any;
                siloBuilder.Configure<Orleans.Configuration.EndpointOptions>(o =>
                {
                    o.AdvertisedIPAddress = advertisedIp!;
                    o.SiloPort = 11111;
                    o.GatewayPort = 30000;
                    o.SiloListeningEndpoint = new System.Net.IPEndPoint(listenAny, 11111);
                    o.GatewayListeningEndpoint = new System.Net.IPEndPoint(listenAny, 30000);
                });
            }
            else
            {
                // Local dev / testing / single-instance: unchanged behaviour.
                siloBuilder.UseLocalhostClustering();
            }

            // In-memory grain storage on every environment (Fly + local). No grain
            // declares [PersistentState]/IPersistentState against the "korat" store:
            // device-flow attempts are intentionally ephemeral (a pending attempt lives
            // in grain instance state and is fine to lose on a rolling deploy), and the
            // authorized outcome is persisted via EF (AgentClients table), NOT grain
            // storage. AddAdoNetGrainStorage was tried here but its Init() runs for every
            // registered provider at silo startup and hard-fails (.Single() over an empty
            // OrleansQuery) because the Orleans persistence schema is never applied to the
            // DB — crashing the silo before Kestrel binds. Memory storage avoids that and
            // matches the actual (zero) durable-state requirement.
            siloBuilder.AddMemoryGrainStorage("korat");
            // Rolling-deploy safety: during a rolling restart both old and new silos are live,
            // so a grain call can hit either. BackwardCompatible + AllCompatibleVersions lets calls
            // resolve against any compatible activation (these match Orleans' current defaults, but
            // we set them explicitly to document the contract and stay safe if defaults change).
            // See .github/workflows/DEPLOY.md "Orleans cluster update rule".
            siloBuilder.Configure<Orleans.Configuration.GrainVersioningOptions>(o =>
            {
                o.DefaultCompatibilityStrategy = nameof(Orleans.Versions.Compatibility.BackwardCompatible);
                o.DefaultVersionSelectorStrategy = nameof(Orleans.Versions.Selector.AllCompatibleVersions);
            });
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSerializer(serializerBuilder =>
                    serializerBuilder.AddJsonSerializer(isSupported: type => type.Namespace?.StartsWith("Korat") == true));
                services.AddSingleton<IMetadataRepository, EfMetadataRepository>();
            });
            // GlitchTip CodecNotFoundException fix: wrap EVERY grain invocation so a third-party
            // data-store exception (Npgsql/DbException/EF DbUpdateException) escaping a grain on a
            // DB blip is translated to a serializable KoratDomainException instead of making Orleans
            // throw CodecNotFoundException trying to serialize the foreign type. The filter logs the
            // original exception once (as itself) and is registered last so it wraps all grain calls.
            siloBuilder.AddIncomingGrainCallFilter<DataExceptionTranslationFilter>();
        });
        // G2: register stable gateway on startup so IGatewayGrain is pre-registered before
        // any node connects and RequestSession tries to look it up.
        builder.Services.AddHostedService<Korat.Cloud.Gateways.GatewayRegistrationService>();
        // 024: background reaper that hard-deletes Published servers whose owner node has been
        // offline beyond the purge horizon (catalog hygiene). Idempotent + best-effort.
        builder.Services.AddHostedService<Korat.Cloud.Maintenance.McpServerReaperService>();
        // Space-MCP inc-2b (Task 6): TTL sweep of never-consented (and revoked/expired-only,
        // MF-3) DCR registrations (open-DCR row-growth bound). Best-effort + idempotent;
        // SweepAsync is invoked directly by tests.
        builder.Services.AddHostedService<Korat.Cloud.Maintenance.DcrRegistrationReaperService>();
        if (!useInMemoryStore)
        {
            Korat.Cloud.Maintenance.MemberExpiryService.Register(builder.Services, builder.Configuration);
            Korat.Cloud.Maintenance.MemberInvalidationService.Register(builder.Services, builder.Configuration);
        }
        // Step-C: background reaper that persists Closed for long-stale Active/Opening sessions
        // whose client/publisher node has been offline beyond the grace horizon (hygiene).
        builder.Services.AddHostedService<Korat.Cloud.Maintenance.SessionReaperService>();
        // 032 C1: audit chain-head external anchoring (6 h + shutdown) and 400-day retention
        // prune (daily, writes a chained checkpoint so verification survives pruning).
        builder.Services.AddHostedService<Korat.Cloud.Maintenance.AuditAnchorService>();
        builder.Services.AddHostedService<Korat.Cloud.Maintenance.AuditPruneService>();
    }
}

// SEC-MED: startup guard for CLI device-flow host-header phishing.
// When Korat:Cli:PublicOrigin is unset in a non-Dev / non-Testing environment,
// /api/auth/cli/device-code builds verification_uri from the client-supplied Host header.
// A poisoned Host header then makes the CLI print, and auto-open, an attacker-controlled URL
// as the approval page — allowing a phishing attack on the user_code confirmation step.
// Mitigate: require PublicOrigin to be configured in production-like environments.
var cliPublicOrigin = builder.Configuration["Korat:Cli:PublicOrigin"];
if (!builder.Environment.IsDevelopment() && !isTesting
    && string.IsNullOrWhiteSpace(cliPublicOrigin))
{
    throw new InvalidOperationException(
        "Korat:Cli:PublicOrigin must be set in non-Development / non-Testing environments. " +
        "Set it to the canonical public base URL of this Korat Cloud instance " +
        "(e.g. 'https://my.korat.ai') to prevent host-header injection in the CLI device flow. " +
        "See the deploy runbook for details.");
}

var app = builder.Build();

// Половина настройки SSO должна ронять ВЫКЛАДКУ, а не каждый запрос. Проверка живёт в
// конструкторе валидатора, но он singleton и на старте никем не резолвится: приложение
// поднималось бы с Sso:Issuer без Sso:AllowedClients, выкладка проходила бы зелёной, а
// падал бы каждый аутентифицируемый запрос пятисоткой. У GitHub и Google такие
// предохранители на старте есть — у входа, который станет главным, не было.
_ = app.Services.GetRequiredService<Korat.Cloud.Web.Auth.Services.ISsoTokenValidator>();

// ── Migration safety ────────────────────────────────────────────────────────
// Run migrations only when it is safe to do so:
//
//   not clustered (local / CI)      → migrate on every boot — one process, no race.
//   clustered, KORAT_RUN_MIGRATIONS=1 → migrate (the one designated release step/job).
//   clustered, flag absent          → skip (normal instances; the release step already ran).
//
// The gate is `clustered`, not the hosting provider: what makes an unattended migration
// unsafe is more than one process racing to apply it, and that is exactly what clustering
// means. A designated migrator runs this same image with the `migrate` argument.
// The surrounding orchestration must wait for its success before starting dependent silos.
var runMigrations = migrateOnly
    || !clustered
    || Environment.GetEnvironmentVariable("KORAT_RUN_MIGRATIONS") == "1";

if (runMigrations)
{
    using var scope = app.Services.CreateScope();
    var repository = scope.ServiceProvider.GetRequiredService<IMetadataRepository>();

    // A migration-only process has no advertised silo IP, but must prepare the same
    // database the clustered application will join. Complete both schemas and verify
    // Orleans before reporting success; the local/in-memory path needs only the app schema.
    if (migrateOnly || clustered)
        await Korat.Cloud.Clustering.MigrationCoordinator.RunAsync(
            connectionString, ct => repository.EnsureCreatedAsync(ct));
    else
        await repository.EnsureCreatedAsync();
}

// Exit before binding any listener. Without this the migration Job would go on to serve
// traffic and never reach Completed, so the Deployment that waits on it would never roll.
if (migrateOnly)
{
    app.Logger.LogInformation("migrate: schema applied, exiting without starting listeners");
    return;
}

// Do not change any client registration if this node is not ready for the pilot.
await SpaceWebEntry.CheckPilotAsync(app.Services, clustered || !string.IsNullOrWhiteSpace(dpKeyPath),
    CancellationToken.None);

// Space-MCP inc-2a (Task 1): idempotent upsert of the single pre-registered MCP OAuth client.
// Runs every boot (not only when migrations run) so a config change to the redirect URIs
// converges on the next deploy; skips with a warning when no redirect URIs are configured.
await Korat.Cloud.Web.Oauth.SpaceMcpOAuthClientSeeder.SeedAsync(
    app.Services, app.Logger, CancellationToken.None);

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (KoratDomainException ex)
    {
        context.Response.StatusCode = ex.Code == KoratErrorCode.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync(KoratError.Message(ex.Code));
    }
});
// SEC-H1/L1: if the flag is on, rewrite RemoteIpAddress and Request.Scheme from
// X-Forwarded-For / X-Forwarded-Proto before any auth or rate-limit middleware
// inspects them. MUST run before UseRateLimiter, UseAuthentication, and any
// middleware that reads ctx.Connection.RemoteIpAddress or ctx.Request.Scheme.
if (spaceWebEntry.TrustForwardedIp)
{
    app.UseForwardedHeaders();
}

// SEC-MED-1: emit baseline security response headers (X-Content-Type-Options, X-Frame-Options,
// Referrer-Policy, Content-Security-Policy) on all responses — including the static-files pipeline.
app.UseKoratSecurityHeaders();

// SEC-I3: serve static files BEFORE UseRateLimiter and UseAntiforgery.
// Static assets (/app/assets/*.js, *.css, fonts) are intentionally public and
// unauthenticated — running rate-limiter or antiforgery middleware on them
// wastes rate-limit budget on page-load asset bursts and adds unnecessary latency.
// The SPA shell must reach IssueAntiforgery below, even when requested as a physical file.
// A valid long-lived session cookie can outlive the browser's session-only CSRF cookies.
static bool IsSpaShellPath(PathString path) =>
    path.Equals("/app", StringComparison.OrdinalIgnoreCase)
    || path.Equals("/app/", StringComparison.OrdinalIgnoreCase)
    || path.Equals("/app/index.html", StringComparison.OrdinalIgnoreCase);
// Only the verified catalog may serve files under the download prefix.
static bool IsStaticFilePath(PathString path) => !IsSpaShellPath(path)
    && !path.StartsWithSegments(VerifiedDownloadEndpoints.RoutePrefix);

app.UseWhen(ctx => IsStaticFilePath(ctx.Request.Path), branch => branch.UseDefaultFiles());
// SPA static assets: direct file-serving middleware for /app/* requests.
// UseStaticFiles() alone is insufficient because the default WebRootFileProvider in
// .NET 10 SDK projects is backed by the StaticWebAssets manifest
// (Korat.Cloud.staticwebassets.endpoints.json), which only lists files explicitly
// registered via MSBuild. Vite-emitted assets (index-*.js, index-*.css, fonts) are
// produced by an out-of-band BuildKoratApp target and are NOT in the manifest.
// As a result, the default file provider returns 404 for all SPA assets, causing
// MapFallback("/app/{*path}") to serve index.html with content-type: text/html.
//
// Fix: intercept /app/* requests early (before endpoint routing), resolve the physical
// path under wwwroot/app/, and serve the file directly if it exists.
// Guard: WebRootPath is null in test environments (WebApplicationFactory without UseWebRoot).
// In that case spaWebRoot is empty and the middleware becomes a no-op.
var spaWebRoot = app.Environment.WebRootPath is { } wr ? Path.Combine(wr, "app") : "";
var spaIndexPath = spaWebRoot.Length > 0 ? Path.Combine(spaWebRoot, "index.html") : "";
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    if (!IsSpaShellPath(context.Request.Path)
        && spaWebRoot.Length > 0 && path.StartsWith("/app/", StringComparison.OrdinalIgnoreCase) && path.Length > 5)
    {
        // Strip the /app prefix to get the relative sub-path within wwwroot/app/.
        var subPath = path[4..]; // e.g. "/assets/index-Dk7bcs9i.js"
        var physicalPath = Path.Combine(spaWebRoot, subPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        // SPA path containment guard: ensure the resolved path stays under spaWebRoot.
        // GetFullPath resolves any ".." segments so an attacker-crafted path like
        // "/app/../../etc/passwd" collapses before the prefix check.
        // Require the separator suffix so a sibling directory named spaWebRoot+"extra"
        // is not matched by the prefix check (sibling-prefix hardening).
        var resolvedPath = Path.GetFullPath(physicalPath);
        var containmentPrefix = spaWebRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolvedPath.StartsWith(containmentPrefix, StringComparison.OrdinalIgnoreCase)
            && !resolvedPath.Equals(spaWebRoot, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (File.Exists(physicalPath))
        {
            var ext = Path.GetExtension(physicalPath).ToLowerInvariant();
            var contentType = ext switch
            {
                ".js"    => "application/javascript; charset=utf-8",
                ".css"   => "text/css; charset=utf-8",
                ".html"  => "text/html; charset=utf-8",
                ".svg"   => "image/svg+xml",
                ".woff"  => "font/woff",
                ".woff2" => "font/woff2",
                ".ico"   => "image/x-icon",
                ".png"   => "image/png",
                ".jpg"   => "image/jpeg",
                ".json"  => "application/json",
                _        => "application/octet-stream",
            };
            context.Response.ContentType = contentType;
            await context.Response.SendFileAsync(physicalPath);
            return;
        }
    }
    await next();
});
app.UseWhen(ctx => IsStaticFilePath(ctx.Request.Path), branch => branch.UseStaticFiles());

// Auth + rate-limiting middleware runs only for requests that static files did NOT serve.
// Dynamic API + SPA HTML routes (including /app/signin) run through this protected pipeline.
//
// UseAuthentication / UseAuthorization are called EXPLICITLY here rather than left to
// WebApplication's auto-registration. Auto-registered auth middleware runs EARLY in the
// pipeline — before app.UseForwardedHeaders() above — so the OAuth callback handler
// (RemoteAuthenticationHandler intercepts /signin/{provider}/callback) ran the token
// exchange before the forwarded X-Forwarded-Proto was applied, saw Request.Scheme=http,
// and built an http:// redirect_uri while the authorize step had used https://. GitHub
// then rejected the exchange with redirect_uri_mismatch. Calling them explicitly here —
// after trusted forwarded headers — makes the callback handler observe the correct scheme.
// Only UseAuthentication is needed — the OAuth RemoteAuthenticationHandler runs here and
// the callback handler observes the (now https) scheme. UseAuthorization is intentionally
// NOT called: this app does manual authorization (no AddAuthorization / policy services
// are registered), and calling UseAuthorization without them throws at startup.
//
// Space-MCP inc-2a (Task 2): permissive CORS for the public OAuth discovery documents
// (RFC 9728 PRM + RFC 8414 AS metadata) — browser-based MCP clients fetch them cross-origin
// (spec §Confidentiality "CORS on the well-known endpoints"). Hand-rolled middleware rather
// than a UseCors policy because the AS-metadata documents are produced INSIDE
// UseAuthentication (OpenIddict's ASP.NET host), which endpoint-scoped CORS never reaches.
// Public, credential-free, cache-safe JSON — '*' is correct here and nowhere else.
//
// Space-MCP inc-2b (Task 4, plan-review SF-1): extend the SAME permissive, credential-free CORS
// to POST /connect/register. This hand-rolled middleware is now the only CORS in the app — the
// single named policy (`waitlist`) went with the waitlist endpoint, so AddCors/UseCors are gone.
// /connect/register is a mapped minimal API, but it is unauthenticated by protocol
// (RFC 7591; no bearer/cookie) so a distinct named CORS policy would be pure ceremony. A
// browser-context DCR client (e.g. web claude.ai) preflights with Content-Type: application/json
// (not CORS-safelisted), so the allow-headers list gains "content-type" and the allow-methods
// list gains "POST" for this path only.
app.Use(async (ctx, next) =>
{
    var isWellKnown = ctx.Request.Path.StartsWithSegments("/.well-known");
    var isDcrRegister = ctx.Request.Path.StartsWithSegments(Korat.Cloud.Web.Oauth.KoratOAuthConstants.RegistrationEndpointPath);
    if (isWellKnown || isDcrRegister)
    {
        ctx.Response.Headers.AccessControlAllowOrigin = "*";
        if (HttpMethods.IsOptions(ctx.Request.Method))
        {
            ctx.Response.Headers.AccessControlAllowMethods = isDcrRegister ? "POST, OPTIONS" : "GET, OPTIONS";
            ctx.Response.Headers.AccessControlAllowHeaders = "authorization, mcp-protocol-version, content-type";
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
    }
    await next();
});
SpaceWebEntry.UseAuthorizationPipeline(app);
app.MapGet("/", () => Results.Redirect("/app"));

// Antiforgery for the SPA. GetAndStoreTokens sets the COOKIE token in __Secure-korat_xsrf
// (HttpOnly). The distinct REQUEST token must come back in the X-XSRF-TOKEN header — expose it
// to JS via a readable XSRF-TOKEN cookie. Echoing the cookie token (as the SPA did before)
// fails validation with "the cookie token and the request token were swapped".
void IssueAntiforgery(HttpContext ctx, IAntiforgery antiforgery)
{
    var tokens = antiforgery.GetAndStoreTokens(ctx);
    if (!string.IsNullOrEmpty(tokens.RequestToken))
    {
        // web-M4 minor: __Host- prefix hardens the XSRF cookie — the browser enforces
        // Secure + Path=/ + no Domain, preventing sub-domain injection even if a sub-domain
        // were ever compromised.  All three __Host- prerequisites are already satisfied here.
        ctx.Response.Cookies.Append("__Host-XSRF-TOKEN", tokens.RequestToken, new CookieOptions
        {
            HttpOnly = false, // SPA reads this to set the X-XSRF-TOKEN header
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
        });
    }
}

// /app/signin: serve the SPA shell AND issue the antiforgery tokens so the sign-in page can
// attach X-XSRF-TOKEN to its POST /signin/magic-link call.
// Must be registered BEFORE MapFallback so it takes precedence over the catch-all.
app.MapGet("/app/signin", (HttpContext ctx, IAntiforgery antiforgery) =>
{
    IssueAntiforgery(ctx, antiforgery);
    // Guard: WebRootPath is null in test environments.
    var path = app.Environment.WebRootPath is { } webRoot
        ? Path.Combine(webRoot, "app", "index.html")
        : spaIndexPath;
    return Results.File(path, "text/html");
});

// SPA client-side routing fallback: any /app/* path that the static-files
// middleware did not match (no physical file) returns index.html so
// tanstack-router can handle client-side navigation (e.g. /app/grants).
app.MapFallback("/app/{*path}", (HttpContext ctx, IAntiforgery antiforgery) =>
{
    // Re-issue the antiforgery tokens on EVERY SPA shell load so the token is bound to the
    // CURRENT identity (the user lands on /app/* shell routes after login, not /app/signin).
    IssueAntiforgery(ctx, antiforgery);
    return File.Exists(spaIndexPath)
        ? Results.File(spaIndexPath, "text/html")
        : Results.NotFound("SPA not built. Run `dotnet build -c Release` or `npm run build` in apps/Korat.App.");
});
app.MapMagicLinkEndpoints();
app.MapAuthApiEndpoints();
// G1: comprehensive /health with per-component status (Postgres/NATS/Orleans).
Korat.Cloud.Web.HealthEndpoints.MapKoratHealth(app);
// 032 C2: admin ops — envelope rewrap / crypto-shred / audit verify+query (IsAdmin-gated).
Korat.Cloud.Web.Admin.AdminOpsEndpoints.MapAdminOpsEndpoints(app);
app.MapPendingLinkEndpoints();
spaceWebEntry.Map(app);
app.MapSpaceOverviewEndpoints();
app.MapMetaEndpoints();
await app.MapVerifiedDownloadEndpointsAsync(TimeProvider.System);
app.MapMcpServerEndpoints();
// Increment 2 (HTTP MCP OAuth), Task 4: POST .../{id}/reconnect + GET .../oauth/callback/{serverId}.
app.MapMcpOAuthEndpoints();
// Node-visibility-doctor design (2026-07-02): owner-editable note on a node.
app.MapNodeEndpoints();
app.MapAccessRequestEndpoints();
app.MapGrantEndpoints();
app.MapSessionEndpoints();
app.MapCliDeviceEndpoints();
app.MapCliTokenManagementEndpoints();
// Space-MCP inc-2a (Task 2): RFC 9728 protected-resource metadata, path-scoped per Space —
// anonymous, DB-free/anti-enumeration (see ProtectedResourceMetadataEndpoints' class doc).
app.MapProtectedResourceMetadataEndpoints();
// Space-MCP inc-2b (Task 4): open, bounded RFC 7591 DCR — POST /connect/register. Anonymous
// per protocol; per-IP rate-limited + row-capped + body/redirect-count/name-length-capped +
// redirect-URI-policed + korat:mcp-only.
app.MapDcrEndpoints();
// Space-MCP inc-2a (Task 8): owner console — list/revoke OAuth consents (token death +
// SF-6 live-session teardown + audit).
app.MapOAuthConsentEndpoints();
app.MapGrpcService<NodeGatewayService>();

app.Run();

// Fly's `flyctl postgres attach` (and many managed-PG providers) expose the
// connection as a URI: postgres://user:pass@host:5432/db. Npgsql expects key/value
// form. We convert lazily and only when the standard ConnectionStrings:Korat key
// isn't set — production wiring on Fly should use this fall-through.
static string? ConvertDatabaseUrlIfPresent(string? databaseUrl)
{
    if (string.IsNullOrWhiteSpace(databaseUrl))
        return null;
    if (!Uri.TryCreate(databaseUrl, UriKind.Absolute, out var uri))
        return null;
    if (uri.Scheme != "postgres" && uri.Scheme != "postgresql")
        return null;
    var userInfo = uri.UserInfo.Split(':', 2);
    var user = Uri.UnescapeDataString(userInfo[0]);
    var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
    var database = uri.AbsolutePath.TrimStart('/');
    var builder = new System.Text.StringBuilder();
    builder.Append("Host=").Append(uri.Host).Append(';');
    if (uri.Port > 0) builder.Append("Port=").Append(uri.Port).Append(';');
    builder.Append("Database=").Append(database).Append(';');
    builder.Append("Username=").Append(user).Append(';');
    builder.Append("Password=").Append(password).Append(';');
    // Fly MPG / Fly Postgres both require SSL on the public proxy hostname.
    // SSL Mode=Require + Trust Server Certificate=true keeps things working when the
    // managed cert chain isn't in the container's default trust store.
    builder.Append("SSL Mode=Require;Trust Server Certificate=true;");
    return builder.ToString();
}

public partial class Program;
