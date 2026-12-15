using System.Security.Claims;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Auth.Services;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Serialization;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string AdmissionResource = ConsentOrigin + "/mcp";
    private const string AdmissionSourceName = "Synthetic release rollback runbook";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceEntryPreservesSharedAndFixedOwnerAccess(bool enabled) =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var tokenClient = CreateRenewalClient(reader);
            var shared = await ConfirmRenewalOwnerAsync(writer, owner, AdmissionResource, fixedUrl: false);
            var fixedResource = AdmissionResource + "/" + owner.PrivateSpaceId;
            var fixedCode = await ConfirmRenewalOwnerAsync(writer, owner, fixedResource, fixedUrl: true);
            var sharedTokens = await ExchangeRenewalCodeAsync(tokenClient, shared);
            var fixedTokens = await ExchangeRenewalCodeAsync(tokenClient, fixedCode);
            AssertRenewalSuccess(sharedTokens, offline: true);
            AssertRenewalSuccess(fixedTokens, offline: true);
            var sharedPrincipal = await AssertAdmissionOwnerAsync(writer, owner, sharedTokens.Access!);
            var fixedPrincipal = await AssertAdmissionOwnerAsync(writer, owner, fixedTokens.Access!, owner.PrivateSpaceId);
            Assert.Equal(sharedPrincipal, fixedPrincipal);
            var wrongAudience = await CheckAdmissionAsync(writer, sharedTokens.Access!, owner.PrivateSpaceId);
            Assert.Null(wrongAudience.Principal);
            Assert.Equal(StatusCodes.Status401Unauthorized, wrongAudience.Status);
            Assert.True(wrongAudience.HasChallenge);
        }, enabled ? EnableServiceEntry : null);

    [Fact]
    public Task ServiceEntryValidEmployeeStillHasNoServiceWithoutPolicy() =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var tokenClient = CreateRenewalClient(reader);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, member, browser, initial.Url);
            var code = await ConfirmRenewalAsync(browser, approval);
            var tokens = await ExchangeRenewalCodeAsync(tokenClient, code);
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            Assert.Equal(member.Id, binding.Key.AccountId);
            Assert.Null(reader.Services.GetService<IMemberServicePolicy>());
            await AssertAdmissionMember404Async(reader, tokens.Access!);
        });

    [Fact]
    public Task ServiceEntryKeepsTwoApprovalsSeparateAcrossHostsAndWithdrawal() =>
        WithRenewalHostsAsync(async (writer, reader, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            Assert.Equal(owner.PrivateSpaceId, space.SpaceId);
            var reviewerAssignment = await InviteAsync(owner, space, reviewer);
            var memberAssignment = await InviteAsync(owner, space, member);

            var first = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var firstPublication = await PublishForRenewalAsync(owner, reviewer, reviewerAssignment, memberAssignment, first.Id.Value);
            var firstApproval = await RequestRenewalApprovalAsync(browser, owner, member, firstPublication, offline: true);
            var firstCode = await ConfirmRenewalAsync(browser, firstApproval);
            await AssertConfirmationCommittedAsync(reader.Services, firstApproval, firstCode.Value);
            var firstTokens = await ExchangeRenewalCodeAsync(tokenClient, firstCode);
            AssertRenewalSuccess(firstTokens, offline: true);

            var second = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName + " alternate");
            var repository = new EfMetadataRepository(writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            second.RemoteUrl = SourceUrl + "-second";
            await repository.UpsertMcpServerAsync(second);
            var secondPublication = await PublishForRenewalAsync(owner, reviewer, reviewerAssignment, memberAssignment, second.Id.Value);
            var listings = (await ReadServicesAsync(member)).Catalog;
            Assert.Equal(new[] { firstPublication, secondPublication }.Order(), listings.Select(x => x.Id).Order());
            Assert.Equal(AdmissionSourceName, Assert.Single(listings, x => x.Id == firstPublication).Name);
            Assert.Equal(second.DisplayName, Assert.Single(listings, x => x.Id == secondPublication).Name);
            var secondApproval = await RequestRenewalApprovalAsync(browser, owner, member, secondPublication, offline: true);
            var secondCode = await ConfirmRenewalAsync(browser, secondApproval);
            var secondTokens = await ExchangeRenewalCodeAsync(tokenClient, secondCode);
            AssertRenewalSuccess(secondTokens, offline: true);

            var ownerCode = await ConfirmRenewalOwnerAsync(writer, owner, AdmissionResource, fixedUrl: false);
            var ownerTokens = await ExchangeRenewalCodeAsync(tokenClient, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerPrincipal = await AssertAdmissionOwnerAsync(reader, owner, ownerTokens.Access!);

            var firstBinding = await ValidateRenewalMemberAsync(writer, firstTokens.Access!, firstApproval, accessOffline: true);
            var secondBinding = await ValidateRenewalMemberAsync(reader, secondTokens.Access!, secondApproval, accessOffline: true);
            Assert.Equal(first.Id.Value, firstBinding.Key.ServerId);
            Assert.Equal(second.Id.Value, secondBinding.Key.ServerId);
            Assert.NotEqual(firstBinding.Key.ServerId, secondBinding.Key.ServerId);
            Assert.NotEqual(firstBinding.Key.ActivationId, secondBinding.Key.ActivationId);
            Assert.NotEqual(firstBinding.Key.AuthorizationId, secondBinding.Key.AuthorizationId);
            Assert.NotEqual(firstBinding.Approval.Grant, secondBinding.Approval.Grant);
            Assert.Equal(member.Id, firstBinding.Key.AccountId);
            Assert.Equal(firstBinding.Key.AccountId, secondBinding.Key.AccountId);
            Assert.Equal(firstBinding.Key.ApplicationId, secondBinding.Key.ApplicationId);
            Assert.Equal(ConsentClientId, firstBinding.Key.ClientId);
            Assert.Equal(firstBinding.Key.ClientId, secondBinding.Key.ClientId);
            Assert.Equal(space.SpaceId, firstBinding.Key.SpaceId);
            Assert.Equal(firstBinding.Key.SpaceId, secondBinding.Key.SpaceId);
            var firstSessionKey = AdmissionSessionKey(firstBinding);
            Assert.Equal(firstSessionKey, AdmissionSessionKey(secondBinding));
            Assert.NotEqual(firstSessionKey, new SpaceMcpBinding(ownerPrincipal.ConsumerIdentity.Value, ownerPrincipal.SpaceId.Value));

            var validated = await ValidateRenewalAccessAsync(writer, firstTokens.Access!, member.Id, AdmissionResource, offline: true);
            Assert.Equal(space.SpaceId, validated.GetClaim(KoratOAuthConstants.SpaceClaim));
            Assert.Equal(ConsentClientId, validated.GetClaim(KoratOAuthConstants.ClientClaim));
            var storedSpace = await repository.GetSpaceAsync(new SpaceId(space.SpaceId), default);
            Assert.NotNull(storedSpace);
            Assert.Equal(new UserId(owner.Id), storedSpace.OwnerUserId);
            Assert.NotEqual(new UserId(member.Id), storedSpace.OwnerUserId);
            Assert.Null(await ResolveForAdmissionAsync(reader, validated, AdmissionResource + "/" + space.SpaceId));
            var a = await AssertMemberEntryAsync(reader, firstTokens.Access!, firstBinding, owner.Id);
            var b = await AssertMemberEntryAsync(writer, secondTokens.Access!, secondBinding, owner.Id);
            var pinA = a.Member!;
            var pinB = b.Member!;
            Assert.NotEqual(pinA, pinB);
            Assert.Equal(a.ConsumerIdentity, b.ConsumerIdentity);
            Assert.NotEqual(firstSessionKey with { Member = pinA }, firstSessionKey with { Member = pinB });
            var wrong = await CheckAdmissionAsync(writer, firstTokens.Access!, space.SpaceId);
            Assert.Null(wrong.Principal);
            Assert.Equal(StatusCodes.Status401Unauthorized, wrong.Status);
            var policy = writer.Services.GetRequiredService<IMemberServicePolicy>();
            var target = await policy.ResolveAsync(pinA, a.ConsumerIdentity, a.SpaceId, first.Id, default);
            Assert.NotNull(target);
            Assert.Equal(first.Id, target.Server.Id);
            Assert.Equal(firstBinding.Approval.Grant, target.Grant.Id);
            Assert.Null(await policy.ResolveAsync(pinA, a.ConsumerIdentity, a.SpaceId, second.Id, default));
            Assert.Null(await policy.ResolveAsync(pinA, ownerPrincipal.ConsumerIdentity, a.SpaceId, first.Id, default));
            Assert.Null(await policy.ResolveAsync(pinB, b.ConsumerIdentity, new("other"), second.Id, default));
            await AssertForgedPinsRejectedAsync(policy, a);
            Assert.Null(await repository.GetActiveGrantAsync(a.SpaceId, a.ConsumerIdentity, first.Id));

            // Both approvals share a consumer and Space. A valid access token for either
            // service still cannot list or call the other session, even with an identical tool name.
            int callsA = 0, callsB = 0, ownerCalls = 0;
            var handleA = await ReserveFixtureHandleAsync(policy, a);
            var handleB = await ReserveFixtureHandleAsync(policy, b);
            var ownerHandle = MintIntentHandle();
            var sessionA = await MemberCatalogTests.RunbookFixtureAsync(a, policy, _ =>
            {
                callsA++;
                return Task.FromResult(RunbookResult);
            });
            var sessionB = await MemberCatalogTests.RunbookFixtureAsync(b, policy, _ =>
            {
                callsB++;
                return Task.FromResult(AlternateRunbookResult);
            });
            // Test seed for an independent, pre-existing owner grant on the same server.
            await repository.UpsertGrantAsync(new Grant
            {
                Id = GrantId.New(), SpaceId = a.SpaceId, ConsumerId = ownerPrincipal.ConsumerIdentity,
                McpServerId = first.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(target.Server),
                ApprovedByUserId = ownerPrincipal.Owner, ApprovedAt = DateTimeOffset.UtcNow
            });
            var ownerSession = await MemberCatalogTests.RunbookFixtureAsync(ownerPrincipal, target.Server, repository, null, _ =>
            {
                ownerCalls++;
                return Task.FromResult(RunbookResult);
            });
            Assert.Equal((404, ""), await DispatchFixtureAsync(reader, sessionA, handleA, secondTokens.Access!, ListRunbooks));
            Assert.Equal((404, ""), await DispatchFixtureAsync(reader, sessionB, handleB, firstTokens.Access!, ReadRunbook));
            Assert.Equal((404, ""), await DispatchFixtureAsync(reader, ownerSession, ownerHandle, firstTokens.Access!, ReadRunbook));
            Assert.Equal((404, ""), await DispatchFixtureAsync(reader, sessionA, handleA, ownerTokens.Access!, ReadRunbook));
            Assert.Equal((0, 0, 0), (callsA, callsB, ownerCalls));
            AssertRunbook(await DispatchFixtureAsync(reader, sessionA, handleA, firstTokens.Access!, ReadRunbook));
            AssertRunbook(await DispatchFixtureAsync(reader, sessionB, handleB, secondTokens.Access!, ReadRunbook), alternate: true);

            var original = await ReadLiveRenewalInputAsync(reader, firstTokens.Access!,
                OpenIddictConstants.TokenTypeIdentifiers.AccessToken, member.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(member, firstApproval, "withdraw"));
            await AssertRenewalFamilyRetiredAsync(reader, original);
            await AssertRenewalGrantStatusAsync(reader, firstBinding.Key.ActivationId, GrantStatus.Revoked);
            await AssertRenewalGrantStatusAsync(reader, secondBinding.Key.ActivationId, GrantStatus.Active);

            // Reuse the previously validated principal only to show that the policy rereads current state.
            Assert.Null(await ResolveForAdmissionAsync(reader, validated, AdmissionResource));
            var withdrawn = await CheckAdmissionAsync(reader, firstTokens.Access!);
            Assert.Null(withdrawn.Principal);
            Assert.Equal(StatusCodes.Status401Unauthorized, withdrawn.Status);
            Assert.True(withdrawn.HasChallenge);
            AssertRenewalDenied(await RotateRenewalAsync(tokenClient, firstTokens.Refresh!));

            Assert.Equal(secondBinding, await ValidateRenewalMemberAsync(writer, secondTokens.Access!, secondApproval, accessOffline: true));
            Assert.Equal(secondBinding, await ValidateRenewalMemberAsync(reader, secondTokens.Access!, secondApproval, accessOffline: true));
            var survivor = await RotateRenewalAsync(tokenClient, secondTokens.Refresh!);
            AssertRenewalSuccess(survivor, offline: true);
            Assert.Equal(secondBinding, await ValidateRenewalMemberAsync(writer, survivor.Access!, secondApproval, accessOffline: true));
            Assert.False(await a.CanDeliverAsync(default));
            Assert.Null(await policy.ResolveAsync(pinA, a.ConsumerIdentity, a.SpaceId, first.Id, default));
            var rotated = await AssertMemberEntryAsync(reader, survivor.Access!, secondBinding, owner.Id);
            Assert.Equal(pinB, rotated.Member);
            Assert.NotNull(await policy.ResolveAsync(pinB, b.ConsumerIdentity, b.SpaceId, second.Id, default));
            Assert.Equal(ownerPrincipal, await AssertAdmissionOwnerAsync(writer, owner, ownerTokens.Access!));
            Assert.Equal((401, ""), await DispatchFixtureAsync(reader, sessionA, handleA, firstTokens.Access!, ReadRunbook));
            AssertRunbook(await DispatchFixtureAsync(reader, sessionB, handleB, survivor.Access!, ReadRunbook), alternate: true);
            AssertRunbook(await DispatchFixtureAsync(reader, ownerSession, ownerHandle, ownerTokens.Access!, ReadRunbook));
            Assert.Equal((1, 2, 1), (callsA, callsB, ownerCalls));
            await using var db = Database(reader);
            Assert.False(await db.Sessions.AnyAsync());
        }, EnableServiceEntry);

    private static void EnableServiceEntry(OpenIddictServerBuilder options) =>
        options.Services.AddSingleton<IMemberServicePolicy, MemberServicePolicy>()
            .AddSingleton<IMemberSessionAuthority, MemberSessionAuthority>();

    private static async Task<SpaceMcpPrincipal> AssertMemberEntryAsync(WebApplication host,
        string access, LiveMemberBinding binding, Guid owner)
    {
        var result = await CheckAdmissionAsync(host, access);
        var principal = Assert.IsType<SpaceMcpPrincipal>(result.Principal);
        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.False(result.HasChallenge);
        Assert.Equal(new UserId(owner), principal.Owner);
        Assert.Equal(binding.Approval.Client.Consumer, principal.ConsumerIdentity);
        Assert.Equal(binding.Approval.Client.Space, principal.SpaceId);
        Assert.Equal(binding.Key.ClientId, principal.ApplicationId);
        var pin = Assert.IsType<MemberServicePin>(principal.Member);
        Assert.Equal(binding.Key.AccountId, pin.AccountId);
        Assert.Equal(binding.Key.ServerId, pin.ServerId);
        Assert.Equal(binding.Key.AuthorizationId, pin.AuthorizationId);
        Assert.Equal(binding.Key.ActivationId, pin.ActivationId);
        Assert.Equal(binding.Approval.Grant.Value, pin.GrantId);
        Assert.True(await principal.CanDeliverAsync(default));
        return principal;
    }

    private static async Task AssertForgedPinsRejectedAsync(IMemberServicePolicy policy, SpaceMcpPrincipal member)
    {
        var pin = member.Member!;
        MemberServicePin[] changed =
        [
            pin with { AccountId = Guid.NewGuid() }, pin with { ActivationId = Guid.NewGuid() },
            pin with { ApplicationId = "other" }, pin with { ClientId = "other" },
            pin with { GrantId = "other" }, pin with { ServerId = "other" }, pin with { SpaceId = "other" },
            pin with { OwnerId = Guid.NewGuid() }, pin with { AuthorizationId = Guid.NewGuid().ToString("D") },
            pin with { Stamp = new string('F', 64) }
        ];
        foreach (var other in changed)
            Assert.Null(await policy.ResolveAsync(other, member.ConsumerIdentity, member.SpaceId, new(pin.ServerId), default));

        var services = new ServiceCollection();
        services.AddSerializer(s =>
        {
            s.AddAssembly(typeof(MemberServicePin).Assembly);
            s.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true);
        });
        await using var container = services.BuildServiceProvider();
        var serializer = container.GetRequiredService<Serializer>();
        var session = new SpaceMcpBinding(member.ConsumerIdentity.Value, pin.SpaceId) { Member = pin };
        Assert.Equal(session, serializer.Deserialize<SpaceMcpBinding>(serializer.SerializeToArray(session)));
        Assert.Equal(pin, serializer.Deserialize<MemberServicePin>(serializer.SerializeToArray(pin)));
    }

    private static SpaceMcpBinding AdmissionSessionKey(LiveMemberBinding binding) =>
        new(binding.Approval.Client.Consumer.Value, binding.Key.SpaceId);

    private static async Task<LiveMemberBinding?> ResolveForAdmissionAsync(WebApplication host, ClaimsPrincipal principal, string resource)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
            .ResolveMemberAccessAsync(principal, new Uri(ConsentOrigin), resource, default);
    }

    private static async Task<SpaceMcpPrincipal> AssertAdmissionOwnerAsync(WebApplication host, Account owner,
        string bearer, string? spaceSegment = null)
    {
        var result = await CheckAdmissionAsync(host, bearer, spaceSegment);
        var principal = Assert.IsType<SpaceMcpPrincipal>(result.Principal);
        Assert.Equal(new UserId(owner.Id), principal.Owner);
        Assert.Null(principal.Member);
        Assert.Equal(new SpaceId(owner.PrivateSpaceId), principal.SpaceId);
        Assert.Equal(ConsentClientId, principal.ApplicationId);
        Assert.False(result.HasChallenge);
        return principal;
    }

    private static async Task AssertAdmissionMember404Async(WebApplication host, string bearer)
    {
        var result = await CheckAdmissionAsync(host, bearer);
        Assert.Null(result.Principal);
        Assert.Equal(StatusCodes.Status404NotFound, result.Status);
        Assert.False(result.HasChallenge);
    }

    private static async Task<(SpaceMcpPrincipal? Principal, int Status, bool HasChallenge)> CheckAdmissionAsync(
        WebApplication host, string bearer, string? spaceSegment = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = ServiceRequest(services, bearer, spaceSegment);
        var principal = await SpaceMcpAuth.AuthenticateAsync(context, spaceSegment,
            services.GetRequiredService<SpaceSlugService>(), AdmissionCli(services),
            services.GetRequiredService<IMetadataRepository>(),
            services.GetRequiredService<IOptions<CliOptions>>().Value,
            services.GetRequiredService<OpenIddictValidationService>(), default);
        return (principal, context.Response.StatusCode, context.Response.Headers.ContainsKey("WWW-Authenticate"));
    }

    private static CliTokenService AdmissionCli(IServiceProvider services) =>
        new(services.GetRequiredService<KoratDbContext>(),
            services.GetRequiredService<ILogger<CliTokenService>>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<IAuditLog>());

    private static DefaultHttpContext ServiceRequest(IServiceProvider services, string bearer, string? spaceSegment = null)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        var origin = new Uri(ConsentOrigin);
        context.Request.Scheme = origin.Scheme;
        context.Request.Host = HostString.FromUriComponent(origin);
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = spaceSegment is null ? "/mcp" : "/mcp/" + spaceSegment;
        context.Request.Headers.Authorization = "Bearer " + bearer;
        return context;
    }
}
