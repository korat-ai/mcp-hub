using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

// TestServer exercises the library and PostgreSQL with pre-approved test identities.
// The public authorization endpoint and all MCP traffic stay outside this fixture.
public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public Task MemberAccessSeparatesTwoApprovedServicesThroughExchangeAndWithdrawal(bool offline, bool narrowOnRefresh, bool withdrawBeforeRedemption) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            // The bare registration in WithActivationStoreAsync has no endpoint permissions.
            // Complete it with the normal public descriptor before either decision happens.
            var descriptor = SpaceMcpOAuthClientSeeder.BuildDescriptor(new SpaceMcpOAuthOptions
            {
                ClientId = ConsentClientId, DisplayName = "Protocol fixture", RedirectUris = [ConsentCallback]
            });
            var registration = await db.Set<OpenIddictEntityFrameworkCoreApplication>().SingleAsync();
            registration.ConsentType = descriptor.ConsentType;
            registration.Permissions = JsonSerializer.Serialize(descriptor.Permissions);
            registration.Requirements = JsonSerializer.Serialize(descriptor.Requirements);
            registration.ConcurrencyToken = Guid.NewGuid().ToString();
            await db.SaveChangesAsync();
            consent = consent with { ApplicationVersion = registration.ConcurrencyToken,
                Request = consent.Request! with { OfflineAccess = offline } };
            var another = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                row => row.Listing.Id != consent.PublicationId);
            var rightConsent = FreshActivationConsent(consent, clock) with
            {
                PublicationId = another.Listing.Id, Fingerprint = OrganizationPublications.ConsentFingerprint(another)
            };
            var left = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var right = await ApproveForActivationAsync(db, service, owner, member, rightConsent, clock);
            var leftStage = await CommitActivationAsync(first, member, left);
            var rightStage = await CommitActivationAsync(first, member, right);
            var (leftKey, _, _) = await ReadLiveBindingKeyAsync(db, left);
            var (rightKey, _, _) = await ReadLiveBindingKeyAsync(db, right);
            Assert.NotEqual(leftKey.ServerId, rightKey.ServerId);
            Assert.NotEqual(leftKey.AuthorizationId, rightKey.AuthorizationId);
            Assert.Equal(leftKey.ClientId, rightKey.ClientId);
            Assert.Equal(leftKey.AccountId, rightKey.AccountId);
            Assert.Equal(leftKey.SpaceId, rightKey.SpaceId);
            Assert.NotEqual(owner.Identity.User.Value, leftKey.AccountId);

            const string resource = ConsentOrigin + "/mcp";
            var scope = offline ? "korat:mcp offline_access" : "korat:mcp";
            var waiting = new Dictionary<string, (MemberBindingKey Key, ClaimsPrincipal User)>();
            await using var server = MemberProtocolHost(db, second, waiting, scope, resource);
            await server.StartAsync();
            using var client = server.GetTestClient();
            client.BaseAddress = new Uri(ConsentOrigin);
            var validator = server.Services.GetRequiredService<OpenIddictValidationService>();
            var exchange = new MemberExchange(client, waiting, scope, resource, offline, narrowOnRefresh);

            async Task<LiveMemberBinding?> FromValidatedAsync(ClaimsPrincipal identity, string? expectedAudience = null)
            {
                await using var apiScope = second.CreateAsyncScope();
                return await apiScope.ServiceProvider.GetRequiredService<OrganizationPublications>()
                    .ResolveMemberAccessAsync(identity, new Uri(ConsentOrigin), expectedAudience ?? resource, default);
            }

            async Task<LiveMemberBinding> VerifyAsync(string access, MemberBindingKey expected, bool reduced = false)
            {
                var identity = await validator.ValidateAccessTokenAsync(access, default);
                clock.Now = DateTimeOffset.UtcNow;
                Assert.Equal(expected.AccountId.ToString("N"), identity.GetClaim(Claims.Subject));
                Assert.Equal(expected.AuthorizationId, identity.GetAuthorizationId());
                Assert.Equal("member", identity.GetClaim("korat:kind"));
                Assert.Equal(expected.ActivationId.ToString("N"), identity.GetClaim("korat:activation"));
                Assert.Equal(expected.ClientId, identity.GetClaim("korat:client"));
                Assert.Equal(expected.SpaceId, identity.GetClaim("korat:space"));
                Assert.Equal(resource, Assert.Single(identity.GetAudiences()));
                Assert.Equal(expected.ClientId, Assert.Single(identity.GetPresenters()));
                Assert.True(identity.HasScope("korat:mcp"));
                Assert.Equal(offline && !reduced, identity.HasScope(Scopes.OfflineAccess));
                Assert.False(string.IsNullOrWhiteSpace(identity.GetTokenId()));
                var entry = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
                    .Where(row => row.Id == identity.GetTokenId())
                    .Select(row => new { Auth = EF.Property<string>(row, "AuthorizationId"),
                        App = EF.Property<string>(row, "ApplicationId"), row.Status, row.Subject, row.Type })
                    .SingleAsync();
                Assert.Equal(expected.AuthorizationId, entry.Auth);
                Assert.Equal(expected.ApplicationId, entry.App);
                Assert.Equal(Statuses.Valid, entry.Status);
                Assert.Equal(TokenTypeIdentifiers.AccessToken, entry.Type);
                Assert.Equal(identity.GetClaim(Claims.Subject), entry.Subject);
                var binding = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, expected));
                Assert.Equal(resource, binding.Resource);
                Assert.Equal(offline, binding.OfflineAccess);
                var result = await FromValidatedAsync(identity);
                Assert.NotNull(result);
                Assert.Equal(binding, result);
                Assert.Null(await FromValidatedAsync(identity, resource + "/" + expected.SpaceId));
                return binding;
            }

            // The same account, application and Space must keep the other approval usable.
            var b = await exchange.RedeemAsync(rightStage, rightKey, null);
            var originalB = await VerifyAsync(b.Access, rightKey);
            var a = await exchange.RedeemAsync(leftStage, leftKey, withdrawBeforeRedemption
                ? () => service.DecideRequestAsync(member, left.RequestId, left.ApprovedVersion, "withdraw", default)
                : null);
            Assert.Empty(waiting);
            if (withdrawBeforeRedemption)
            {
                Assert.Null(await ResolveLiveBindingForTestAsync(second, leftKey));
                Assert.Equal(originalB, await VerifyAsync(b.Access, rightKey));
                var kept = await exchange.RotateAsync(b.Refresh!);
                Assert.Equal(originalB, await VerifyAsync(kept.Access, rightKey));
                Assert.False(await db.Sessions.AnyAsync());
                await server.StopAsync();
                return;
            }
            var originalA = await VerifyAsync(a.Access, leftKey);
            Assert.NotEqual(originalA.Approval.Grant, originalB.Approval.Grant);
            if (offline)
            {
                Assert.True(!string.IsNullOrEmpty(a.Refresh) && !string.IsNullOrEmpty(b.Refresh));
                a = await exchange.RotateAsync(a.Refresh!);
                Assert.Equal(originalA, await VerifyAsync(a.Access, leftKey, narrowOnRefresh));
            }
            var retained = await validator.ValidateAccessTokenAsync(a.Access, default);
            Assert.Equal(originalA, await FromValidatedAsync(retained));
            await service.DecideRequestAsync(member, left.RequestId, left.ApprovedVersion, "withdraw", default);
            Assert.Null(await FromValidatedAsync(retained));
            Assert.Null(await ResolveLiveBindingForTestAsync(second, leftKey));
            Assert.Equal(originalB, await VerifyAsync(b.Access, rightKey));
            var states = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
                .Where(t => EF.Property<string>(t, "AuthorizationId") == leftKey.AuthorizationId)
                .Select(t => t.Status).ToListAsync();
            Assert.NotEmpty(states);
            Assert.All(states, status => Assert.Equal(Statuses.Revoked, status));
            await Assert.ThrowsAsync<OpenIddictExceptions.ProtocolException>(async () =>
                await validator.ValidateAccessTokenAsync(a.Access, default));
            if (offline)
            {
                await exchange.RotateAsync(a.Refresh!, denied: true);
                var surviving = await exchange.RotateAsync(b.Refresh!);
                Assert.Equal(originalB, await VerifyAsync(surviving.Access, rightKey, narrowOnRefresh));
            }
            Assert.False(await db.Sessions.AnyAsync());
            await server.StopAsync();
        }, secondService: true);

    private static WebApplication MemberProtocolHost(KoratDbContext db, IServiceProvider second,
        Dictionary<string, (MemberBindingKey Key, ClaimsPrincipal User)> waiting, string scope, string resource)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddDbContext<KoratDbContext>(o => o.UseNpgsql(db.Database.GetConnectionString()));
        builder.Services.AddAuthentication();
        builder.Services.AddOpenIddict()
            .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<KoratDbContext>())
            .AddServer(o =>
            {
                o.SetIssuer(new Uri(ConsentOrigin));
                o.SetAuthorizationEndpointUris(ConsentEndpoint).SetTokenEndpointUris("/connect/token");
                o.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
                o.Configure(s => s.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
                o.DisableAudienceValidation().DisableResourceValidation()
                    .IgnoreAudiencePermissions().IgnoreResourcePermissions();
                o.RegisterScopes(KoratOAuthConstants.McpScope, Scopes.OfflineAccess);
                o.UseReferenceAccessTokens().UseReferenceRefreshTokens().SetRefreshTokenReuseLeeway(TimeSpan.Zero);
                o.AddEphemeralSigningKey().AddEphemeralEncryptionKey();
                o.UseAspNetCore().EnableAuthorizationEndpointPassthrough();
            })
            .AddValidation(o => o.UseLocalServer());

        // Each exact synthetic PKCE request can use its already committed decision once.
        // The test fixture connects issuance to the approved principal. It does not
        // exercise the product's authorize endpoint or an atomic sign-in transaction.
        var server = builder.Build();
        server.UseAuthentication();
        server.MapGet(ConsentEndpoint, async (HttpContext context) =>
        {
            var request = context.GetOpenIddictServerRequest();
            if (request?.ClientId != ConsentClientId || request.RedirectUri != ConsentCallback ||
                request.ResponseType != "code" || request.Scope != scope ||
                !request.GetResources().SequenceEqual([resource]) || request.CodeChallengeMethod != "S256" ||
                request.CodeChallenge is null || !waiting.Remove(request.CodeChallenge, out var approved) ||
                await ResolveLiveBindingForTestAsync(second, approved.Key) is null)
            {
                context.Response.StatusCode = 403;
                return;
            }
            await context.SignInAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme, approved.User);
        });
        return server;
    }

    private sealed class MemberExchange(HttpClient client,
        Dictionary<string, (MemberBindingKey Key, ClaimsPrincipal User)> waiting,
        string scope, string resource, bool offline, bool narrowOnRefresh)
    {
        private async Task<(string Access, string? Refresh)> ExchangeAsync(Dictionary<string, string> form, bool denied = false)
        {
            form.Add("client_id", ConsentClientId);
            using var body = new FormUrlEncodedContent(form);
            using var response = await client.PostAsync("/connect/token", body);
            using var data = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var root = data.RootElement;
            if (denied)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.True(root.GetProperty("error").GetString() == "invalid_grant");
                Assert.False(root.TryGetProperty("access_token", out _));
                Assert.False(root.TryGetProperty("refresh_token", out _));
                return ("", null);
            }
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(root.TryGetProperty("error", out _));
            Assert.True(root.TryGetProperty("access_token", out var access));
            Assert.Equal(offline, root.TryGetProperty("refresh_token", out var refresh));
            Assert.False(string.IsNullOrWhiteSpace(access.GetString()));
            return (access.GetString()!, offline ? refresh.GetString() : null);
        }

        public async Task<(string Access, string? Refresh)> RedeemAsync(
            StagedMemberActivation stage, MemberBindingKey key, Func<Task>? beforeExchange)
        {
            var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
            var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = Guid.NewGuid().ToString("N");
            waiting.Add(challenge, (key, stage.Principal));
            var uri = QueryHelpers.AddQueryString(ConsentEndpoint, new Dictionary<string, string?>
            {
                ["client_id"] = ConsentClientId, ["redirect_uri"] = ConsentCallback, ["response_type"] = "code",
                ["scope"] = scope, ["state"] = state, ["resource"] = resource, ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256"
            });
            using var response = await client.GetAsync(uri);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location!;
            Assert.True(location.GetLeftPart(UriPartial.Path) == ConsentCallback);
            var result = QueryHelpers.ParseQuery(location.Query);
            Assert.True(result["state"].Single() == state);
            Assert.True(result["code"].Count == 1 && !string.IsNullOrEmpty(result["code"][0]));
            if (beforeExchange is not null) await beforeExchange();
            return await ExchangeCodeAsync(result["code"].Single()!, verifier, denied: beforeExchange is not null);
        }

        public Task<(string Access, string? Refresh)> ExchangeCodeAsync(string code, string verifier, bool denied = false) =>
            ExchangeAsync(new()
            {
                ["grant_type"] = "authorization_code", ["code"] = code,
                ["code_verifier"] = verifier, ["redirect_uri"] = ConsentCallback
            }, denied);

        public Task<(string Access, string? Refresh)> RotateAsync(string refresh, bool denied = false)
        {
            var form = new Dictionary<string, string>
                { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh };
            if (narrowOnRefresh) form.Add("scope", "korat:mcp");
            return ExchangeAsync(form, denied);
        }
    }
}
