using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ClientRestartComparesExactCallbackStringsAndRestoresTheSeededRequirements() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            await using var scope = app.Services.CreateAsyncScope();
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var options = new SpaceMcpOAuthOptions { ClientId = ConsentClientId };
            const string alternate = "https://client.example.test/other";
            const string explicitPort = "https://client.example.test:443/other";
            await using var db = Database(app);
            async Task<OpenIddictEntityFrameworkCoreApplication> SeedAsync(params string[] callbacks)
            {
                await SpaceMcpOAuthClientSeeder.UpsertAsync(manager,
                    options with { RedirectUris = callbacks }, CancellationToken.None);
                return await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().SingleAsync();
            }

            var first = await SeedAsync(ConsentCallback, alternate);
            var reordered = await SeedAsync(alternate, ConsentCallback);
            Assert.Equal(first.ConcurrencyToken, reordered.ConcurrencyToken);
            Assert.Equal(new Uri(alternate), new Uri(explicitPort));
            var changed = await SeedAsync(ConsentCallback, explicitPort);
            Assert.NotEqual(first.ConcurrencyToken, changed.ConcurrencyToken);
            Assert.Contains(explicitPort, changed.RedirectUris);
            Assert.DoesNotContain(alternate, changed.RedirectUris);

            var client = await manager.FindByClientIdAsync(ConsentClientId);
            Assert.NotNull(client);
            var drifted = SpaceMcpOAuthClientSeeder.BuildDescriptor(
                options with { RedirectUris = [ConsentCallback, explicitPort] });
            drifted.Requirements.Clear();
            await manager.UpdateAsync(client, drifted);
            var restored = await SeedAsync(ConsentCallback, explicitPort);
            Assert.Contains(Requirements.Features.ProofKeyForCodeExchange, restored.Requirements);
            Assert.Equal(restored.ConcurrencyToken, (await SeedAsync(explicitPort, ConsentCallback)).ConcurrencyToken);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClientRestartPreservesApprovalOnlyForUnchangedRegistration(bool changeCallback) =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            var approved = await ApproveConfirmationAsync(writer, owner, employee, browser);
            await using var db = Database(reader);
            var requests = db.Set<MemberServiceRequest>().AsNoTracking();
            var original = await requests.SingleAsync();
            Assert.Null(original.RegistrationInvalidatedAt);

            // Repeat startup seeding in another host's scope after the owner has approved.
            const string alternate = "https://client.example.test/other";
            if (changeCallback)
            {
                var options = reader.Services.GetRequiredService<SpaceMcpOAuthOptions>();
                await using var scope = reader.Services.CreateAsyncScope();
                var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
                await SpaceMcpOAuthClientSeeder.UpsertAsync(manager,
                    options with { RedirectUris = [ConsentCallback, alternate] }, CancellationToken.None);
            }
            else
                await SpaceMcpOAuthClientSeeder.SeedAsync(reader.Services, reader.Logger, CancellationToken.None);

            var registration = await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().SingleAsync();
            Assert.Equal(original.ApplicationId, registration.Id);
            var after = await requests.SingleAsync();
            using var returning = ConsentBrowser(reader, employee);
            if (changeCallback)
            {
                Assert.NotEqual(original.ApplicationVersion, registration.ConcurrencyToken);
                Assert.Contains(alternate, registration.RedirectUris);
                Assert.NotNull(after.RegistrationInvalidatedAt);
                Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(returning, ConsentUrl()));
                return;
            }

            Assert.Equal(original.ApplicationVersion, registration.ConcurrencyToken);
            Assert.Equivalent(original, after, strict: true);
            var code = await ConfirmRenewalAsync(returning, approved);
            await AssertConfirmationCommittedAsync(reader.Services, approved, code.Value);
        });
}
