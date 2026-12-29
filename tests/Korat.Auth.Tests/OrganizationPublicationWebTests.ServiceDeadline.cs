using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceDeliveryChecksDirectoryDeadlineAcrossTheFinalBindingRead(bool expired) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var factory = writer.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            DateTimeOffset directoryDeadline;
            await using (var db = Database(writer))
                directoryDeadline = await PrepareDirectoryAsync(db, factory, clock, space.OrganizationId!.Value,
                    reviewer, member, DirectoryFixtureLifetime);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, member);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var approval = await RequestRenewalApprovalAsync(browser, owner, member, publication, offline: true);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, true);
            var principal = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
            var handle = MintIntentHandle();
            var sends = 0;
            var actual = await OpenRunbookAsync(reader, clock, principal, handle, _ =>
            {
                sends++;
                return Task.FromResult(RunbookResult);
            });
            var returned = false;
            var advanced = false;
            async Task<string?> Dispatch(string json)
            {
                var result = await actual.DispatchAsync(json);
                Assert.True(result?.Contains("SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1", StringComparison.Ordinal) == true);
                returned = true;
                return result;
            }
            async Task<SpaceMcpBinding?> Binding()
            {
                var snapshot = await actual.GetBindingAsync();
                if (returned && !advanced)
                {
                    // Both branches reach the final binding read before the directory
                    // expires. Advance across just that deadline, after the last read.
                    Assert.NotNull(snapshot);
                    Assert.True(clock.Now < directoryDeadline);
                    await Task.Yield();
                    clock.Now = directoryDeadline.AddSeconds(expired ? 1 : -1);
                    advanced = true;
                }
                return snapshot;
            }
            var delayed = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) => method.Name switch
            {
                nameof(ISpaceMcpAggregatorGrain.GetBindingAsync) => Binding(),
                nameof(ISpaceMcpAggregatorGrain.DispatchAsync) => Dispatch((string)args![0]!),
                _ => throw new InvalidOperationException("Unexpected session operation")
            });
            var response = await DispatchFixtureAsync(reader, delayed, handle, tokens.Access!, ReadRunbook)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(advanced);
            Assert.Equal(expired, clock.Now >= directoryDeadline);
            Assert.Equal(1, sends);
            Assert.True(clock.Now < binding.ExpiresAt && clock.Now < binding.Path.ExpiresAt);
            await ReadLiveRenewalInputAsync(writer, tokens.Access!, TokenTypeIdentifiers.AccessToken, member.Id);
            Assert.Equal(!expired, await principal.CanDeliverAsync(default));
            if (expired) Assert.Equal((404, ""), response);
            else AssertRunbook(response);
        }, EnableServiceEntry);
}
