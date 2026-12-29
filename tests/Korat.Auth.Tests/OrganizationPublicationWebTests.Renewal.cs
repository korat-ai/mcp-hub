using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RenewalRequiresLiveMembershipAndAssignmentEvenWhenOAuthRowsAreValid(
        bool suspendMembership, bool exchangeBeforeChange) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var organization = space.OrganizationId!.Value;
            var directory = new EfOrganizationDirectory(
                writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock);
            await using var db = Database(writer);
            var directoryDeadline = await PrepareDirectoryAsync(db,
                writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock, organization, reviewer, employee);
            var directoryConfig = await ReadRenewalDirectoryConfigurationAsync(db, organization);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment);
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var code = await ConfirmRenewalAsync(browser, approval);
            await AssertConfirmationCommittedAsync(reader.Services, approval, code.Value);

            var input = code.Value;
            var inputType = TokenTypeIdentifiers.Private.AuthorizationCode;
            if (exchangeBeforeChange)
            {
                var result = await ExchangeRenewalCodeAsync(tokenClient, code);
                AssertRenewalSuccess(result, offline: true);
                input = result.Refresh!;
                inputType = TokenTypeIdentifiers.RefreshToken;
            }

            var before = await ReadLiveRenewalInputAsync(reader, input, inputType, employee.Id);
            var family = await ReadRenewalFamilyIdsAsync(reader, before.AuthorizationId);
            if (suspendMembership)
                await directory.ApplyAsync(Guid.NewGuid(), new SuspendDirectoryObject(directoryConfig.Source, 2, "e"));
            else
                Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke",
                    new Operation(owner.Id, Guid.NewGuid())));

            Assert.True(clock.Now < directoryDeadline);
            var after = await ReadLiveRenewalInputAsync(reader, input, inputType, employee.Id);
            Assert.Equal(before, after);
            var denied = exchangeBeforeChange
                ? await RotateRenewalAsync(tokenClient, input)
                : await ExchangeRenewalCodeAsync(tokenClient, code);
            AssertRenewalDenied(denied);
            Assert.Equal(family, await ReadRenewalFamilyIdsAsync(reader, before.AuthorizationId));
            Assert.Equal(exchangeBeforeChange ? 1 : 0, await CountRenewalRefusalsAsync(reader));
        });

    private static async Task<DirectoryConfiguration> ReadRenewalDirectoryConfigurationAsync(KoratDbContext db, Guid organization)
    {
        using var state = JsonDocument.Parse(await db.Database.SqlQuery<string>($"""
            SELECT "StateJson" AS "Value" FROM "Organizations" WHERE "Id" = {organization}
            """).SingleAsync());
        return state.RootElement.GetProperty("Configuration").Deserialize<DirectoryConfiguration>()!;
    }

    private static async Task<Guid> PublishForRenewalAsync(Account owner, Account reviewer,
        Guid reviewAssignment, Guid employeeAssignment, string? serverId = null)
    {
        var publication = await SubmitAsync(owner, owner, await AssignmentAsync(owner, reviewAssignment, employeeAssignment, serverId: serverId));
        Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
        return publication;
    }

    private static async Task<RequestRow> RequestRenewalApprovalAsync(HttpClient browser, Account owner,
        Account employee, Guid publication, bool offline, string clientId = ConsentClientId, int option = 0,
        Func<RequestRow, Task>? approve = null)
    {
        var (url, _) = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline, clientId: clientId);
        await SubmitServiceRequestAsync(browser, option, url);
        var request = Assert.Single((await ReadRequestsAsync(owner)).Received,
            r => r.PublicationId == publication && r.EmployeeId == employee.Id && r.Status == "pending");
        Assert.Equal(clientId, request.ClientId);
        if (approve is null)
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, request, "approve"));
        else
            await approve(request);
        var approval = Assert.Single((await ReadRequestsAsync(employee)).Sent, r => r.Id == request.Id);
        Assert.Equal("approved", approval.Status);
        Assert.Equal(offline, approval.OfflineAccess);
        return approval;
    }

    private static async Task<RenewalCode> ConfirmRenewalAsync(HttpClient browser, RequestRow approval)
    {
        var (url, verifier) = BeginRenewalAuthorization(approval.Resource, approval.OfflineAccess, clientId: approval.ClientId);
        var form = await ConfirmationFormAsync(browser, url);
        using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
        return ReadRenewalCode(response, form, verifier);
    }

    private static (string Url, string Verifier) BeginRenewalAuthorization(string resource, bool offline,
        bool omitRedirect = false, string clientId = ConsentClientId)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var scope = offline ? $"{KoratOAuthConstants.McpScope} {Scopes.OfflineAccess}" : KoratOAuthConstants.McpScope;
        var url = QueryHelpers.AddQueryString(ConsentEndpoint, new Dictionary<string, string?>
        {
            ["client_id"] = clientId, ["redirect_uri"] = omitRedirect ? null : ConsentCallback, ["response_type"] = "code",
            ["scope"] = scope, ["state"] = Guid.NewGuid().ToString("N"), ["resource"] = resource,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256"
        });
        return (url, verifier);
    }

    private static RenewalCode ReadRenewalCode(HttpResponseMessage response, PageForm form, string verifier)
    {
        AssertConsentCallback(response, form.Hidden["state"]);
        return new(QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].Single()!, verifier);
    }

    private sealed record RenewalCode(string Value, string Verifier)
    {
        public override string ToString() => nameof(RenewalCode);
    }

    private sealed record RenewalResponse(System.Net.HttpStatusCode Status, string? Error,
        string? Access, string? Refresh, bool HasAccess, bool HasRefresh, bool HasUnexpectedCredential)
    {
        public override string ToString() => nameof(RenewalResponse);
    }

    private static Task<RenewalResponse> ExchangeRenewalCodeAsync(HttpClient client, RenewalCode code,
        string clientId = ConsentClientId) =>
        SendRenewalTokenRequestAsync(client, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code.Value,
            ["code_verifier"] = code.Verifier, ["redirect_uri"] = ConsentCallback
        }, clientId);

    private static Task<RenewalResponse> RotateRenewalAsync(HttpClient client, string refresh, bool narrow = false)
    {
        var fields = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh };
        if (narrow) fields.Add("scope", KoratOAuthConstants.McpScope);
        return SendRenewalTokenRequestAsync(client, fields);
    }

    private static async Task<RenewalResponse> SendRenewalTokenRequestAsync(HttpClient client,
        Dictionary<string, string> fields, string clientId = ConsentClientId)
    {
        fields.Add("client_id", clientId);
        using var body = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync("/connect/token", body);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = document.RootElement;
        var hasAccess = root.TryGetProperty("access_token", out var access);
        var hasRefresh = root.TryGetProperty("refresh_token", out var refresh);
        return new(response.StatusCode, root.TryGetProperty("error", out var error) ? error.GetString() : null,
            hasAccess ? access.GetString() : null, hasRefresh ? refresh.GetString() : null,
            hasAccess, hasRefresh, root.TryGetProperty("id_token", out _) || root.TryGetProperty("code", out _));
    }

    private static void AssertRenewalSuccess(RenewalResponse response, bool offline)
    {
        Assert.Equal(OK, response.Status);
        Assert.True(response.Error is null);
        Assert.True(response.HasAccess && !string.IsNullOrWhiteSpace(response.Access));
        Assert.Equal(offline, response.HasRefresh);
        Assert.Equal(offline, !string.IsNullOrWhiteSpace(response.Refresh));
        Assert.False(response.HasUnexpectedCredential);
    }

    private static void AssertRenewalDenied(RenewalResponse response)
    {
        Assert.Equal(BadRequest, response.Status);
        Assert.True(response.Error == Errors.InvalidGrant);
        Assert.False(response.HasAccess || response.HasRefresh || response.HasUnexpectedCredential);
    }

    private sealed record RenewalInput(string AuthorizationId, string TokenId, int TokenCount);

    private static async Task<RenewalInput> ReadLiveRenewalInputAsync(WebApplication host, string reference,
        string type, Guid account)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var token = await manager.FindByReferenceIdAsync(reference);
        Assert.True(token is not null);
        var tokenId = await manager.GetIdAsync(token);
        var stored = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
            .Where(t => t.Id == tokenId)
            .Select(t => new
            {
                t.Id, t.Type, t.Status, t.RedemptionDate, t.CreationDate, t.ExpirationDate, t.Subject,
                AuthorizationId = t.Authorization!.Id, t.Application!.ClientId
            })
            .SingleAsync();
        Assert.Equal(type, stored.Type);
        Assert.Equal(Statuses.Valid, stored.Status);
        Assert.Null(stored.RedemptionDate);
        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        Assert.True(stored.CreationDate <= now && now < stored.ExpirationDate);
        Assert.Equal(ConsentClientId, stored.ClientId);
        Assert.Equal(account.ToString("N"), stored.Subject);
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AsNoTracking()
            .SingleAsync(a => a.Id == stored.AuthorizationId);
        Assert.Equal(stored.Subject, authorization.Subject);
        Assert.Equal(Statuses.Valid, authorization.Status);
        var authorizationId = Assert.IsType<string>(authorization.Id);
        var persistedId = Assert.IsType<string>(stored.Id);
        return new(authorizationId, persistedId, await CountRenewalFamilyAsync(host, authorizationId));
    }

    private static async Task<string[]> ReadRenewalFamilyIdsAsync(WebApplication host, string authorization)
    {
        await using var db = Database(host);
        return await db.Set<OpenIddictEntityFrameworkCoreToken>().Where(t => t.Authorization!.Id == authorization)
            .OrderBy(t => t.Id).Select(t => t.Id!).ToArrayAsync();
    }

    private static async Task<int> CountRenewalFamilyAsync(WebApplication host, string authorization)
    {
        await using var db = Database(host);
        return await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync(t => t.Authorization!.Id == authorization);
    }

    private static async Task<int> CountRenewalRefusalsAsync(WebApplication host)
    {
        await using var db = Database(host);
        return await db.AuditEvents.CountAsync(e => e.Action == AuditActions.OAuthRefreshRejected);
    }

    private static HttpClient CreateRenewalClient(WebApplication host)
    {
        var client = OrganizationSsoHost.CreateClient(host);
        client.BaseAddress = new Uri(ConsentOrigin);
        return client;
    }

    private static Task WithRenewalHostsAsync(Func<WebApplication, WebApplication, ReviewClock, Task> run,
        Action<OpenIddictServerBuilder>? configure = null, IInterceptor? observer = null,
        string? initialMigration = null, bool observeMemberTools = false) =>
        WithFreshDatabaseAsync(async connection =>
        {
            using var signing = RSA.Create(2048);
            using var encryption = RSA.Create(2048);
            var keys = new EphemeralDataProtectionProvider();
            var clock = new ReviewClock();
            void Protocol(OpenIddictServerBuilder options)
            {
                ConfigureRenewalProtocol(options, signing, encryption);
                options.Configure(server => server.TimeProvider = clock);
                configure?.Invoke(options);
            }

            await using var a = await StartConsentHostAsync(connection, clock: clock, keys: keys,
                issuance: true, configureServer: Protocol, observer: observer, initialMigration: initialMigration,
                observeMemberTools: observeMemberTools);
            await using var b = await StartConsentHostAsync(connection, clock: clock, keys: keys,
                issuance: true, configureServer: Protocol, observer: observer, initialMigration: initialMigration,
                observeMemberTools: observeMemberTools);
            if (initialMigration is TransferMigration or OpeningCoverageMigration)
            {
                await using var db = Database(a);
                await AddOwnerColumnsForMemberFixtureAsync(db);
            }
            a.Configuration[RequestSwitch] = b.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(a);
            await run(a, b, clock);
        });

    private static void ConfigureRenewalProtocol(OpenIddictServerBuilder options, RSA signing, RSA encryption)
    {
        options.Configure(o =>
        {
            o.SigningCredentials.Clear();
            o.EncryptionCredentials.Clear();
        });
        options.AddSigningKey(new RsaSecurityKey(signing));
        options.AddEncryptionKey(new RsaSecurityKey(encryption));
        options.UseReferenceAccessTokens().UseReferenceRefreshTokens().SetRefreshTokenReuseLeeway(TimeSpan.Zero);
        options.Services.AddOpenIddict().AddValidation(o => o.UseLocalServer());
    }
}
