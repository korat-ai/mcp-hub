using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

// All requests go through the real browser sign-in and sharing endpoints on
// TestServer. The IdP is synthetic. No live gateway or tool is involved.
public sealed partial class OrganizationSharingWebTests
{
    private const string Api = "/api/organization-sharing";
    private const string Prior = "20261214061447_AddOrganizationDirectory";
    private static string Spaces(string id) => $"{Api}/spaces/{id}";
    private static string Invite(Guid id) => $"{Api}/invitations/{id}";

    private static async Task<WebApplication> Host(string connection, bool migrate = true, TimeProvider? time = null,
        Orleans.IClusterClient? bindingCluster = null)
    {
        var builder = OrganizationSsoHost.CreateBuilder();
        if (time != null) builder.Services.AddSingleton(time);
        builder.Services.AddDbContextFactory<KoratDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IAuditLog, AuditLogger>();
        builder.Services.AddScoped<EfOrganizationSharing>();
        if (bindingCluster is null) builder.Services.AddLocalBindingFixture();
        else
        {
            builder.Services.AddSingleton(bindingCluster);
            builder.Services.AddSpaceBindingCommands();
            builder.Services.AddMemberAccessCommands();
        }
        builder.Services.AddAntiforgery(opts => opts.HeaderName = "X-XSRF-TOKEN");
        var app = builder.Build();
        OrganizationSsoHost.Map(app);
        app.UseAntiforgery();
        app.MapOrganizationSharing();
        app.MapGet("/test/csrf", (HttpContext ctx, IAntiforgery csrf) =>
            Results.Text(csrf.GetAndStoreTokens(ctx).RequestToken!));
        await using var db = Factory(app).CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync(migrate ? null : Prior);
        await app.StartAsync();
        return app;
    }

    private static IDbContextFactory<KoratDbContext> Factory(WebApplication app) =>
        app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();

    private static async Task<HttpClient> Login(WebApplication app, string subject, params Claim[] profileClaims)
    {
        var client = await OrganizationSsoHost.SignInAsync(app, subject, null, profileClaims);
        using var response = await client.GetAsync("/test/csrf");
        response.EnsureSuccessStatusCode();
        var cookies = client.DefaultRequestHeaders.GetValues("Cookie").Single();
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", cookies + "; " + response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", await response.Content.ReadAsStringAsync());
        return client;
    }

    private static async Task<SharingOverview> Overview(HttpClient client)
    {
        using var response = await client.GetAsync(Api);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<SharingOverview>())!;
    }

    private static async Task<HttpStatusCode> Send(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        return response.StatusCode;
    }

    private static object Command(Guid accountId) => new { accountId, operationId = Guid.NewGuid() };
    private static object Target(Guid accountId, SharingSpace space, Guid recipientId) =>
        new { accountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId, recipientId };

    private static async Task<SharingSpace> Enable(HttpClient client, SharingOverview before)
    {
        var space = Assert.Single(before.OwnedSpaces);
        var request = new { before.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        var path = Spaces(space.SpaceId) + "/enable";
        Assert.Equal(NoContent, await Send(client, path, request));
        Assert.Equal(NoContent, await Send(client, path, request));
        Assert.Equal(Conflict, await Send(client, path, request with { organizationName = "Other" }));
        var after = await Overview(client);
        Assert.Single(after.Organizations);
        var enabled = Assert.Single(after.OwnedSpaces);
        Assert.Equal(space.SpaceId, enabled.SpaceId);
        Assert.NotNull(enabled.BindingId);
        Assert.Equal(after.Organizations.Single().Id, enabled.OrganizationId);
        return enabled;
    }

    [Fact]
    public Task OwnerAndRecipientKeepPrivateAccountsAndRevokePrecisely() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection, migrate: false);
        using var owner = await Login(app, "marina");
        using var receiver = await Login(app, "anna");
        using var third = await Login(app, "other");
        await using var db = Factory(app).CreateDbContext();
        var migration = db.GetService<IMigrator>();
        var original = await db.Spaces.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(3, original.Count);
        await migration.MigrateAsync();
        var manager = await Overview(owner);
        var colleague = await Overview(receiver);
        var unrelated = await Overview(third);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId);
        var invitation = Target(manager.AccountId, space, colleague.AccountId);
        Assert.Equal(NoContent, await Send(owner, path + "/invite", invitation));
        Assert.Equal(NoContent, await Send(owner, path + "/invite", invitation));
        var pending = Assert.Single((await Overview(receiver)).Received);
        Assert.Equal("pending", pending.Status);
        Assert.Equal(space.SpaceId, pending.SpaceId);
        Assert.Empty((await Overview(third)).Received);
        Assert.Equal(NotFound, await Send(third, Invite(pending.Id) + "/accept", Command(unrelated.AccountId)));
        Assert.Equal(NotFound, await Send(receiver, Invite(pending.Id) + "/revoke", Command(colleague.AccountId)));
        Assert.Equal(NotFound, await Send(receiver, path + "/invite", Target(colleague.AccountId, space, unrelated.AccountId)));
        var disable = new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId };
        Assert.Equal(Conflict, await Send(owner, path + "/disable", disable));
        var accept = Command(colleague.AccountId);
        Assert.Equal(NoContent, await Send(receiver, Invite(pending.Id) + "/accept", accept));
        Assert.Equal(Conflict, await Send(receiver, Invite(pending.Id) + "/accept", Command(colleague.AccountId)));
        // A second provider link must not prevent the original owner from
        // withdrawing an assignment or cause a switch to another subject.
        db.ExternalLogins.Add(new ExternalLogin
        {
            Id = Guid.NewGuid(), UserId = new(manager.AccountId), LinkedAt = DateTimeOffset.UtcNow,
            ProviderUserId = "another-subject", Provider = LoginProvider.KoratSso, EmailAtLink = "second@example.test", EmailVerified = true
        });
        await db.SaveChangesAsync();
        Assert.Equal("accepted", Assert.Single((await Overview(owner)).Sent).Status);
        Assert.Equal("accepted", Assert.Single((await Overview(receiver)).Received).Status);
        Assert.Empty((await Overview(receiver)).Organizations);
        Assert.Equal(Conflict, await Send(owner, path + "/disable", disable));
        Assert.Equal(0, await db.Grants.CountAsync());
        Assert.Equal(0, await db.AgentClients.CountAsync());
        Assert.Equal(3, await db.SpaceMembers.CountAsync());
        Assert.Equal(3, await db.Spaces.CountAsync());
        var refused = await Assert.ThrowsAsync<PostgresException>(() => migration.MigrateAsync(Prior));
        Assert.Equal("Detach shared Spaces before rolling back organization sharing", refused.MessageText);
        // A newer migration can commit its Down before the live binding
        // blocks removal of sharing. Restore the full schema before serving.
        await migration.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(pending.Id, Assert.Single((await Overview(receiver)).Received).Id);

        var revoke = Command(manager.AccountId);
        Assert.Equal(NoContent, await Send(owner, Invite(pending.Id) + "/revoke", revoke));
        Assert.Equal(NoContent, await Send(owner, Invite(pending.Id) + "/revoke", revoke));
        Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync());
        Assert.False(await db.Set<MemberInvalidationSchedule>().AnyAsync());
        Assert.Equal(NoContent, await Send(receiver, Invite(pending.Id) + "/accept", accept));
        Assert.Empty((await Overview(receiver)).Received);
        Assert.Empty((await Overview(owner)).Sent);
        Assert.Equal(NoContent, await Send(owner, path + "/disable", disable));

        var again = new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId };
        Assert.Equal(NoContent, await Send(owner, path + "/enable", again));
        var next = Assert.Single((await Overview(owner)).OwnedSpaces);
        Assert.NotEqual(space.BindingId, next.BindingId);
        Assert.Equal(NotFound, await Send(owner, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        Assert.Equal(NoContent, await Send(owner, path + "/disable", new
        {
            manager.AccountId, operationId = Guid.NewGuid(), next.OrganizationId, next.BindingId
        }));
        Assert.True(await db.AuditEvents.CountAsync(e => e.Action == AuditActions.OrganizationSharing) >= 7);
        foreach (var audit in await db.AuditEvents.AsNoTracking().ToListAsync())
        {
            Assert.DoesNotContain("example.test", audit.DetailsJson ?? "");
            Assert.DoesNotContain("marina", audit.DetailsJson ?? "");
            Assert.DoesNotContain("anna", audit.DetailsJson ?? "");
        }
        await migration.MigrateAsync(Prior);
        var after = await db.Spaces.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(original.Select(s => (s.Id, s.OwnerUserId, s.Slug, s.IsDefault, s.DisplayName)),
            after.Select(s => (s.Id, s.OwnerUserId, s.Slug, s.IsDefault, s.DisplayName)));
        Assert.Equal(3, await db.SpaceMembers.CountAsync(m => m.Role == SpaceMemberRole.Owner));
    });

    private static async Task<SharingActor> Actor(WebApplication app, HttpClient client)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Cookie = client.DefaultRequestHeaders.GetValues("Cookie").Single();
        return (await scope.ServiceProvider.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default))!;
    }

    private static async Task SetDisplayName(KoratDbContext db, Guid accountId, string name) =>
        Assert.Equal(1, await db.Users.Where(u => u.Id == new UserId(accountId))
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.DisplayName, name)));

    [Fact]
    public void PaddingAndCaseDoNotTurnAnIdentifierIntoAProfileLabel()
    {
        Assert.Null(EfOrganizationSharing.DisplayLabel("  MEMBER-1", " member-1 "));
        Assert.Equal("Anna M.", EfOrganizationSharing.DisplayLabel("  Anna M.  ", " member-1 "));
    }

    [Theory]
    [InlineData("Anna Moreno")]
    [InlineData("Мария O’Connor")]
    [InlineData(null)]
    public Task AcceptedRecipientNameComesFromStandardIdToken(string? name) => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina", new Claim("name", "Marina Costa"));
        using var guest = name == null ? await Login(app, "anna") : await Login(app, "anna", new Claim("name", name));
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var title = Assert.Single(colleague.OwnedSpaces).Name;
        if (name == null) Assert.DoesNotContain("anna", title, StringComparison.OrdinalIgnoreCase);
        else Assert.Equal(name, title);

        var space = await Enable(owner, manager);
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        var pending = Assert.Single((await Overview(guest)).Received);
        Assert.Equal(("Marina Costa", space.SpaceId), (pending.SpaceName, pending.SpaceId));
        Assert.Null(Assert.Single((await Overview(owner)).Sent).RecipientName);

        Assert.Equal(NoContent, await Send(guest, Invite(pending.Id) + "/accept", Command(colleague.AccountId)));
        var accepted = Assert.Single((await Overview(owner)).Sent);
        Assert.Equal("accepted", accepted.Status);
        Assert.Equal(colleague.AccountId, accepted.RecipientId);
        Assert.Equal(name, accepted.RecipientName);
        Assert.Equal((pending.SpaceName, pending.SpaceId), (accepted.SpaceName, accepted.SpaceId));
    });

    [Fact]
    public Task SentNamesFollowTheAcceptedInvitationAndItsExactRecipientLogin() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        using var other = await Login(app, "other");
        var manager = await Overview(owner);
        var guestAccount = (await Overview(guest)).AccountId;
        var otherAccount = (await Overview(other)).AccountId;
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId) + "/invite";
        await using var db = Factory(app).CreateDbContext();
        const string name = "Anna Moreno";
        await SetDisplayName(db, guestAccount, $"  {name}  ");
        await SetDisplayName(db, otherAccount, name);
        Assert.Equal(NoContent, await Send(owner, path, Target(manager.AccountId, space, guestAccount)));
        Assert.Equal(NoContent, await Send(owner, path, Target(manager.AccountId, space, otherAccount)));
        var first = Assert.Single((await Overview(guest)).Received);
        var second = Assert.Single((await Overview(other)).Received);
        Assert.Null(first.RecipientName);
        Assert.All((await Overview(owner)).Sent, invite => Assert.Null(invite.RecipientName));

        Assert.Equal(NoContent, await Send(guest, Invite(first.Id) + "/accept", Command(guestAccount)));
        var wire = await owner.GetFromJsonAsync<JsonElement>(Api);
        var rows = wire.GetProperty("sent").EnumerateArray().ToDictionary(invite => invite.GetProperty("id").GetGuid());
        Assert.Equal(name, rows[first.Id].GetProperty("recipientName").GetString());
        var check = rows[first.Id].GetProperty("assignmentCheck");
        Assert.Equal(new[] { "checkedAt", "state" }, check.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("matched", check.GetProperty("state").GetString());
        Assert.Equal(TimeSpan.Zero, check.GetProperty("checkedAt").GetDateTimeOffset().Offset);
        Assert.False(rows[second.Id].TryGetProperty("assignmentCheck", out _));
        Assert.False(rows[second.Id].TryGetProperty("recipientName", out var pendingName) &&
            pendingName.ValueKind != JsonValueKind.Null);
        var received = await Overview(guest);
        Assert.Empty(received.Sent);
        Assert.Null(Assert.Single(received.Received).RecipientName);
        var guestWire = await guest.GetFromJsonAsync<JsonElement>(Api);
        Assert.False(Assert.Single(guestWire.GetProperty("received").EnumerateArray()).TryGetProperty("assignmentCheck", out _));

        Assert.Equal(NoContent, await Send(other, Invite(second.Id) + "/accept", Command(otherAccount)));
        var accepted = (await Overview(owner)).Sent.ToDictionary(invite => invite.Id);
        Assert.Equal((guestAccount, name), (accepted[first.Id].RecipientId, accepted[first.Id].RecipientName));
        Assert.Equal((otherAccount, name), (accepted[second.Id].RecipientId, accepted[second.Id].RecipientName));

        foreach (var identifier in new[] { "  AnNa  ", guestAccount.ToString(), "anna@example.invalid" })
        {
            await SetDisplayName(db, guestAccount, identifier);
            var sent = (await Overview(owner)).Sent.ToDictionary(invite => invite.Id);
            Assert.Null(sent[first.Id].RecipientName);
            Assert.Equal("matched", sent[first.Id].AssignmentCheck?.State);
            Assert.Equal(name, sent[second.Id].RecipientName);
        }
        await SetDisplayName(db, guestAccount, name);

        var account = db.Users.Where(u => u.Id == new UserId(guestAccount));
        Assert.Equal(1, await account.ExecuteUpdateAsync(set => set.SetProperty(u => u.Status, UserStatus.Suspended)));
        var unavailable = Assert.Single((await Overview(owner)).Sent, invite => invite.Id == first.Id);
        Assert.Null(unavailable.RecipientName);
        Assert.Equal("unconfirmed", unavailable.AssignmentCheck?.State);
        Assert.Equal(1, await account.ExecuteUpdateAsync(set => set.SetProperty(u => u.Status, UserStatus.Active)));
        Assert.Equal(name, Assert.Single((await Overview(owner)).Sent, invite => invite.Id == first.Id).RecipientName);

        var login = await db.ExternalLogins.SingleAsync(l => l.UserId == new UserId(guestAccount));
        db.ExternalLogins.Remove(login);
        await db.SaveChangesAsync();
        db.ExternalLogins.Add(login with { Id = Guid.NewGuid() });
        await db.SaveChangesAsync();
        using var relinked = await Login(app, "anna");
        var relinkedOverview = await Overview(relinked);
        Assert.Equal(guestAccount, relinkedOverview.AccountId);
        Assert.Empty(relinkedOverview.Received);
        var afterRelink = (await Overview(owner)).Sent.ToDictionary(invite => invite.Id);
        Assert.Equal("accepted", afterRelink[first.Id].Status);
        Assert.Null(afterRelink[first.Id].RecipientName);
        Assert.Equal("unconfirmed", afterRelink[first.Id].AssignmentCheck?.State);
        Assert.Equal("matched", afterRelink[second.Id].AssignmentCheck?.State);
        Assert.Equal(name, afterRelink[second.Id].RecipientName);

        Assert.Equal(NoContent, await Send(owner, Invite(first.Id) + "/revoke", Command(manager.AccountId)));
        Assert.Equal(NoContent, await Send(owner, path, Target(manager.AccountId, space, guestAccount)));
        var replacement = Assert.Single((await Overview(relinked)).Received);
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Null(Assert.Single((await Overview(owner)).Sent, invite => invite.Id == replacement.Id).RecipientName);
        Assert.Equal(NoContent, await Send(relinked, Invite(replacement.Id) + "/accept", Command(guestAccount)));
        Assert.Equal(name, Assert.Single((await Overview(owner)).Sent, invite => invite.Id == replacement.Id).RecipientName);
    });

    [Fact]
    public Task SentProfilesRequireARecordedAdministrationEpoch() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var account = (await Overview(guest)).AccountId;
        var space = await Enable(owner, manager);
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite", Target(manager.AccountId, space, account)));
        var invitation = Assert.Single((await Overview(guest)).Received);
        Assert.Equal(NoContent, await Send(guest, Invite(invitation.Id) + "/accept", Command(account)));
        var factory = Factory(app);
        await using var db = factory.CreateDbContext();
        await SetDisplayName(db, account, "Anna Moreno");
        Assert.Equal("Anna Moreno", Assert.Single((await Overview(owner)).Sent).RecipientName);

        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "OrganizationMembers" SET "MemberJson" = "MemberJson" - 'AdministrationEpoch'
            WHERE "OrganizationId" = {space.OrganizationId!.Value} AND "UserId" = {manager.AccountId}
            AND ("MemberJson" ->> 'AdministrationEpoch')::bigint = 0
            """));
        var legacy = Assert.Single((await Overview(owner)).Sent);
        Assert.Equal(invitation.Id, legacy.Id);
        Assert.Null(legacy.RecipientName);
        Assert.Null(legacy.AssignmentCheck);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TwoPendingInvitationsRemainIndependentAfterFirstOrganizationJoin(bool sameName) => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var first = await Enable(owner, manager);
        var factory = Factory(app);
        await using (var db = factory.CreateDbContext())
        {
            var key = manager.AccountId.ToString("N");
            db.Spaces.Add(new SpaceRecord { Id = "other", DisplayName = sameName ? first.Name : "Second", OwnerUserId = key });
            db.SpaceMembers.Add(new SpaceMemberRecord { UserId = key, SpaceId = "other", Role = SpaceMemberRole.Owner });
            await db.SaveChangesAsync();
        }
        Assert.Equal(NoContent, await Send(owner, Spaces("other") + "/enable",
            new { manager.AccountId, first.OrganizationId, operationId = Guid.NewGuid() }));
        var second = (await Overview(owner)).OwnedSpaces.Single(s => s.SpaceId == "other");
        Assert.Equal(sameName, first.Name == second.Name);
        foreach (var space in new[] { first, second })
            Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite",
                Target(manager.AccountId, space, colleague.AccountId)));
        var incoming = (await Overview(guest)).Received;
        Assert.Equal(2, incoming.Count);
        var actor = await Actor(app, guest);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        Assert.Null(await store.ResolveAsync(actor, first.SpaceId));
        Assert.Equal(NoContent, await Send(guest, Invite(incoming[0].Id) + "/accept", Command(colleague.AccountId)));
        Assert.Equal(2, (await Overview(guest)).Received.Count);
        Assert.Equal(NoContent, await Send(guest, Invite(incoming[1].Id) + "/accept", Command(colleague.AccountId)));
        var sent = (await Overview(owner)).Sent;
        Assert.Equal(2, sent.Count);
        // Cover both removal orders without relying on the order of the overview.
        var removed = Assert.Single(sent, i => i.SpaceId == (sameName ? second : first).SpaceId);
        var retained = Assert.Single(sent, i => i.SpaceId == (sameName ? first : second).SpaceId);
        Assert.All(sent, i =>
        {
            Assert.Equal("accepted", i.Status);
            Assert.Equal(colleague.AccountId, i.RecipientId);
        });
        Assert.Equal(sameName, removed.SpaceName == retained.SpaceName);
        var path = await store.ResolveAsync(actor, retained.SpaceId);
        Assert.NotNull(path);
        Assert.NotNull(await store.ResolveAsync(actor, removed.SpaceId));
        Assert.Equal(NoContent, await Send(owner, Invite(removed.Id) + "/revoke", Command(manager.AccountId)));
        Assert.Null(await store.ResolveAsync(actor, removed.SpaceId));
        Assert.Equal(path, await store.ResolveAsync(actor, retained.SpaceId));
        Assert.Equal(retained.Id, Assert.Single((await Overview(owner)).Sent).Id);
        Assert.Equal(retained.Id, Assert.Single((await Overview(guest)).Received).Id);
    });

    [Fact]
    public Task RelinkedOwnerMayRetireButCannotReviveOldAssignment() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId);
        Assert.Equal(NoContent, await Send(owner, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        var id = Assert.Single((await Overview(guest)).Received).Id;
        Assert.Equal(NoContent, await Send(guest, Invite(id) + "/accept", Command(colleague.AccountId)));
        await using (var db = Factory(app).CreateDbContext())
        {
            await SetDisplayName(db, colleague.AccountId, "Anna Moreno");
            Assert.Equal("Anna Moreno", Assert.Single((await Overview(owner)).Sent).RecipientName);
            var login = await db.ExternalLogins.SingleAsync(l => l.ProviderUserId == "marina");
            db.ExternalLogins.Remove(login);
            await db.SaveChangesAsync();
            db.ExternalLogins.Add(login with { Id = Guid.NewGuid() });
            await db.SaveChangesAsync();
        }
        Assert.Equal(Forbidden, (await owner.GetAsync(Api)).StatusCode);
        using var replacement = await Login(app, "marina");
        Assert.Empty((await Overview(guest)).Received);
        var recovery = await Overview(replacement);
        Assert.True(Assert.Single(recovery.OwnedSpaces).NeedsReset);
        Assert.Equal(space.BindingId, Assert.Single(recovery.OwnedSpaces).BindingId);
        var retiring = Assert.Single(recovery.Sent);
        Assert.Equal(id, retiring.Id);
        Assert.Equal("accepted", retiring.Status);
        Assert.Null(retiring.RecipientName);
        Assert.Null(retiring.AssignmentCheck);
        Assert.Equal(NotFound, await Send(replacement, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        Assert.Equal(NoContent, await Send(replacement, Invite(id) + "/revoke", Command(manager.AccountId)));
        Assert.Equal(NoContent, await Send(replacement, path + "/disable",
            new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId, space.BindingId }));
        Assert.Equal(NoContent, await Send(replacement, path + "/enable",
            new { manager.AccountId, operationId = Guid.NewGuid(), space.OrganizationId }));
        Assert.Empty((await Overview(guest)).Received);
        var rebound = Assert.Single((await Overview(replacement)).OwnedSpaces);
        Assert.NotEqual(space.BindingId, rebound.BindingId);
        Assert.Equal(NoContent, await Send(replacement, path + "/invite", Target(manager.AccountId, rebound, colleague.AccountId)));
        var next = Assert.Single((await Overview(guest)).Received);
        Assert.NotEqual(id, next.Id);
        Assert.Null(Assert.Single((await Overview(replacement)).Sent).RecipientName);
        Assert.Equal(NoContent, await Send(guest, Invite(next.Id) + "/accept", Command(colleague.AccountId)));
        Assert.Equal("Anna Moreno", Assert.Single((await Overview(replacement)).Sent).RecipientName);
    });

    [Fact]
    public Task ConcurrentAcceptanceAndWithdrawalNeverRestoreTheAssignment() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId);
        var actor = await Actor(app, guest);
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        for (var i = 0; i < 3; i++)
        {
            var invite = Target(manager.AccountId, space, colleague.AccountId);
            var sent = await Task.WhenAll(Send(owner, path + "/invite", invite), Send(owner, path + "/invite", invite));
            Assert.All(sent, x => Assert.Equal(NoContent, x));
            var id = Assert.Single((await Overview(guest)).Received).Id;
            var results = await Task.WhenAll(Send(guest, Invite(id) + "/accept", Command(colleague.AccountId)),
                Send(owner, Invite(id) + "/revoke", Command(manager.AccountId)));
            Assert.Contains(results[0], new[] { NoContent, Conflict });
            Assert.Equal(NoContent, results[1]);
            Assert.Empty((await Overview(guest)).Received);
            Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        }
    });

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public Task ExpiredOrDeclinedInvitationAllowsNewRequestWithNewId() => WithFreshDatabaseAsync(async connection =>
    {
        var clock = new Clock();
        await using var app = await Host(connection, time: clock);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId) + "/invite";
        Assert.Equal(NoContent, await Send(owner, path, Target(manager.AccountId, space, colleague.AccountId)));
        var expired = Assert.Single((await Overview(guest)).Received);
        clock.Now = expired.ExpiresAt;
        using var currentOwner = await Login(app, "marina");
        using var currentGuest = await Login(app, "anna");
        Assert.Empty((await Overview(currentGuest)).Received);
        Assert.Equal(Conflict, await Send(currentGuest, Invite(expired.Id) + "/accept", Command(colleague.AccountId)));
        Assert.Equal(NoContent, await Send(currentOwner, path, Target(manager.AccountId, space, colleague.AccountId)));
        var next = Assert.Single((await Overview(currentGuest)).Received);
        Assert.NotEqual(next.Id, expired.Id);
        Assert.Equal(NoContent, await Send(currentGuest, Invite(next.Id) + "/decline", Command(colleague.AccountId)));
        Assert.Equal(Conflict, await Send(currentGuest, Invite(next.Id) + "/accept", Command(colleague.AccountId)));
        Assert.Equal(NoContent, await Send(currentOwner, path, Target(manager.AccountId, space, colleague.AccountId)));
        Assert.NotEqual(next.Id, Assert.Single((await Overview(currentGuest)).Received).Id);
    });

    [Fact]
    public Task SuspensionAndReentryRequireANewSpaceAssignment() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var guest = await Login(app, "anna");
        var manager = await Overview(owner);
        var colleague = await Overview(guest);
        var space = await Enable(owner, manager);
        var path = Spaces(space.SpaceId);
        var factory = Factory(app);
        var sharing = new EfOrganizationSharing(factory, TimeProvider.System);
        var directory = new EfOrganizationDirectory(factory, TimeProvider.System);
        var actor = await Actor(app, guest);
        var admin = (await directory.SignInAsync(new(space.OrganizationId!.Value), (await Actor(app, owner)).Identity))!;
        await using var db = factory.CreateDbContext();
        const string name = "Anna Moreno";
        await SetDisplayName(db, colleague.AccountId, name);

        async Task<SpaceAssignment> Join()
        {
            Assert.Equal(NoContent, await Send(owner, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
            var invite = Assert.Single((await Overview(guest)).Received);
            Assert.Equal(NoContent, await Send(guest, Invite(invite.Id) + "/accept", Command(colleague.AccountId)));
            return Assert.IsType<SpaceAssignment>(await sharing.ResolveAsync(actor, space.SpaceId));
        }

        var original = await Join();
        Assert.Equal(name, Assert.Single((await Overview(owner)).Sent).RecipientName);
        var suspended = await directory.ApplyAsync(Guid.NewGuid(),
            new SetLocalSuspension(admin, original.Member.User, original.Member.Generation, true));
        Assert.Null(await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Empty((await Overview(guest)).Received);
        var paused = Assert.Single((await Overview(owner)).Sent);
        Assert.Null(paused.RecipientName);
        Assert.Equal("unconfirmed", paused.AssignmentCheck?.State);
        await directory.ApplyAsync(Guid.NewGuid(), new SetLocalSuspension(admin, original.Member.User, suspended, false));
        Assert.Null(await sharing.ResolveAsync(actor, space.SpaceId));
        Assert.Empty((await Overview(guest)).Received);
        var stale = Assert.Single((await Overview(owner)).Sent);
        Assert.Null(stale.RecipientName);
        Assert.Equal("reinvite", stale.AssignmentCheck?.State);
        Assert.Equal(Conflict, await Send(owner, path + "/invite", Target(manager.AccountId, space, colleague.AccountId)));
        Assert.Equal(NoContent, await Send(owner, Invite(original.AssignmentId) + "/revoke", Command(manager.AccountId)));
        var renewed = await Join();
        Assert.NotEqual(original.Member.Generation, renewed.Member.Generation);
        Assert.NotEqual(original.AssignmentId, renewed.AssignmentId);
        Assert.Equal(original.BindingId, renewed.BindingId);
        var current = Assert.Single((await Overview(owner)).Sent);
        Assert.Equal(name, current.RecipientName);
        Assert.Equal("matched", current.AssignmentCheck?.State);
    });

    [Fact]
    public Task DatabaseRejectsExpiredProofOrAnotherIssuerWithSameSubject() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        var account = await Overview(owner);
        var space = await Enable(owner, account);
        var factory = Factory(app);
        var original = await Actor(app, owner);
        var sharing = new EfOrganizationSharing(factory, TimeProvider.System);
        var command = new DisableSharing(Guid.NewGuid(), space.SpaceId, space.OrganizationId!.Value, space.BindingId!.Value);
        foreach (var actor in new[]
        {
            original with { ProofExpiresAt = DateTimeOffset.UtcNow },
            original with { Identity = original.Identity with { Issuer = "https://new.example.test" } },
            original with { SessionId = Guid.NewGuid() },
            original with { LoginId = Guid.NewGuid() }
        })
        {
            var ex = await Assert.ThrowsAsync<SharingRejected>(() => sharing.ApplyAsync(actor, command));
            Assert.Equal(SharingFailure.Unauthenticated, ex.Reason);
        }
        Assert.Equal(space.BindingId, Assert.Single((await Overview(owner)).OwnedSpaces).BindingId);
    });

    [Fact]
    public Task FailClosedForWrongAccountAndMissingAntiforgery() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "marina");
        using var anonymous = app.GetTestClient();
        Assert.Equal(Unauthorized, (await anonymous.GetAsync(Api)).StatusCode);
        var before = await Overview(owner);
        var path = Spaces(Assert.Single(before.OwnedSpaces).SpaceId) + "/enable";
        var body = new { before.AccountId, operationId = Guid.NewGuid(), organizationName = "Support" };
        Assert.Equal(Conflict, await Send(owner, path, body with { AccountId = Guid.NewGuid() }));
        Assert.Equal(BadRequest, await Send(owner, path, body with { organizationName = "   " }));
        owner.DefaultRequestHeaders.Remove("X-XSRF-TOKEN");
        Assert.Equal(BadRequest, await Send(owner, path, body));
        Assert.Empty((await Overview(owner)).Organizations);
        var cookie = owner.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ")
            .Single(x => x.StartsWith(CanonicalSigninHandler.SessionCookieName + "="));
        owner.DefaultRequestHeaders.Remove("Cookie");
        owner.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(Forbidden, (await owner.GetAsync(Api)).StatusCode);
    });
}
