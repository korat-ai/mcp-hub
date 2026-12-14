using System.Data;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Auth.Tests.TestPostgres;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExchangePolicyRequiresTheSavedInputAndItsExactAuthority(bool member) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            var actor = member ? employee : owner;
            using var browser = ConsentBrowser(app, actor);
            if (member) await ApproveConfirmationAsync(app, owner, employee, browser);
            var url = ConsentUrl(member ? null : owner.PrivateSpaceId);
            var form = member ? await ConfirmationFormAsync(browser, url) : await GetConsentFormAsync(browser, url, null);
            using var response = await PostConsentAsync(browser, form.Submit(member ? "member_activate" : "allow", null));
            AssertConsentCallback(response, form.Hidden["state"]);
            var code = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].Single()!;

            // Exercise the policy independently of the endpoint parser. Use the
            // real code and leave tracked entries untouched by bulk writes below.
            await using var scope = app.Services.CreateAsyncScope();
            var policy = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
            var tokens = db.Set<OpenIddictEntityFrameworkCoreToken>();
            var token = await tokens.SingleAsync();
            var auth = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().SingleAsync();
            var activation = await db.Set<MemberActivation>().SingleOrDefaultAsync();
            var input = new ExchangeInput(activation?.Id, auth.Id!, actor.Id, ConsentClientId, owner.PrivateSpaceId,
                token.Id!, Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(code))), form.Hidden["resource"],
                !member, !member, false, new(token.CreationDate!.Value), new(token.ExpirationDate!.Value),
                ConsentCallback, form.Hidden["code_challenge"]);
            Task<ExchangeAuthority?> Read(ExchangeInput expected, bool redeemed = false) =>
                policy.ReadExchangeAuthorityAsync(db, expected, redeemed, !redeemed, DateTimeOffset.UtcNow, default);

            Assert.Null(await Read(input));
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var authority = Assert.IsType<ExchangeAuthority>(await Read(input));
            Assert.Equal(member, authority.Member is not null);
            Assert.Equal(input.ExpiresAt, authority.NotAfter);
            await using var writer = Database(app);
            async Task RequiresWait(FormattableString statement)
            {
                var busy = await Assert.ThrowsAsync<PostgresException>(() => writer.Database.ExecuteSqlAsync(statement));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, busy.SqlState);
            }
            // The input excludes even a foreign-key reader. The grant still
            // permits other readers, but no concurrent authority updates.
            await RequiresWait($"""SELECT 1 FROM "OpenIddictTokens" WHERE "Id" = {token.Id} FOR KEY SHARE NOWAIT""");
            await writer.Database.ExecuteSqlAsync($"""SELECT 1 FROM "OpenIddictAuthorizations" WHERE "Id" = {auth.Id} FOR SHARE NOWAIT""");
            await RequiresWait($"""SELECT 1 FROM "OpenIddictAuthorizations" WHERE "Id" = {auth.Id} FOR NO KEY UPDATE NOWAIT""");
            await RequiresWait($"""SELECT 1 FROM "Spaces" WHERE "Id" = {input.SpaceId} FOR NO KEY UPDATE NOWAIT""");
            if (member)
            {
                await RequiresWait($"""SELECT 1 FROM "OrganizationMembers" WHERE "UserId" = {actor.Id} FOR NO KEY UPDATE NOWAIT""");
                await RequiresWait($"""SELECT 1 FROM "MemberServiceRequests" WHERE "Id" = {activation!.RequestId} FOR NO KEY UPDATE NOWAIT""");
                await RequiresWait($"""SELECT 1 FROM "McpServers" WHERE "SpaceId" = {input.SpaceId} FOR NO KEY UPDATE NOWAIT""");
            }
            Assert.Null(await Read(input, redeemed: true));
            Assert.Null(await Read(input with { ReferenceDigest = Convert.ToBase64String(new byte[32]) }));
            Assert.Null(await Read(input with { RedirectUri = ConsentCallback + "/other" }));
            Assert.Null(await Read(input with { Refresh = true }));
            Assert.Null(await Read(input with { Resource = ConsentOrigin + "/mcp/" + employee.PrivateSpaceId }));
            if (member)
            {
                Assert.Null(await Read(input with { Challenge = WebEncoders.Base64UrlEncode(new byte[32]) }));
                Assert.Null(await Read(input with { ActivationId = null, OfflineAccess = true }));
                Assert.Null(await Read(input with { OfflineAccess = true }));
            }

            Assert.Equal(1, await tokens.ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, Statuses.Redeemed)));
            Assert.Null(await Read(input));
            Assert.Null(await Read(input, redeemed: true));
            var now = DateTime.UtcNow;
            Assert.Equal(1, await tokens.ExecuteUpdateAsync(u => u.SetProperty(t => t.RedemptionDate, now)));
            Assert.Equal(authority, await Read(input, redeemed: true));
            if (member)
                Assert.Equal(2, await db.Set<MemberConsentProof>().ExecuteDeleteAsync());
            else
                Assert.Equal(1, await db.Spaces.Where(s => s.Id == input.SpaceId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.OwnerUserId, Guid.NewGuid().ToString("N"))));
            Assert.Null(await Read(input, redeemed: true));
            Assert.Equal(Statuses.Valid, token.Status);
            await tx.RollbackAsync();
        });
}
