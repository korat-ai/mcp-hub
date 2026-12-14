using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task MemberConfirmationRedeemsOnAnotherHostAndRechecksWithdrawal(bool offline, bool withdrawBeforeExchange) =>
        WithFreshDatabaseAsync(async connection =>
        {
            // Independent scopes, managers and caches. Only the database, test
            // signing/encryption keys, issuer and browser protection ring are shared.
            using var signing = RSA.Create(2048);
            using var encryption = RSA.Create(2048);
            var keys = new EphemeralDataProtectionProvider();
            void Protocol(OpenIddictServerBuilder options)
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

            await using var a = await StartConsentHostAsync(connection, keys: keys, issuance: true, configureServer: Protocol);
            await using var b = await StartConsentHostAsync(connection, keys: keys, issuance: true, configureServer: Protocol);
            a.Configuration[RequestSwitch] = b.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(a);
            using var owner = await SignInAsync(a, "owner");
            using var employee = await SignInAsync(a, "employee");
            using var browser = ConsentBrowser(a, employee);
            var scope = offline ? "korat:mcp offline_access" : "korat:mcp";
            var initial = ConsentUrl().Replace("scope=korat%3Amcp", "scope=" + Uri.EscapeDataString(scope));
            var approval = await ApproveConfirmationAsync(a, owner, employee, browser, initial);
            var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
            var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var url = QueryHelpers.AddQueryString(ConsentEndpoint, new Dictionary<string, string?>
            {
                ["client_id"] = ConsentClientId, ["redirect_uri"] = ConsentCallback, ["response_type"] = "code",
                ["scope"] = scope, ["state"] = Guid.NewGuid().ToString("N"), ["resource"] = approval.Resource,
                ["code_challenge"] = challenge, ["code_challenge_method"] = "S256"
            });
            var form = await ConfirmationFormAsync(browser, url);
            using var response = await PostConsentAsync(browser, form.Submit("member_activate", null));
            AssertConsentCallback(response, form.Hidden["state"]);
            var code = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].Single()!;
            await AssertConfirmationCommittedAsync(b.Services, approval, code);

            using var clientA = a.GetTestClient();
            using var clientB = b.GetTestClient();
            clientA.BaseAddress = clientB.BaseAddress = new Uri(ConsentOrigin);
            var exchange = new MemberExchange(clientB, [], scope, approval.Resource, offline, false);
            if (withdrawBeforeExchange)
            {
                Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
                await exchange.ExchangeCodeAsync(code, verifier, denied: true);
                return;
            }

            async Task<LiveMemberBinding?> ResolveAsync(IServiceProvider services, ClaimsPrincipal principal)
            {
                await using var read = services.CreateAsyncScope();
                return await read.ServiceProvider.GetRequiredService<OrganizationPublications>()
                    .ResolveMemberAccessAsync(principal, new Uri(ConsentOrigin), approval.Resource, default);
            }

            var result = await exchange.ExchangeCodeAsync(code, verifier);
            var validator = a.Services.GetRequiredService<OpenIddictValidationService>();
            var validated = await validator.ValidateAccessTokenAsync(result.Access, default);
            var binding = Assert.IsType<LiveMemberBinding>(await ResolveAsync(a.Services, validated));
            Assert.Equal(approval.PublicationId, binding.PublicationId);
            Assert.Equal(employee.Id, binding.Key.AccountId);
            Assert.NotEqual(owner.Id, binding.Key.AccountId);
            Assert.Equal(offline, binding.OfflineAccess);
            Assert.Equal(binding, await ResolveAsync(b.Services, validated));
            if (offline)
            {
                var rotate = new MemberExchange(clientA, [], scope, approval.Resource, true, false);
                result = await rotate.RotateAsync(result.Refresh!);
                var second = b.Services.GetRequiredService<OpenIddictValidationService>();
                validated = await second.ValidateAccessTokenAsync(result.Access, default);
                Assert.Equal(binding, await ResolveAsync(b.Services, validated));
            }
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
            Assert.Null(await ResolveAsync(a.Services, validated));
            Assert.Null(await ResolveAsync(b.Services, validated));
            if (offline) await exchange.RotateAsync(result.Refresh!, denied: true);
            await using var db = Database(b);
            Assert.False(await db.Sessions.AnyAsync());
        });
}
