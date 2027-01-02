using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Endpoints;
using Korat.Cloud.Web.Auth.Services;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public class SigninRoleTests
{
    private const string Email = "member@example.test";
    private static readonly Uri Origin = new("https://hub.example.test");
    private static readonly CanonicalSigninRequest OriginalRequest =
        new(LoginProvider.Google, "google-member", Email, true, "Test User", "/app/");

    private static readonly CanonicalSigninRequest OtherProviderRequest =
        new(LoginProvider.GitHub, "github-member", Email, true, "Test User", "/app/");

    private sealed class Fixture
    {
        // Use the same isolated store when a new request creates a fresh context.
        public DbContextOptions<KoratDbContext> Options { get; } =
            new DbContextOptionsBuilder<KoratDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"), new InMemoryDatabaseRoot())
                .Options;

        public PendingLinkService PendingLinks { get; } =
            new(new EphemeralDataProtectionProvider(), TimeProvider.System);

        public KoratDbContext Database() => new(Options);

        public async Task<IResult> SignInAsync(CanonicalSigninRequest request, HttpContext? context = null)
        {
            await using var db = Database();
            var sessions = new SessionService(db, NullLogger<SessionService>.Instance, TimeProvider.System);
            var provisioning = new UserProvisioningService(db, TimeProvider.System,
                NullLogger<UserProvisioningService>.Instance);
            var handler = new CanonicalSigninHandler(
                db, sessions, PendingLinks, provisioning, new NoSessionAuthResolver(),
                NullLogger<CanonicalSigninHandler>.Instance, TimeProvider.System);

            return await handler.CompleteAsync(context ?? NewContext(), request, default);
        }

        public async Task<UserId> RegisterAsync(bool isAdmin = false)
        {
            AssertRedirect("/app/", await SignInAsync(OriginalRequest));
            await using var db = Database();
            var user = await db.Users.SingleAsync();
            Assert.False(user.IsAdmin);
            if (isAdmin)
            {
                // Establish a role already stored in the database before the login under test.
                db.Entry(user).CurrentValues.SetValues(user with { IsAdmin = true });
                await db.SaveChangesAsync();
            }
            return user.Id;
        }

        public async Task SetRoleAsync(bool isAdmin)
        {
            await using var db = Database();
            var user = await db.Users.SingleAsync();
            db.Entry(user).CurrentValues.SetValues(user with { IsAdmin = isAdmin });
            await db.SaveChangesAsync();
        }

        public async Task SetSuspendedAsync()
        {
            await using var db = Database();
            var user = await db.Users.SingleAsync();
            db.Entry(user).CurrentValues.SetValues(user with { Status = UserStatus.Suspended });
            await db.SaveChangesAsync();
        }

        public async Task AssertAccountAsync(UserId id, bool isAdmin, int sessions, int logins,
            UserStatus status = UserStatus.Active, CanonicalSigninRequest? originalRequest = null)
        {
            originalRequest ??= OriginalRequest;
            await using var db = Database();
            var user = await db.Users.SingleAsync();
            Assert.Equal(id, user.Id);
            Assert.Equal(isAdmin, user.IsAdmin);
            Assert.Equal(Email, user.PrimaryEmail);
            Assert.Equal(status, user.Status);

            var identities = await db.ExternalLogins.ToListAsync();
            Assert.Equal(logins, identities.Count);
            Assert.All(identities, identity => Assert.Equal(id, identity.UserId));
            var original = Assert.Single(identities, identity => identity.Provider == originalRequest.Provider);
            Assert.Equal(originalRequest.ProviderUserId, original.ProviderUserId);
            Assert.Equal(Email, original.EmailAtLink);
            Assert.True(original.EmailVerified);

            var ownerId = id.Value.ToString("N");
            var space = await db.Spaces.SingleAsync();
            Assert.Equal(ownerId, space.OwnerUserId);
            Assert.True(space.IsDefault);
            var member = await db.SpaceMembers.SingleAsync();
            Assert.Equal(space.Id, member.SpaceId);
            Assert.Equal(ownerId, member.UserId);
            Assert.Equal(SpaceMemberRole.Owner, member.Role);

            var storedSessions = await db.AuthSessions.ToListAsync();
            Assert.Equal(sessions, storedSessions.Count);
            Assert.All(storedSessions, session => Assert.Equal(id, session.UserId));
        }
    }

    private sealed class NoSessionAuthResolver : IAuthResolver
    {
        public Task<ResolvedIdentity?> ResolveAsync(HttpContext ctx, CancellationToken ct) =>
            Task.FromResult<ResolvedIdentity?>(null);
    }

    private static DefaultHttpContext NewContext() => new()
    {
        Connection = { RemoteIpAddress = IPAddress.Loopback },
    };

    private static void AssertRedirect(string expected, IResult result) =>
        Assert.Equal(expected, Assert.IsType<RedirectHttpResult>(result).Url);

    [Theory]
    [InlineData(LoginProvider.MagicLink, Email)]
    [InlineData(LoginProvider.Google, "  Member@Example.Test  ")]
    [InlineData(LoginProvider.KoratSso, Email)]
    public async Task VerifiedRegistration_CreatesNonAdminWithDefaultSpace(LoginProvider provider, string email)
    {
        var fixture = new Fixture();
        var request = OriginalRequest with { Provider = provider, ProviderUserId = "registered-member", Email = email };

        AssertRedirect("/app/", await fixture.SignInAsync(request));

        await using var db = fixture.Database();
        var id = (await db.Users.SingleAsync()).Id;
        await fixture.AssertAccountAsync(id, isAdmin: false, sessions: 1, logins: 1, originalRequest: request);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReturningIdentity_PreservesStoredRole(bool isAdmin, bool emailVerified)
    {
        var fixture = new Fixture();
        var id = await fixture.RegisterAsync(isAdmin);

        AssertRedirect("/app/", await fixture.SignInAsync(OriginalRequest with
        {
            EmailVerified = emailVerified,
        }));
        await fixture.AssertAccountAsync(id, isAdmin, sessions: 2, logins: 1);

        // The stable provider subject can return with a different email claim.
        AssertRedirect("/app/", await fixture.SignInAsync(OriginalRequest with
        {
            Email = "new-address@example.test",
            EmailVerified = emailVerified,
        }));
        await fixture.AssertAccountAsync(id, isAdmin, sessions: 3, logins: 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturningIdentity_UsesRoleRevokedInDatabase(bool emailVerified)
    {
        var fixture = new Fixture();
        var id = await fixture.RegisterAsync(isAdmin: true);
        await fixture.AssertAccountAsync(id, isAdmin: true, sessions: 1, logins: 1);

        await fixture.SetRoleAsync(false);
        await fixture.AssertAccountAsync(id, isAdmin: false, sessions: 1, logins: 1);

        AssertRedirect("/app/", await fixture.SignInAsync(OriginalRequest with
        {
            EmailVerified = emailVerified,
        }));
        await fixture.AssertAccountAsync(id, isAdmin: false, sessions: 2, logins: 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task VerifiedNewIdentity_PreservesRoleThroughPromptAndConfirmation(
        bool initialRole, bool roleAtConfirmation)
    {
        var fixture = new Fixture();
        var id = await fixture.RegisterAsync(initialRole);
        var prompt = NewContext();

        // A verified matching email offers a link to the existing account.
        AssertRedirect("/app/signin/link-confirm", await fixture.SignInAsync(OtherProviderRequest, prompt));
        await fixture.AssertAccountAsync(id, initialRole, sessions: 1, logins: 1);

        if (initialRole != roleAtConfirmation)
            await fixture.SetRoleAsync(roleAtConfirmation);

        // Confirm using the actual pending-link endpoint, its issued cookies, and antiforgery.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => fixture.Database());
        builder.Services.AddSingleton<IPendingLinkService>(fixture.PendingLinks);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ISessionService, SessionService>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAntiforgery(options => options.HeaderName = "X-XSRF-TOKEN");
        await using var app = builder.Build();
        app.UseAntiforgery();
        app.MapPendingLinkEndpoints();
        app.MapGet("/test/csrf", (HttpContext ctx, IAntiforgery csrf) =>
            Results.Text(csrf.GetAndStoreTokens(ctx).RequestToken!));
        await app.StartAsync();

        var cookies = new CookieContainer();
        foreach (var cookie in prompt.Response.Headers.SetCookie)
            cookies.SetCookies(Origin, cookie!);
        using var client = app.GetTestClient();
        client.BaseAddress = Origin;
        client.DefaultRequestHeaders.Add("Cookie", cookies.GetCookieHeader(Origin));

        using var shown = await client.GetFromJsonAsync<JsonDocument>("/api/auth/pending-link");
        Assert.NotNull(shown);
        Assert.Equal("GitHub", shown.RootElement.GetProperty("provider").GetString());
        Assert.Equal(Email, shown.RootElement.GetProperty("email").GetString());
        var promptId = shown.RootElement.GetProperty("promptId").GetString();
        Assert.False(string.IsNullOrEmpty(promptId));

        using var csrfResponse = await client.GetAsync("/test/csrf");
        csrfResponse.EnsureSuccessStatusCode();
        foreach (var cookie in csrfResponse.Headers.GetValues("Set-Cookie"))
            cookies.SetCookies(Origin, cookie);
        using var confirm = new HttpRequestMessage(HttpMethod.Post, "/api/auth/pending-link/confirm");
        confirm.Headers.Add("Cookie", cookies.GetCookieHeader(Origin));
        confirm.Headers.Add("X-XSRF-TOKEN", await csrfResponse.Content.ReadAsStringAsync());
        confirm.Headers.Add("X-Korat-Link-Prompt", promptId);
        using var confirmation = await client.SendAsync(confirm);
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);
        foreach (var cookie in confirmation.Headers.GetValues("Set-Cookie"))
            cookies.SetCookies(Origin, cookie);
        var sessionCookie = cookies.GetCookies(Origin)[CanonicalSigninHandler.SessionCookieName];
        Assert.NotNull(sessionCookie);
        Assert.True(Guid.TryParseExact(sessionCookie.Value, "N", out var sessionId));

        await fixture.AssertAccountAsync(id, roleAtConfirmation, sessions: 2, logins: 2);
        await using (var db = fixture.Database())
        {
            var session = await db.AuthSessions.SingleAsync(x => x.Id == sessionId);
            Assert.Equal(id, session.UserId);
            Assert.Null(session.RevokedAt);
            var login = await db.ExternalLogins.SingleAsync(x => x.Provider == OtherProviderRequest.Provider);
            Assert.Equal(id, login.UserId);
            Assert.Equal(OtherProviderRequest.ProviderUserId, login.ProviderUserId);
            Assert.Equal(Email, login.EmailAtLink);
            Assert.True(login.EmailVerified);
        }

        AssertRedirect("/app/", await fixture.SignInAsync(OtherProviderRequest));
        await fixture.AssertAccountAsync(id, roleAtConfirmation, sessions: 3, logins: 2);
    }

    [Fact]
    public async Task UnverifiedNewIdentity_CannotRegister()
    {
        var fixture = new Fixture();

        AssertRedirect("/app/signin?error=unverified_email", await fixture.SignInAsync(
            OriginalRequest with { EmailVerified = false }));

        await using var db = fixture.Database();
        Assert.Empty(db.Users);
        Assert.Empty(db.Spaces);
        Assert.Empty(db.SpaceMembers);
        Assert.Empty(db.ExternalLogins);
        Assert.Empty(db.AuthSessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnverifiedNewIdentity_CannotLinkToExistingAccount(bool isAdmin)
    {
        var fixture = new Fixture();
        var id = await fixture.RegisterAsync(isAdmin);

        AssertRedirect("/app/signin?error=unverified_email", await fixture.SignInAsync(
            OtherProviderRequest with { EmailVerified = false }));

        await fixture.AssertAccountAsync(id, isAdmin, sessions: 1, logins: 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuspendedAccount_RejectsExistingAndNewIdentity(bool isAdmin, bool newIdentity)
    {
        var fixture = new Fixture();
        var id = await fixture.RegisterAsync(isAdmin);
        await fixture.SetSuspendedAsync();

        AssertRedirect("/app/signin?error=signin_failed", await fixture.SignInAsync(
            newIdentity ? OtherProviderRequest : OriginalRequest));

        await fixture.AssertAccountAsync(id, isAdmin, sessions: 1, logins: 1, status: UserStatus.Suspended);
    }
}
