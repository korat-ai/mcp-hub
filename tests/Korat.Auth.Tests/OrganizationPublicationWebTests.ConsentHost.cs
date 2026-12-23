using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string ConsentClientId = "synthetic-consent-app";
    private const string ConsentCallback = "https://client.example.test/oauth/callback";
    private const string ConsentEndpoint = "/connect/authorize";
    private const string ConsentOrigin = "https://hub.example.test";

    private static Task<WebApplication> StartConsentHostAsync(string connection, bool enabled = true,
        TimeProvider? clock = null, IDataProtectionProvider? keys = null, bool sharingEnabled = true,
        ICatalogSpaceReader? catalog = null, bool issuance = false, Action<OpenIddictServerBuilder>? configureServer = null,
        Func<HttpContext, Task>? onStarting = null, IInterceptor? observer = null, string? initialMigration = null,
        bool observeMemberTools = false) =>
        StartAsync(connection, clock, observer, catalog, sharingEnabled, onStarting: onStarting,
            initialMigration: initialMigration, configureConsent: builder =>
        {
            builder.Configuration["Organizations:MemberConsentEnabled"] = enabled.ToString();
            if (keys != null) builder.Services.AddSingleton(keys);
            builder.Services.Configure<CliOptions>(options => options.PublicOrigin = ConsentOrigin);
            builder.Services.AddScoped<IMetadataRepository, EfMetadataRepository>();
            builder.Services.AddSingleton(DispatchProxy.Create<IClusterClient, NoCluster>());
            builder.Services.AddScoped<SpaceSlugService>();
            builder.Services.AddScoped<MemberConsentWorkflow>();
            if (observeMemberTools) builder.Services.AddSingleton<MemberToolObserver>();
            builder.Services.AddBrowserAuthorizationProtection();
            builder.Services.AddOpenIddict()
                .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<KoratDbContext>())
                .AddServer(options =>
                {
                    options.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
                    options.RequireProofKeyForCodeExchange();
                    options.Configure(server => server.CodeChallengeMethods.Remove(OpenIddictConstants.CodeChallengeMethods.Plain));
                    options.SetAuthorizationEndpointUris(ConsentEndpoint).SetTokenEndpointUris("/connect/token");
                    options.DisableAudienceValidation().DisableResourceValidation()
                        .IgnoreResourcePermissions().IgnoreAudiencePermissions();
                    options.RegisterScopes(KoratOAuthConstants.McpScope, OpenIddictConstants.Scopes.OfflineAccess);
                    options.SetIssuer(new Uri(ConsentOrigin));
                    options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
                    options.UseAspNetCore().EnableAuthorizationEndpointPassthrough();
                    if (issuance) MemberAuthorizationIssuer.AddTo(options);
                    configureServer?.Invoke(options);
                });
        });

    // Only raw Space IDs and the shared address are used. A grain call would invalidate the test.
    public class NoCluster : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("Unexpected cluster call in a consent test.");
    }

    private static async Task RegisterConsentClientAsync(WebApplication app, string id = ConsentClientId, bool dcr = false)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var registration = SpaceMcpOAuthClientSeeder.BuildDescriptor(new SpaceMcpOAuthOptions
        {
            ClientId = id, DisplayName = "Synthetic editor", RedirectUris = [ConsentCallback]
        });
        if (dcr) registration.Properties[KoratOAuthConstants.DcrMarkerProperty] = JsonSerializer.SerializeToElement(true);
        await manager.CreateAsync(registration);
    }

    private static string ConsentUrl(string? spaceId = null, string client = ConsentClientId) =>
        QueryHelpers.AddQueryString(ConsentEndpoint, new Dictionary<string, string?>
        {
            ["client_id"] = client, ["redirect_uri"] = ConsentCallback, ["response_type"] = "code",
            ["scope"] = KoratOAuthConstants.McpScope, ["state"] = Guid.NewGuid().ToString("N"),
            ["resource"] = ConsentOrigin + "/mcp" + (spaceId is null ? "" : "/" + spaceId),
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))
        });

    private static async Task<Guid> ShareForConsentAsync(WebApplication app, Account owner, Account reviewer,
        Account recipient, string organization)
    {
        var space = await EnableAsync(owner, organization);
        var review = await InviteAsync(owner, space, reviewer);
        var member = await InviteAsync(owner, space, recipient);
        await AddSourceAsync(app, space.SpaceId);
        var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, member));
        Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
        return id;
    }

    private static HttpClient ConsentBrowser(WebApplication app, Account account)
    {
        var client = OrganizationSsoHost.CreateClient(app);
        client.BaseAddress = new Uri(ConsentOrigin);
        // Simulate standard browser forms, never copy the API's X-XSRF-TOKEN header.
        client.DefaultRequestHeaders.Add("Cookie", account.Client.DefaultRequestHeaders.GetValues("Cookie").Single());
        return client;
    }
}
