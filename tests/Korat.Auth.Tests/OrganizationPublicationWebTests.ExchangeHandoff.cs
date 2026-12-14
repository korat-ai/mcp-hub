using System.Data.Common;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using Token = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreToken;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("lost-acknowledgement", false)]
    [InlineData("lost-acknowledgement", true)]
    [InlineData("before-commit", false)]
    [InlineData("after-commit", false)]
    [InlineData("revoke-assignment", false)]
    [InlineData("before-commit", true)]
    [InlineData("after-commit", true)]
    [InlineData("revoke-assignment", true)]
    public async Task ExchangeHandoffRechecksBeforeWritingAndRetiresOnlyNewOutputs(string when, bool refresh)
    {
        Func<Task>? during = null;
        var beforeCommit = when == "before-commit";
        var intercepted = 0;
        var lost = when == "lost-acknowledgement" ? new LostExchangeAcknowledgement() : null;

        async ValueTask PauseAsync()
        {
            if (during is not { } action) return;
            during = null;
            await action();
            intercepted++;
        }

        await WithRenewalHostsAsync(async (first, second, clock) =>
        {
            using var owner = await SignInAsync(first, "owner");
            using var employee = await SignInAsync(first, "employee");
            using var browser = ConsentBrowser(first, employee);
            using var other = CreateRenewalClient(second);
            var initial = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline: true);
            var approval = await ApproveConfirmationAsync(first, owner, employee, browser, initial.Url);
            var code = await ConfirmRenewalAsync(browser, approval);
            var raw = code.Value;
            if (refresh)
            {
                using var client = CreateRenewalClient(first);
                var issued = await ExchangeRenewalCodeAsync(client, code);
                AssertRenewalSuccess(issued, offline: true);
                raw = issued.Refresh!;
            }

            var input = await ReadLiveRenewalInputAsync(first, raw,
                refresh ? TokenTypeIdentifiers.RefreshToken : TokenTypeIdentifiers.Private.AuthorizationCode, employee.Id);
            async Task<Dictionary<string, string?>> StatesAsync()
            {
                await using var read = Database(first);
                return await read.Set<Token>().AsNoTracking().Where(t => t.Authorization!.Id == input.AuthorizationId)
                    .ToDictionaryAsync(t => t.Id!, t => t.Status);
            }

            var original = await StatesAsync();
            Dictionary<string, string?>? visible = null;
            during = async () =>
            {
                // Read on a different connection while no response has been
                // written. Assignment removal leaves OAuth rows unchanged.
                visible = await StatesAsync();
                if (when == "revoke-assignment")
                {
                    await using var db = Database(first);
                    var assignment = await db.Set<MemberServiceRequest>().Where(r => r.Id == approval.Id)
                        .Select(r => r.AssignmentId).SingleAsync();
                    Assert.Equal(System.Net.HttpStatusCode.NoContent,
                        await PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke",
                            new Operation(owner.Id, Guid.NewGuid())));
                    Assert.Equal(visible, await StatesAsync());
                }
                else if (lost == null)
                {
                    // Exact equality with the newly issued access expiry.
                    clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds() + 90);
                }
            };
            if (lost != null) lost.AfterCommit = PauseAsync;
            var result = refresh ? await RotateRenewalAsync(other, raw) : await ExchangeRenewalCodeAsync(other, code);
            Assert.Equal(1, intercepted);
            if (lost != null) Assert.Equal(1, lost.Commits);
            AssertRenewalDenied(result);
            Assert.Equal(refresh ? 1 : 0, await CountRenewalRefusalsAsync(first));
            Assert.NotNull(visible);
            var final = await StatesAsync();
            if (beforeCommit)
            {
                Assert.Equal(original, visible);
                Assert.Equal(original, final);
                return;
            }

            Assert.Equal(original.Count + 2, visible.Count);
            Assert.Equal(visible.Count, final.Count);
            foreach (var (id, state) in original)
            {
                Assert.Equal(id == input.TokenId ? Statuses.Redeemed : state, visible[id]);
                Assert.Equal(visible[id], final[id]);
            }
            foreach (var id in visible.Keys.Except(original.Keys))
            {
                Assert.Equal(Statuses.Valid, visible[id]);
                Assert.Equal(Statuses.Revoked, final[id]);
            }
        }, options =>
        {
            options.SetAccessTokenLifetime(TimeSpan.FromSeconds(90));
            if (beforeCommit)
                options.AddEventHandler<ProcessSignInContext>(h => h
                    .SetOrder(MemberTokenExchange.CommitDescriptor.Order - 10)
                    .UseInlineHandler(ctx => ctx.EndpointType == OpenIddictServerEndpointType.Token
                        ? PauseAsync() : ValueTask.CompletedTask));
            else if (lost == null)
                options.AddEventHandler<ApplyTokenResponseContext>(h => h
                    .SetOrder(MemberTokenExchange.GuardDescriptor.Order + 10)
                    .UseInlineHandler(_ => PauseAsync()));
        }, observer: lost);
    }

    private sealed class LostExchangeAcknowledgement : DbTransactionInterceptor
    {
        public Func<ValueTask>? AfterCommit { get; set; }
        public int Commits { get; private set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (AfterCommit != null && eventData.Context!.ChangeTracker.Entries<Token>().Any(e => e.Entity.Status == Statuses.Redeemed))
            {
                Commits++;
                await AfterCommit();
                throw new IOException("Synthetic lost exchange acknowledgement.");
            }
        }
    }
}
