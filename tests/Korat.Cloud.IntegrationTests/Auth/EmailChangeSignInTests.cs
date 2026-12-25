using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Cloud.IntegrationTests.Auth;

/// <summary>
/// The account follows its address: after a change the new mailbox signs in to the account and the
/// old one does not, because losing the old mailbox is the usual reason to change it.
/// </summary>
public sealed class EmailChangeSignInTests(KoratIntegrationFixture fixture)
    : IClassFixture<KoratIntegrationFixture>
{
    [Fact]
    public async Task AfterTheChange_OnlyTheNewAddressOpensTheAccount()
    {
        var oldEmail = NewAddress("old");
        var newEmail = NewAddress("new");
        var user = await SignInAsync(oldEmail);
        Assert.NotNull(user);
        Assert.Equal(user, await SignInAsync(oldEmail));

        var openLink = await AddMagicLinkAsync(oldEmail);
        await ChangeEmailAsync(user!.Value, newEmail);

        Assert.Equal(user, await SignInAsync(newEmail));
        var oldMailbox = await SignInAsync(oldEmail);
        Assert.NotNull(oldMailbox);
        Assert.NotEqual(user, oldMailbox);
        await using var db = OpenDb();
        Assert.NotNull((await db.MagicLinkTokens.SingleAsync(t => t.Id == openLink)).ConsumedAt);
    }

    [Fact]
    public async Task AccountThatChangedItsAddressEarlier_IsNotOpenedByTheOldMailbox()
    {
        var oldEmail = NewAddress("old");
        var user = await SignInAsync(oldEmail);
        // What a change left behind before the login moved together with the address.
        await using (var db = OpenDb())
        {
            var row = await db.Users.SingleAsync(u => u.Id == user!.Value);
            db.Entry(row).CurrentValues.SetValues(row with { PrimaryEmail = NewAddress("new") });
            await db.SaveChangesAsync();
        }

        Assert.NotEqual(user, await SignInAsync(oldEmail));
    }

    [Fact]
    public async Task AddressGivenUpByOneAccount_CanBeTakenByAnother()
    {
        var shared = NewAddress("shared");
        var first = await SignInAsync(shared);
        await ChangeEmailAsync(first!.Value, NewAddress("first"));
        var second = await SignInAsync(NewAddress("second"));
        await ChangeEmailAsync(second!.Value, shared);

        Assert.Equal(second, await SignInAsync(shared));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static string NewAddress(string name) => $"{name}-{Guid.NewGuid():N}@example.com";

    private KoratDbContext OpenDb() =>
        fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<KoratDbContext>();

    /// <summary>What GET /signin/magic-link/consume does with a valid link. Returns who is signed in.</summary>
    private async Task<UserId?> SignInAsync(string email)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        await scope.ServiceProvider.GetRequiredService<CanonicalSigninHandler>().CompleteAsync(ctx,
            new CanonicalSigninRequest(LoginProvider.MagicLink, MagicLinkService.ProviderUserId(email),
                email, true, null, "/app/"), default);

        var cookie = ctx.Response.Headers.SetCookie
            .Select(c => Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(c!))
            .SingleOrDefault(c => c.Name == CanonicalSigninHandler.SessionCookieName);
        if (cookie is null) return null;
        var session = Guid.Parse(cookie.Value.Value!);
        await using var db = OpenDb();
        return (await db.AuthSessions.SingleAsync(s => s.Id == session)).UserId;
    }

    private async Task<Guid> AddMagicLinkAsync(string email)
    {
        var id = Guid.NewGuid();
        await using var db = OpenDb();
        db.MagicLinkTokens.Add(new MagicLinkToken
        {
            Id = id, Email = email, TokenHash = AuthTokens.Sha256Hex(id.ToString()),
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task ChangeEmailAsync(UserId user, string newEmail)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var changes = scope.ServiceProvider.GetRequiredService<IEmailChangeService>();
        await changes.RequestAsync(user, newEmail, new Uri("https://test.local"), default);
        var body = fixture.Factory.EmailChangeEmailSender.SentVerifications.Single(m => m.To == newEmail).Body;
        var token = System.Text.RegularExpressions.Regex.Match(body, @"verify-email\?token=([A-Za-z0-9_-]+)").Groups[1].Value;
        Assert.Equal(EmailChangeConfirmStatus.Success, (await changes.ConfirmAsync(user, token, default)).Status);
    }
}
