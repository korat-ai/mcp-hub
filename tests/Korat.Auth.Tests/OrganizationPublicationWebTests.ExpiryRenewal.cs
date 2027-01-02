using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberExpiryAllowsRenewalUntilTheApprovalExpiresAndPreservesOwnerAccess() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            const string resource = ConsentOrigin + "/mcp";
            var (url, _) = BeginRenewalAuthorization(resource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, employee, browser, url);
            var memberTokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(memberTokens, offline: true);
            await using var db = Database(reader);
            await DateIssuedAccessAsync(db);
            var binding = await ValidateRenewalMemberAsync(reader, memberTokens.Access!, approval, accessOffline: true);
            var access = await ValidateRenewalAccessAsync(reader, memberTokens.Access!, employee.Id, resource, offline: true);
            var accessDeadline = Assert.IsType<DateTimeOffset>(access.GetExpirationDate());

            var ownerCode = await ConfirmRenewalOwnerAsync(writer, owner, resource, fixedUrl: false);
            var ownerTokens = await ExchangeRenewalCodeAsync(tokenClient, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerAuthorization = await ValidateRenewalOwnerAsync(reader, owner, resource, ownerTokens.Access!);
            Assert.NotEqual(ownerAuthorization, binding.Key.AuthorizationId);

            var issued = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == binding.Key.ActivationId);
            Assert.Equal(approval.ExpiresAt, issued.ExpiresAt);
            Assert.True(clock.Now < accessDeadline && accessDeadline < issued.ExpiresAt && issued.ExpiresAt < issued.PathExpiresAt);
            await using var scope = writer.Services.CreateAsyncScope();
            var scanner = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();

            clock.Now = accessDeadline;
            Assert.Null(await scanner.ResolveMemberAccessAsync(access, new Uri(ConsentOrigin), resource, default));
            Assert.Equal(0, await scanner.RetireExpiredActivationsAsync(new(), 64, default));
            var live = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == issued.Id);
            Assert.Equal(issued.Version, live.Version);
            Assert.Null(live.RevokedAt);
            await AssertRenewalGrantStatusAsync(reader, issued.Id, GrantStatus.Active);

            var renewed = await RotateRenewalAsync(tokenClient, memberTokens.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            Assert.Equal(binding, await ValidateRenewalMemberAsync(reader, renewed.Access!, approval, accessOffline: true));
            var renewedInput = await ReadLiveRenewalInputAsync(reader, renewed.Refresh!, TokenTypeIdentifiers.RefreshToken, employee.Id);
            Assert.Equal(issued.AuthorizationId, renewedInput.AuthorizationId);

            clock.Now = issued.ExpiresAt;
            Assert.Equal(renewedInput, await ReadLiveRenewalInputAsync(reader, renewed.Refresh!, TokenTypeIdentifiers.RefreshToken, employee.Id));
            Assert.Equal(1, await scanner.RetireExpiredActivationsAsync(new(), 64, default));
            var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == issued.Id);
            Assert.Equal(issued.ExpiresAt, retired.RevokedAt);
            Assert.Equal("expired", retired.RevocationReason);
            await AssertRenewalGrantStatusAsync(reader, issued.Id, GrantStatus.Revoked);
            await AssertRenewalFamilyRetiredAsync(reader, renewedInput);
            AssertRenewalDenied(await RotateRenewalAsync(tokenClient, renewed.Refresh!));

            var ownerRenewal = await RotateRenewalAsync(tokenClient, ownerTokens.Refresh!);
            AssertRenewalSuccess(ownerRenewal, offline: true);
            Assert.Equal(ownerAuthorization, await ValidateRenewalOwnerAsync(reader, owner, resource, ownerRenewal.Access!));
        }, options => options.SetAccessTokenLifetime(TimeSpan.FromSeconds(90)));
}
