using System.Security.Cryptography.X509Certificates;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using OpenIddict.Abstractions;

namespace Korat.Cloud.Web.Oauth;

internal static class SpaceAuthorizationRegistration
{
    internal static void AddSpaceAuthorization(this WebApplicationBuilder builder, bool useInMemoryStore,
        X509Certificate2? signingCert, bool enableMemberEntry)
    {
        builder.Services.AddOpenIddict()
            .AddCore(opts =>
            {
                opts.UseEntityFrameworkCore(ef =>
                {
                    ef.UseDbContext<KoratDbContext>();
                    // Space-MCP inc-2b (Task 6): the EF Core InMemory provider (Testing env only) does
                    // NOT support EF Core's bulk ExecuteDelete/ExecuteUpdate — verified via decompile:
                    // OpenIddict 7.5.0's net10.0-targeted EF Core application/authorization stores use
                    // ExecuteDeleteAsync by default (OpenIddictEntityFrameworkCoreOptions.
                    // DisableBulkOperations == false), which throws InvalidOperationException against
                    // UseInMemoryDatabase. IOpenIddictApplicationManager.DeleteAsync (the DCR
                    // TTL-reaper's hard-delete, Task 6) is the first caller in this codebase to exercise
                    // that path — prior code only used TryRevokeAsync (an UPDATE). Postgres
                    // (non-Testing) supports bulk delete natively, so this fallback to the row-by-row
                    // Remove()+SaveChangesAsync() path is Testing-only; production keeps the faster
                    // bulk-delete path unchanged.
                    if (useInMemoryStore)
                        ef.DisableBulkOperations();
                });
            })
            .AddServer(opts =>
            {
                // Sub-project 1 scaffolding, ACTIVATED by Space-MCP inc-2a (spec §Pillar C):
                // authorization-code + PKCE + refresh for the per-Space MCP surface. The identity-
                // provider side (openid/email/profile clients) remains future work — nothing here
                // narrows it ([[project_openiddict_keep]]).
                opts.AllowAuthorizationCodeFlow();
                opts.AllowRefreshTokenFlow();                     // SF-7: long-lived MCP connections
                opts.RequireProofKeyForCodeExchange();            // OAuth 2.1 / MCP 2025-06-18: PKCE always

                // Space-MCP inc-2b (Task 1): S256-only PKCE. OpenIddict 7.5.0 seeds
                // OpenIddictServerOptions.CodeChallengeMethods with { "plain", "S256" } (verified
                // grounding #4); removing "plain" narrows BOTH the RFC 8414 advertisement
                // (Discovery.AttachCodeChallengeMethods reads this set) AND the authorization-request
                // validator (ValidateProofKeyForCodeExchangeParameters rejects a plain — or a
                // method-less — code_challenge once "plain" is gone). MCP 2025-06-18 / OAuth 2.1
                // mandate S256; the live-dev smoke caught the default advertising "plain".
                // PostConfigure (OpenIddictServerConfiguration) never re-touches this set, so the
                // removal is final.
                opts.Configure(serverOptions =>
                    serverOptions.CodeChallengeMethods.Remove(OpenIddictConstants.CodeChallengeMethods.Plain));

                opts.SetAuthorizationEndpointUris("/connect/authorize")
                    .SetTokenEndpointUris("/connect/token");

                // Inc-2a dynamic per-Space audience (RFC 8707, BLOCKER-1): the audience is the exact
                // per-Space /mcp/{spaceSeg} URL, which cannot be statically RegisterAudiences/
                // RegisterResources'd — disable 7.x's static validation; the consent handler
                // (KoratAuthorizeEndpoints) is the SINGLE writer of identity.SetResources(...), and
                // the load-bearing audience==path-Space check runs at the resource server
                // (SpaceMcpAuth, Task 6) on every request.
                opts.DisableAudienceValidation();
                opts.DisableResourceValidation();

                // Task 3 build-time correction (the plan's "verified grounding" #2 claim that
                // IgnoreAudiencePermissions()/IgnoreResourcePermissions() are "NOT needed" does not
                // hold under actual runtime behavior — TDD caught it): DisableResourceValidation/
                // DisableAudienceValidation above only turn off the STATIC RegisterAudiences/
                // RegisterResources allow-list. OpenIddict ALSO runs a SEPARATE, always-on
                // per-CLIENT permission check (ValidateResourcePermissions at /connect/authorize,
                // ValidateResourcePermissions + ValidateAudiencePermissions at /connect/token) that
                // rejects any "resource"/audience the client was never explicitly granted an
                // "rsrc:"/"aud:" permission for (ID2192/ID2191) — and a per-Space resource URL can
                // never be statically granted (there are unboundedly many Spaces). Without ignoring
                // these, EVERY authorize/token request carrying a resource parameter is rejected
                // before this app's code ever runs — the whole inc-2a flow is undeliverable. This
                // does NOT weaken BLOCKER-1: the load-bearing per-Space checks are the consent
                // handler's owner-owns-Space check (Task 3) and the resource server's
                // audience==path-Space + consent-Space==path-Space checks (Task 6), neither of which
                // this client-level permission system replaces — it is a coarser, static per-client
                // allow-list orthogonal to the dynamic per-Space authorization this plan implements.
                // Scope permissions (scp:) are DELIBERATELY left enabled — that check is what makes
                // the pre-registered client's korat:mcp-only registration bite at the OpenIddict layer.
                opts.IgnoreResourcePermissions();
                opts.IgnoreAudiencePermissions();

                // SF-6: reference (DB-backed) access + refresh tokens — a console consent-revoke
                // kills them IMMEDIATELY (next /mcp request 401s), instead of self-contained JWTs
                // living out their lifetime. Per-request DB read is cost-parity with the inc-1
                // CliToken path (ValidateWithScopeAsync also hits the DB every request).
                opts.UseReferenceAccessTokens();
                opts.UseReferenceRefreshTokens();
                opts.SetAccessTokenLifetime(TimeSpan.FromHours(1));
                opts.SetRefreshTokenLifetime(TimeSpan.FromDays(14));
                // Strict rotation: rolling refresh tokens are the OpenIddict default; zero reuse
                // leeway means ANY replay of a rotated refresh token trips reuse detection and
                // revokes the authorization's whole token chain (tested in Task 5). MCP clients are
                // single-holder; a tripped client simply re-runs the 401→OAuth flow.
                opts.SetRefreshTokenReuseLeeway(TimeSpan.Zero);

                // The application uses the same certificate for signing and encryption.
                if (signingCert is not null)
                {
                    opts.AddSigningCertificate(signingCert);
                    opts.AddEncryptionCertificate(signingCert);
                }
                else
                {
                    // Dev / test path: ephemeral keys regenerated each boot. Production is guarded in Program.
                    opts.AddDevelopmentSigningCertificate();
                    opts.AddDevelopmentEncryptionCertificate();
                }

                // Preserve registered scopes and request validation. This issuer exposes MCP, not
                // identity claims: do not advertise scopes that its MCP clients cannot request.
                // ChatGPT includes advertised OIDC scopes in its OAuth request by default.
                opts.RegisterScopes(
                    OpenIddictConstants.Scopes.OpenId,
                    OpenIddictConstants.Scopes.Email,
                    OpenIddictConstants.Scopes.Profile,
                    OpenIddictConstants.Scopes.OfflineAccess,
                    KoratOAuthConstants.McpScope);
                opts.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.HandleConfigurationRequestContext>(handler =>
                    handler.UseInlineHandler(context =>
                    {
                        context.Scopes.IntersectWith(new[]
                        {
                            KoratOAuthConstants.McpScope,
                            OpenIddictConstants.Scopes.OfflineAccess,
                        });
                        return default;
                    }).SetOrder(OpenIddict.Server.OpenIddictServerHandlers.Discovery.AttachScopes.Descriptor.Order + 500));

                // Pin the issuer to the canonical public origin when configured (Fly deploys always
                // set Korat:Cli:PublicOrigin — Program enforces it). Off-config
                // (dev/tests) the issuer derives from the request host, matching
                // McpOAuthConnectActionBuilder.ResolveOrigin's fallback.
                var openIddictIssuer = builder.Configuration["Korat:Cli:PublicOrigin"];
                if (!string.IsNullOrWhiteSpace(openIddictIssuer))
                    opts.SetIssuer(new Uri(openIddictIssuer, UriKind.Absolute));

                // Space-MCP inc-2b (Task 2): advertise the RFC 7591 registration_endpoint in the RFC 8414
                // AS-metadata document so a DCR-capable MCP client auto-discovers /connect/register.
                // OpenIddict has no built-in registration endpoint, so we inject it via the discovery
                // pipeline's Metadata bag (verified grounding #5). Gated on the DCR kill switch: when
                // disabled, the field is omitted (and the endpoint 404s), so discovery and enforcement
                // stay consistent. Built from context.Issuer so it matches every other endpoint URL in
                // the same document byte-for-byte.
                {
                    var dcrEnabled = (builder.Configuration.GetSection("Korat:Cloud:SpaceMcpDcr")
                        .Get<SpaceMcpDcrOptions>() ?? new SpaceMcpDcrOptions()).Enabled;
                    if (dcrEnabled)
                    {
                        // Plan-review correction N4: an explicit .SetOrder(...) below is REQUIRED, not
                        // cosmetic. Without it, a custom-added handler defaults to Order=0 (verified by
                        // decompiling OpenIddictServerHandlerDescriptor.Builder — the private _order
                        // field's default). OpenIddict's own built-in Discovery handlers for this SAME
                        // context run at Order ~2.1 BILLION (AttachIssuer = 2_147_383_647, stepping
                        // +1000 per handler up to AttachAdditionalMetadata = 2_147_396_647 — verified via
                        // a throwaway net10.0 probe against the installed 7.5.0 package). Ascending order
                        // runs first, so an unordered handler at 0 would run BEFORE AttachIssuer
                        // populates context.Issuer, silently skipping the `if (context.Issuer is { }
                        // issuer)` guard below and omitting registration_endpoint from every response.
                        // Ordering after the LAST built-in attach handler guarantees Issuer (and
                        // everything else in the document) is already populated when this handler runs.
                        // Р31: refresh-token reuse detection — see RefreshTokenReuseDetector for what the
                        // resulting audit record does and does not prove.
                        opts.AddEventHandler(RefreshTokenReuseDetector.Descriptor);

                        opts.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.HandleConfigurationRequestContext>(handler =>
                            handler.UseInlineHandler(context =>
                            {
                                if (context.Issuer is { } issuer)
                                    // Literal "registration_endpoint": OpenIddict 7.5.0 ships NO DCR, so
                                    // OpenIddictConstants.Metadata has NO RegistrationEndpoint constant
                                    // (verified against the decompiled constants). The wire key is the
                                    // RFC 7591/8414 standard string, pinned by the test's EndsWith assertion.
                                    context.Metadata["registration_endpoint"] =
                                        new OpenIddict.Abstractions.OpenIddictParameter(
                                            new Uri(issuer, KoratOAuthConstants.RegistrationEndpointPath).AbsoluteUri);
                                return default;
                            }).SetOrder(OpenIddict.Server.OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order + 1000));
                    }
                }

                // DCR can already own the reuse detector. Register employee
                // exchange after it, so both paths use one handler.
                if (enableMemberEntry)
                {
                    MemberAuthorizationIssuer.AddTo(opts);
                    opts.Services.AddSingleton<IMemberServicePolicy, MemberServicePolicy>();
                    opts.Services.AddSingleton<IMemberSessionAuthority, MemberSessionAuthority>();
                }
                else
                {
                    // This installation may have served employees previously. Never let
                    // their outstanding authorizations fall through to owner exchange.
                    opts.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.HandleTokenRequestContext>(handler =>
                        handler.UseInlineHandler(context =>
                        {
                            if (context.Principal?.Claims.Any(c => c.Type is OrganizationPublications.MemberKindClaim
                                    or OrganizationPublications.MemberActivationClaim) == true)
                                context.Reject(OpenIddictConstants.Errors.InvalidGrant);
                            return default;
                        }).SetOrder(OpenIddict.Server.OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500));
                }

                var openIddictAspNetCore = opts.UseAspNetCore();
                // Inc-2a: /connect/authorize flows through to KoratAuthorizeEndpoints' minimal-API
                // consent handler (Task 3). The TOKEN endpoint stays passthrough-FREE: OpenIddict's
                // built-in Exchange.AttachPrincipal reuses the code/refresh principal (verified
                // grounding #3), and the consent identity is already complete.
                openIddictAspNetCore.EnableAuthorizationEndpointPassthrough();
                if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"))
                {
                    // The integration-test HttpClient (and local Kestrel) runs plain HTTP; OpenIddict
                    // rejects non-HTTPS endpoints by default. Prod stays HTTPS-only (flag not set).
                    openIddictAspNetCore.DisableTransportSecurityRequirement();
                }
            })
            .AddValidation(opts =>
            {
                // Inc-2a resource-server side (spec §Pillar C "UseLocalServer"): shares the local
                // server's signing/encryption credentials + EF token stores, so reference access
                // tokens validate (and die on revocation) in-process. Consumed DIRECTLY via
                // OpenIddictValidationService.ValidateAccessTokenAsync in SpaceMcpAuth (Task 6) —
                // no ASP.NET authentication-scheme registration (this app does manual auth;
                // UseAspNetCore() is deliberately omitted). No AddAudiences(): the audience check is
                // dynamic per-Space and OURS (BLOCKER-1), not a static allow-list.
                opts.UseLocalServer();
            });
    }
}
