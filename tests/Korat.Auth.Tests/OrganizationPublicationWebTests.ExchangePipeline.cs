using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using Token = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreToken;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public void ExchangePipelineRequiresAllBoundariesInLibraryOrder()
    {
        var capture = MemberTokenExchange.CaptureDescriptor;
        var begin = MemberTokenExchange.BeginDescriptor;
        var commit = MemberTokenExchange.CommitDescriptor;
        var guard = MemberTokenExchange.GuardDescriptor;
        var write = MemberTokenExchange.WriteDescriptor;
        Assert.True(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order < capture.Order);
        Assert.True(OpenIddictServerHandlers.ValidateSignInDemand.Descriptor.Order < begin.Order);
        Assert.True(begin.Order < OpenIddictServerHandlers.RedeemTokenEntry.Descriptor.Order);
        Assert.True(OpenIddictServerHandlers.AttachSignInParameters.Descriptor.Order < commit.Order);
        Assert.True(commit.Order < OpenIddictServerHandlers.Exchange.ApplyTokenResponse<ProcessSignInContext>.Descriptor.Order);
        Assert.True(OpenIddictServerHandlers.Exchange.NormalizeErrorResponse.Descriptor.Order < guard.Order);
        var status = OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyTokenResponseContext>.Descriptor;
        Assert.True(guard.Order < status.Order && status.Order < write.Order);
        Assert.True(write.Order < OpenIddictServerAspNetCoreHandlers.ProcessJsonResponse<ApplyTokenResponseContext>.Descriptor.Order);

        foreach (var missing in new[] { capture, begin, commit, guard, write })
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpenIddict().AddCore(o => o.UseEntityFrameworkCore().UseDbContext<KoratDbContext>())
                .AddServer(o =>
                {
                    o.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
                    o.SetAuthorizationEndpointUris(ConsentEndpoint).SetTokenEndpointUris("/connect/token");
                    o.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
                    o.UseAspNetCore();
                    MemberAuthorizationIssuer.AddTo(o);
                    o.RemoveEventHandler(missing);
                });
            using var provider = services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>();
            Assert.Throws<OptionsValidationException>(() => options.CurrentValue);
        }
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("cancel")]
    [InlineData("early-start")]
    [InlineData("change-output")]
    [InlineData("exception-before")]
    [InlineData("exception-after")]
    public Task ExchangePipelineRefusesOnceAndReleasesTheTransaction(string fault)
    {
        var invoked = 0;
        var after = fault == "exception-after";
        return WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var client = CreateRenewalClient(second);
            var code = await ConfirmRenewalOwnerAsync(first, owner, ConsentOrigin + "/mcp/" + owner.PrivateSpaceId, true);
            // A wrong verifier is rejected by the library before dispatch.
            AssertRenewalDenied(await ExchangeRenewalCodeAsync(client, code with { Verifier = new string('C', 64) }));
            Assert.Equal(0, await CountRenewalRefusalsAsync(first));
            var issued = await ExchangeRenewalCodeAsync(client, code);
            AssertRenewalSuccess(issued, true);
            var input = await ReadLiveRenewalInputAsync(first, issued.Refresh!, TokenTypeIdentifiers.RefreshToken, owner.Id);
            if (fault.StartsWith("exception", StringComparison.Ordinal))
                await Assert.ThrowsAsync<IOException>(() => RotateRenewalAsync(client, issued.Refresh!));
            else if (fault == "early-start")
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RotateRenewalAsync(client, issued.Refresh!));
                Assert.Equal("Premature token response.", error.Message);
            }
            else if (fault == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RotateRenewalAsync(client, issued.Refresh!));
            else
                AssertRenewalDenied(await RotateRenewalAsync(client, issued.Refresh!));

            Assert.Equal(1, invoked);
            Assert.Equal(1, await CountRenewalRefusalsAsync(first));
            await using var db = Database(first);
            var rows = await db.Set<Token>().AsNoTracking().Where(t => t.Authorization!.Id == input.AuthorizationId)
                .Select(t => new { t.Id, t.Status }).ToArrayAsync();
            Assert.Equal(input.TokenCount + (after ? 2 : 0), rows.Length);
            Assert.Equal(after ? Statuses.Redeemed : Statuses.Valid, rows.Single(t => t.Id == input.TokenId).Status);
            Assert.Equal(after ? 2 : 0, rows.Count(t => t.Status == Statuses.Revoked));
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "OpenIddictTokens" WHERE "Id" = {input.TokenId} FOR UPDATE NOWAIT""");
        }, options =>
        {
            // A host may already have registered the ordinary protocol detector.
            options.AddEventHandler(RefreshTokenReuseDetector.Descriptor);
            options.AddEventHandler<ProcessSignInContext>(h => h
                .SetOrder(MemberTokenExchange.CommitDescriptor.Order - 10).UseInlineHandler(context =>
                {
                    if (context.Request.IsRefreshTokenGrantType())
                    {
                        invoked++;
                        switch (fault)
                        {
                            case "early-start": return new(context.Transaction.GetHttpRequest()!.HttpContext.Response.StartAsync());
                            case "reject": context.Reject(Errors.InvalidGrant); break;
                            case "cancel": context.Transaction.GetHttpRequest()!.HttpContext.RequestAborted = new(true); break;
                            case "change-output": context.Response.AccessToken = context.Response.RefreshToken; break;
                            case "exception-before": throw new IOException();
                        }
                    }
                    return ValueTask.CompletedTask;
                }));
            if (after)
                options.AddEventHandler<ApplyTokenResponseContext>(h => h
                    .SetOrder(MemberTokenExchange.GuardDescriptor.Order + 10).UseInlineHandler(context =>
                    {
                        if (context.Request?.IsRefreshTokenGrantType() == true) throw new IOException();
                        return ValueTask.CompletedTask;
                    }));
        });
    }
}
