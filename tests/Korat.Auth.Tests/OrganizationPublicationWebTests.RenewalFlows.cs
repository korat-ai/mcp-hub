using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenewalHonorsTheApprovedMemberScopesAcrossHosts(bool offline) =>
        WithRenewalHostsAsync(async (first, second, _) =>
        {
            // Reverse the browser host for the offline case.
            var browserHost = offline ? second : first;
            var otherHost = offline ? first : second;
            using var owner = await SignInAsync(browserHost, "owner");
            using var employee = await SignInAsync(browserHost, "employee");
            using var browser = ConsentBrowser(browserHost, employee);
            using var a = CreateRenewalClient(browserHost);
            using var b = CreateRenewalClient(otherHost);
            var initial = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline);
            var approval = await ApproveConfirmationAsync(browserHost, owner, employee, browser, initial.Url);
            Assert.Equal(offline, approval.OfflineAccess);
            var code = await ConfirmRenewalAsync(browser, approval);
            await AssertConfirmationCommittedAsync(otherHost.Services, approval, code.Value);

            var redeemed = await ExchangeRenewalCodeAsync(b, code);
            AssertRenewalSuccess(redeemed, offline);
            var binding = await ValidateRenewalMemberAsync(browserHost, redeemed.Access!, approval, offline);
            Assert.Equal(employee.Id, binding.Key.AccountId);
            Assert.NotEqual(owner.Id, binding.Key.AccountId);
            if (!offline) return;

            var narrowed = await RotateRenewalAsync(a, redeemed.Refresh!, narrow: true);
            AssertRenewalSuccess(narrowed, offline: true);
            Assert.True(redeemed.Refresh != narrowed.Refresh);
            Assert.Equal(binding, await ValidateRenewalMemberAsync(otherHost, narrowed.Access!, approval, accessOffline: false));

            var rotated = await RotateRenewalAsync(b, narrowed.Refresh!);
            AssertRenewalSuccess(rotated, offline: true);
            Assert.True(narrowed.Refresh != rotated.Refresh && redeemed.Refresh != rotated.Refresh);
            Assert.Equal(binding, await ValidateRenewalMemberAsync(browserHost, rotated.Access!, approval, accessOffline: true));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenewalPreservesTheOwnersSharedAndFixedConnection(bool fixedUrl) =>
        WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            var resource = ConsentOrigin + "/mcp" + (fixedUrl ? "/" + owner.PrivateSpaceId : "");
            var code = await ConfirmRenewalOwnerAsync(first, owner, resource, fixedUrl);
            var redeemed = await ExchangeRenewalCodeAsync(b, code);
            AssertRenewalSuccess(redeemed, offline: true);
            var initial = await ValidateRenewalOwnerAsync(first, owner, resource, redeemed.Access!);
            var rotated = await RotateRenewalAsync(a, redeemed.Refresh!);
            AssertRenewalSuccess(rotated, offline: true);
            Assert.True(redeemed.Refresh != rotated.Refresh);
            Assert.Equal(initial, await ValidateRenewalOwnerAsync(second, owner, resource, rotated.Access!));
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RenewalOwnerMayUseTheOnlyRegisteredCallback(bool fixedUrl, bool repeatCallback) =>
        WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            var resource = ConsentOrigin + "/mcp" + (fixedUrl ? "/" + owner.PrivateSpaceId : "");
            var code = await ConfirmRenewalOwnerAsync(first, owner, resource, fixedUrl, omitRedirect: true);
            var redeemed = repeatCallback ? await ExchangeRenewalCodeAsync(b, code) :
                await SendRenewalTokenRequestAsync(b, new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = code.Value, ["code_verifier"] = code.Verifier
                });
            AssertRenewalSuccess(redeemed, offline: true);
            var authorization = await ValidateRenewalOwnerAsync(first, owner, resource, redeemed.Access!);
            var renewed = await RotateRenewalAsync(a, redeemed.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            Assert.Equal(authorization, await ValidateRenewalOwnerAsync(second, owner, resource, renewed.Access!));
        });

    [Theory]
    [InlineData("different-exchange")]
    [InlineData("changed-registration")]
    [InlineData("now-ambiguous")]
    public Task RenewalOwnerImplicitCallbackCannotFollowAChangedRegistration(string change) =>
        WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            const string resource = ConsentOrigin + "/mcp";
            const string alternate = "https://client.example.test/other";
            var code = await ConfirmRenewalOwnerAsync(first, owner, resource, fixedUrl: false, omitRedirect: true);
            if (change == "different-exchange")
            {
                var result = await SendRenewalTokenRequestAsync(b, new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = code.Value,
                    ["code_verifier"] = code.Verifier, ["redirect_uri"] = alternate
                });
                AssertRenewalDenied(result);
                return;
            }

            var initial = await ExchangeRenewalCodeAsync(b, code);
            AssertRenewalSuccess(initial, offline: true);
            var before = await ReadLiveRenewalInputAsync(first, initial.Refresh!, TokenTypeIdentifiers.RefreshToken, owner.Id);
            await using var scope = second.Services.CreateAsyncScope();
            await SpaceMcpOAuthClientSeeder.UpsertAsync(scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>(),
                new SpaceMcpOAuthOptions
                {
                    ClientId = ConsentClientId, DisplayName = "Synthetic editor",
                    RedirectUris = change == "now-ambiguous" ? [ConsentCallback, alternate] : [alternate]
                }, CancellationToken.None);
            AssertRenewalDenied(await RotateRenewalAsync(a, initial.Refresh!));
            Assert.Equal(before.TokenCount, await CountRenewalFamilyAsync(first, before.AuthorizationId));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenewalAfterAssignmentReplacementRequiresFreshApprovalAndKeepsIndependentConnections(bool rejoin) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var employeeBrowser = ConsentBrowser(writer, employee);
            using var colleagueBrowser = ConsentBrowser(writer, colleague);
            using var a = CreateRenewalClient(writer);
            using var b = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            await using var db = Database(writer);
            var config = await ReadRenewalDirectoryConfigurationAsync(db, space.OrganizationId!.Value);
            var directory = new EfOrganizationDirectory(
                writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock);
            var target = new DirectoryPerson("e", new(new(employee.Id), config.Issuer, "employee"), null, [], true);
            var people = new DirectoryPerson[]
            {
                target, new("r", new(new(reviewer.Id), config.Issuer, "reviewer"), null, [], true),
                new("c", new(new(colleague.Id), config.Issuer, "colleague"), null, [], true)
            };
            Task ImportAsync(long revision) => directory.ApplyAsync(Guid.NewGuid(),
                new ReconcileDirectory(config.Source, revision, clock.Now, [], [], [new(config.Source, revision, 1, 1, [.. people])]));
            await ImportAsync(1);
            var originalSession = await directory.SignInAsync(config.Source.Organization, target.Identity);
            Assert.NotNull(originalSession);
            var review = await InviteAsync(owner, space, reviewer);
            var originalAssignment = await InviteAsync(owner, space, employee);
            var colleagueAssignment = await InviteAsync(owner, space, colleague);
            var primary = await AddSourceAsync(writer, space.SpaceId);
            var originalPublication = await PublishForRenewalAsync(owner, reviewer, review, originalAssignment, primary.Id.Value);
            var colleaguePublication = await PublishForRenewalAsync(owner, reviewer, review, colleagueAssignment, primary.Id.Value);
            var original = await RequestRenewalApprovalAsync(employeeBrowser, owner, employee, originalPublication, offline: true);
            var independent = await RequestRenewalApprovalAsync(colleagueBrowser, owner, colleague, colleaguePublication, offline: true);
            var originalCode = await ConfirmRenewalAsync(employeeBrowser, original);
            var independentCode = await ConfirmRenewalAsync(colleagueBrowser, independent);
            const string ownerResource = ConsentOrigin + "/mcp";
            var ownerCode = await ConfirmRenewalOwnerAsync(writer, owner, ownerResource, fixedUrl: false);
            var originalTokens = await ExchangeRenewalCodeAsync(b, originalCode);
            AssertRenewalSuccess(originalTokens, offline: true);
            var originalBinding = await ValidateRenewalMemberAsync(writer, originalTokens.Access!, original, accessOffline: true);
            var old = await ReadLiveRenewalInputAsync(reader, originalTokens.Refresh!, TokenTypeIdentifiers.RefreshToken, employee.Id);
            var independentTokens = await ExchangeRenewalCodeAsync(b, independentCode);
            AssertRenewalSuccess(independentTokens, offline: true);
            var otherBinding = await ValidateRenewalMemberAsync(writer, independentTokens.Access!, independent, accessOffline: true);
            var ownerTokens = await ExchangeRenewalCodeAsync(b, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerAuthorization = await ValidateRenewalOwnerAsync(writer, owner, ownerResource, ownerTokens.Access!);

            if (rejoin)
            {
                await directory.ApplyAsync(Guid.NewGuid(), new SuspendDirectoryObject(config.Source, 2, target.ObjectId));
                Assert.Null(await directory.SignInAsync(config.Source.Organization, target.Identity));
                await ImportAsync(3);
            }
            var currentSession = await directory.SignInAsync(config.Source.Organization, target.Identity);
            Assert.NotNull(currentSession);
            Assert.Equal(rejoin, originalSession.Generation != currentSession.Generation);

            if (!rejoin) await CloseOriginalAssignmentAsync();
            var staleUrl = BeginRenewalAuthorization(original.Resource, offline: true).Url;
            var stalePage = await ReadReturnPageAsync(employeeBrowser, staleUrl);
            Assert.False(stalePage.Contains("member_activate", StringComparison.Ordinal));
            Assert.Equal(old, await ReadLiveRenewalInputAsync(reader, originalTokens.Refresh!,
                TokenTypeIdentifiers.RefreshToken, employee.Id));
            AssertRenewalDenied(await RotateRenewalAsync(b, originalTokens.Refresh!));
            Assert.Equal(old.TokenCount, await CountRenewalFamilyAsync(reader, old.AuthorizationId));

            using var currentEmployee = await SignInAsync(writer, "employee");
            Assert.Equal(employee.Id, currentEmployee.Id);
            Assert.Equal(NotFound, await ActOnRequestAsync(currentEmployee, original, "withdraw"));
            if (rejoin) await CloseOriginalAssignmentAsync();
            await WithdrawStaleAsync(owner, originalPublication);

            // The employee confirms a new owner decision for the same source immediately.
            using var currentBrowser = ConsentBrowser(writer, currentEmployee);
            var freshAssignment = await InviteAsync(owner, space, currentEmployee);
            Assert.NotEqual(originalAssignment, freshAssignment);
            var freshPublication = await PublishForRenewalAsync(owner, reviewer, review, freshAssignment, primary.Id.Value);
            var fresh = await RequestRenewalApprovalAsync(currentBrowser, owner, currentEmployee, freshPublication, offline: true);
            Assert.True(clock.Now < original.ExpiresAt);
            Assert.Equal(old, await ReadLiveRenewalInputAsync(reader, originalTokens.Refresh!,
                TokenTypeIdentifiers.RefreshToken, employee.Id));
            var freshCode = await ConfirmRenewalAsync(currentBrowser, fresh);
            await AssertRenewalFamilyRetiredAsync(reader, old);
            await AssertRenewalGrantStatusAsync(reader, originalBinding.Key.ActivationId, GrantStatus.Revoked);
            await using (var independentRead = Database(reader))
            {
                var retired = await independentRead.Set<MemberActivation>().AsNoTracking()
                    .SingleAsync(activation => activation.Id == originalBinding.Key.ActivationId);
                Assert.Equal("assignment_closed", retired.RevocationReason);
                Assert.NotNull(retired.RevokedAt);
            }
            AssertRenewalDenied(await RotateRenewalAsync(b, originalTokens.Refresh!));
            Assert.Equal(old.TokenCount, await CountRenewalFamilyAsync(reader, old.AuthorizationId));

            var freshTokens = await ExchangeRenewalCodeAsync(b, freshCode);
            AssertRenewalSuccess(freshTokens, offline: true);
            var freshBinding = await ValidateRenewalMemberAsync(writer, freshTokens.Access!, fresh, accessOffline: true);
            Assert.NotEqual(originalBinding.Key.AuthorizationId, freshBinding.Key.AuthorizationId);
            Assert.Equal(originalBinding.Key.ServerId, freshBinding.Key.ServerId);
            await AssertRenewalGrantStatusAsync(reader, freshBinding.Key.ActivationId, GrantStatus.Active);
            var currentTokens = await RotateRenewalAsync(a, freshTokens.Refresh!);
            AssertRenewalSuccess(currentTokens, offline: true);
            Assert.Equal(freshBinding, await ValidateRenewalMemberAsync(reader, currentTokens.Access!, fresh, accessOffline: true));

            var freshInput = await ReadLiveRenewalInputAsync(reader, currentTokens.Refresh!,
                TokenTypeIdentifiers.RefreshToken, currentEmployee.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(currentEmployee, fresh, "withdraw"));
            await AssertRenewalFamilyRetiredAsync(reader, freshInput);
            AssertRenewalDenied(await RotateRenewalAsync(b, currentTokens.Refresh!));
            Assert.Equal(3, await CountRenewalRefusalsAsync(reader));
            Assert.Equal(freshInput.TokenCount, await CountRenewalFamilyAsync(reader, freshInput.AuthorizationId));

            var independentRotation = await RotateRenewalAsync(a, independentTokens.Refresh!);
            AssertRenewalSuccess(independentRotation, offline: true);
            Assert.Equal(otherBinding, await ValidateRenewalMemberAsync(reader, independentRotation.Access!, independent, accessOffline: true));
            var ownerRotation = await RotateRenewalAsync(a, ownerTokens.Refresh!);
            AssertRenewalSuccess(ownerRotation, offline: true);
            Assert.Equal(ownerAuthorization, await ValidateRenewalOwnerAsync(reader, owner, ownerResource, ownerRotation.Access!));

            async Task CloseOriginalAssignmentAsync() =>
                Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{originalAssignment}/revoke",
                    new Operation(owner.Id, Guid.NewGuid())));
        });

    private static async Task<LiveMemberBinding> ValidateRenewalMemberAsync(WebApplication host, string access,
        RequestRow approval, bool accessOffline)
    {
        var identity = await ValidateRenewalAccessAsync(host, access, approval.EmployeeId, approval.Resource,
            accessOffline, approval.ClientId);
        await using var scope = host.Services.CreateAsyncScope();
        var policy = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        var binding = Assert.IsType<LiveMemberBinding>(await policy.ResolveMemberAccessAsync(
            identity, new Uri(ConsentOrigin), approval.Resource, default));
        Assert.Equal(approval.PublicationId, binding.PublicationId);
        Assert.Equal(approval.OfflineAccess, binding.OfflineAccess);
        Assert.Equal(approval.EmployeeId, binding.Key.AccountId);
        Assert.Equal(binding.Key.AuthorizationId, identity.GetAuthorizationId());
        return binding;
    }

    private static async Task<RenewalCode> ConfirmRenewalOwnerAsync(WebApplication host, Account owner,
        string resource, bool fixedUrl, bool omitRedirect = false)
    {
        using var browser = ConsentBrowser(host, owner);
        var (url, verifier) = BeginRenewalAuthorization(resource, offline: false, omitRedirect);
        var form = await GetConsentFormAsync(browser, url, formId: null);
        var fields = form.Submit("allow", null);
        if (omitRedirect) Assert.False(fields.ContainsKey("redirect_uri"));
        if (!fixedUrl) fields["korat_space"] = owner.PrivateSpaceId;
        using var response = await PostConsentAsync(browser, fields);
        return ReadRenewalCode(response, form, verifier);
    }

    private static async Task<string> ValidateRenewalOwnerAsync(WebApplication host, Account owner, string resource, string access)
    {
        var identity = await ValidateRenewalAccessAsync(host, access, owner.Id, resource, offline: true);
        Assert.Null(identity.GetClaim(ExchangeInput.OwnerCallbackClaim));
        Assert.Equal(owner.PrivateSpaceId, identity.GetClaim(KoratOAuthConstants.SpaceClaim));
        var authorization = identity.GetAuthorizationId();
        Assert.False(string.IsNullOrWhiteSpace(authorization));
        await using var db = Database(host);
        Assert.False(await db.Set<MemberActivation>().AnyAsync(a => a.AuthorizationId == authorization));
        return authorization!;
    }

    private static async Task<ClaimsPrincipal> ValidateRenewalAccessAsync(WebApplication host, string access,
        Guid account, string resource, bool offline, string clientId = ConsentClientId)
    {
        var validator = host.Services.GetRequiredService<OpenIddictValidationService>();
        var identity = await validator.ValidateAccessTokenAsync(access, default);
        Assert.Equal(account.ToString("N"), identity.GetClaim(Claims.Subject));
        Assert.Equal(resource, Assert.Single(identity.GetAudiences()));
        Assert.Equal(clientId, Assert.Single(identity.GetPresenters()));
        string[] scopes = offline ? [KoratOAuthConstants.McpScope, Scopes.OfflineAccess] : [KoratOAuthConstants.McpScope];
        Assert.Equal(scopes, identity.GetScopes().Order(StringComparer.Ordinal));
        return identity;
    }

    private static async Task AssertRenewalFamilyRetiredAsync(WebApplication host, RenewalInput input)
    {
        await using var db = Database(host);
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AsNoTracking()
            .SingleAsync(a => a.Id == input.AuthorizationId);
        var tokens = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
            .Where(t => t.Authorization!.Id == input.AuthorizationId)
            .Select(t => new { t.Id, t.Status })
            .ToListAsync();
        Assert.Equal(Statuses.Revoked, authorization.Status);
        Assert.Contains(tokens, t => t.Id == input.TokenId);
        Assert.All(tokens, t => Assert.Equal(Statuses.Revoked, t.Status));
    }

    private static async Task AssertRenewalGrantStatusAsync(WebApplication host, Guid activation, GrantStatus expected)
    {
        await using var db = Database(host);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.MemberActivationId == activation);
        Assert.Equal(expected, grant.Status);
        Assert.Equal(expected == GrantStatus.Revoked, grant.RevokedAt.HasValue);
    }
}
