using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenewalSerializesRequestsAfterBothHostsValidateTheSameInput(bool refresh)
    {
        var gate = new ExchangeArrivalGate();
        return WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, "employee");
            using var browser = ConsentBrowser(first, employee);
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            var initial = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline: true);
            var approval = await ApproveConfirmationAsync(first, owner, employee, browser, initial.Url);
            var code = await ConfirmRenewalAsync(browser, approval);
            var current = code.Value;
            if (refresh)
            {
                var original = await ExchangeRenewalCodeAsync(b, code);
                AssertRenewalSuccess(original, offline: true);
                var control = await RotateRenewalAsync(a, original.Refresh!);
                AssertRenewalSuccess(control, offline: true);
                current = control.Refresh!;
            }
            var input = await ReadLiveRenewalInputAsync(second, current,
                refresh ? TokenTypeIdentifiers.RefreshToken : TokenTypeIdentifiers.Private.AuthorizationCode, employee.Id);
            Task<RenewalResponse> Send(HttpClient client) =>
                refresh ? RotateRenewalAsync(client, current) : ExchangeRenewalCodeAsync(client, code);

            // Both replicas must reach the gate after normal validation.
            gate.Arm();
            var outcomes = await Task.WhenAll(Send(a), Send(b));
            Assert.Equal(2, gate.Arrivals);
            var accepted = Assert.Single(outcomes, o => o.Status == OK);
            AssertRenewalSuccess(accepted, offline: true);
            AssertRenewalDenied(Assert.Single(outcomes, o => o.Status != OK));
            Assert.True(current != accepted.Refresh);
            await ValidateRenewalMemberAsync(second, accepted.Access!, approval, accessOffline: true);

            await using var db = Database(second);
            var rows = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
                .Where(t => t.Authorization!.Id == input.AuthorizationId)
                .Select(t => new { t.Id, t.Status, t.RedemptionDate })
                .ToListAsync();
            Assert.Equal(refresh ? 1 : 0, await CountRenewalRefusalsAsync(second));
            Assert.Equal(input.TokenCount + 2, rows.Count);
            var redeemed = Assert.Single(rows, t => t.Id == input.TokenId);
            Assert.Equal(Statuses.Redeemed, redeemed.Status);
            Assert.NotNull(redeemed.RedemptionDate);
        }, gate.Configure);
    }

    [Fact]
    public Task RenewalRejectsARepeatedRefreshAndPreservesAnUnrelatedAuthorization() =>
        WithRenewalHostsAsync(async (first, second, _) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, "employee");
            using var browser = ConsentBrowser(first, employee);
            using var a = CreateRenewalClient(first);
            using var b = CreateRenewalClient(second);
            const string resource = ConsentOrigin + "/mcp";
            var initial = BeginRenewalAuthorization(resource, offline: true);
            var approval = await ApproveConfirmationAsync(first, owner, employee, browser, initial.Url);
            var member = await ExchangeRenewalCodeAsync(b, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(member, offline: true);
            var own = await ExchangeRenewalCodeAsync(b, await ConfirmRenewalOwnerAsync(first, owner, resource, fixedUrl: false));
            AssertRenewalSuccess(own, offline: true);
            var ownerInput = await ReadLiveRenewalInputAsync(second, own.Refresh!, TokenTypeIdentifiers.RefreshToken, owner.Id);
            var rotated = await RotateRenewalAsync(a, member.Refresh!);
            AssertRenewalSuccess(rotated, offline: true);
            var memberInput = await ReadLiveRenewalInputAsync(second, rotated.Refresh!, TokenTypeIdentifiers.RefreshToken, employee.Id);
            Assert.NotEqual(ownerInput.AuthorizationId, memberInput.AuthorizationId);

            // A retry after the first reply uses the library's normal family-revocation path.
            AssertRenewalDenied(await RotateRenewalAsync(b, member.Refresh!));
            Assert.Equal(1, await CountRenewalRefusalsAsync(second));
            await using var db = Database(second);
            var remaining = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
                .SingleAsync(t => t.Id == memberInput.TokenId);
            Assert.Equal(Statuses.Revoked, remaining.Status);
            Assert.Equal(memberInput.TokenCount, await CountRenewalFamilyAsync(second, memberInput.AuthorizationId));

            Assert.Equal(ownerInput, await ReadLiveRenewalInputAsync(second, own.Refresh!, TokenTypeIdentifiers.RefreshToken, owner.Id));
            var ownerContinues = await RotateRenewalAsync(a, own.Refresh!);
            AssertRenewalSuccess(ownerContinues, offline: true);
            Assert.Equal(ownerInput.AuthorizationId, await ValidateRenewalOwnerAsync(second, owner, resource, ownerContinues.Access!));
        });

    private sealed class ExchangeArrivalGate
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int armed;
        private int arrivals;

        internal int Arrivals => Volatile.Read(ref arrivals);

        internal void Arm() => Volatile.Write(ref armed, 1);

        internal void Configure(OpenIddictServerBuilder options) =>
            options.AddEventHandler<HandleTokenRequestContext>(h => h
                .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 1)
                .UseInlineHandler(async context =>
                {
                    if (Volatile.Read(ref armed) == 0) return;
                    Assert.NotNull(context.Principal);
                    if (Interlocked.Increment(ref arrivals) == 2) ready.TrySetResult();
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }));
    }
}
