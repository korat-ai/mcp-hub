using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationSharingWebTests
{
    private static string Access(Guid organization, Guid member) =>
        $"{Api}/organizations/{organization}/members/{member}/access";

    private static async Task<string> ReadAccess(HttpClient admin, Guid account, Guid organization, Guid member,
        bool paused, string state = "local", string? expectedName = null)
    {
        var view = await ReadAccessView(admin, account, organization, member, paused, state, expectedName);
        return view.GetProperty("version").GetString()!;
    }

    private static async Task<JsonElement> ReadAccessView(HttpClient admin, Guid account, Guid organization, Guid member,
        bool paused, string state = "local", string? expectedName = null, int? directoryOffset = null)
    {
        var query = $"{Access(organization, member)}?accountId={account}";
        if (directoryOffset is { } offset) query += $"&directoryOffset={offset}";
        using var response = await admin.GetAsync(query);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        string[] properties = ["accountId", "directoryState", "memberId", "memberName", "organizationId",
            "organizationName", "paused", "version"];
        if (state == "current") properties = [.. properties, "directoryMembership"];
        if (!paused && state is ("current" or "local") && directoryOffset.GetValueOrDefault() == 0)
        {
            properties = [.. properties, "publicationImpact"];
            var impact = view.GetProperty("publicationImpact");
            Assert.Equal(new[] { "approvedPublications", "otherRecipients", "pendingReviews" },
                impact.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.All(impact.EnumerateObject(), p => Assert.Equal(0, p.Value.GetInt32()));
        }
        Assert.Equal(properties.Order(StringComparer.Ordinal),
            view.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(account, view.GetProperty("accountId").GetGuid());
        Assert.Equal(organization, view.GetProperty("organizationId").GetGuid());
        Assert.Equal("Support", view.GetProperty("organizationName").GetString());
        Assert.Equal(member, view.GetProperty("memberId").GetGuid());
        if (expectedName != null) Assert.Equal(expectedName, view.GetProperty("memberName").GetString());
        Assert.Equal(paused, view.GetProperty("paused").GetBoolean());
        Assert.Equal(state, view.GetProperty("directoryState").GetString());
        var version = view.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(version));
        return view;
    }

    private static async Task<SpaceAssignment> Assign(EfOrganizationSharing store,
        HttpClient owner, Guid account, SharingSpace space, HttpClient employee, SharingActor actor)
    {
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite",
            Target(account, space, actor.Identity.User.Value)));
        var invite = Assert.Single((await Overview(employee)).Received, i => i.SpaceId == space.SpaceId);
        Assert.Equal(NoContent, await Send(employee, Invite(invite.Id) + "/accept", Command(actor.Identity.User.Value)));
        var assignment = Assert.IsType<SpaceAssignment>(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Equal(invite.Id, assignment.AssignmentId);
        return assignment;
    }

    [Fact]
    public Task MemberPauseIsScopedAndResumeRequiresFreshAssignments() => WithFreshDatabaseAsync(async connection =>
    {
        var probe = new MemberAccessActivationProbe();
        await using var cluster = MemberAccessCluster(connection, probe);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "manager-a");
        using var otherOwner = await Login(app, "manager-b");
        using var employee = await Login(app, "employee");
        using var colleague = await Login(app, "colleague");
        var account = await Overview(owner);
        var other = await Overview(otherOwner);
        var first = await Enable(owner, account);
        var organization = first.OrganizationId!.Value;
        var outside = await Enable(otherOwner, other);
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var peer = await Actor(app, colleague);
        var personal = Assert.Single((await Overview(employee)).OwnedSpaces);
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        await using (var db = factory.CreateDbContext())
        {
            await SetDisplayName(db, member, "Anna Moreno");
            var key = account.AccountId.ToString("N");
            db.Spaces.Add(new SpaceRecord { Id = "second", DisplayName = "Second", OwnerUserId = key });
            db.SpaceMembers.Add(new SpaceMemberRecord { SpaceId = "second", UserId = key, Role = SpaceMemberRole.Owner });
            await db.SaveChangesAsync();
        }
        Assert.Equal(NoContent, await Send(owner, Spaces("second") + "/enable",
            new { account.AccountId, first.OrganizationId, operationId = Guid.NewGuid() }));
        var second = Assert.Single((await Overview(owner)).OwnedSpaces, s => s.SpaceId == "second");
        var old = await Assign(store, owner, account.AccountId, first, employee, actor);
        await Assign(store, owner, account.AccountId, second, employee, actor);
        var otherPath = await Assign(store, otherOwner, other.AccountId, outside, employee, actor);
        var peerPath = await Assign(store, owner, account.AccountId, first, colleague, peer);

        async Task AssertIsolated()
        {
            Assert.Null(await store.ResolveAsync(actor, first.SpaceId));
            Assert.Null(await store.ResolveAsync(actor, second.SpaceId));
            Assert.Equal(otherPath, await store.ResolveAsync(actor, outside.SpaceId));
            Assert.Equal(peerPath, await store.ResolveAsync(peer, first.SpaceId));
            var view = await Overview(employee);
            Assert.Equal(personal, Assert.Single(view.OwnedSpaces));
            Assert.Equal(otherPath.AssignmentId, Assert.Single(view.Received).Id);
        }

        var path = Access(organization, member);
        var initial = await ReadAccess(owner, account.AccountId, organization, member, false, expectedName: "Anna Moreno");
        Assert.Equal(NoContent, await Send(owner, path + "/pause",
            new { account.AccountId, operationId = Guid.NewGuid(), version = initial }));
        await AssertIsolated();
        var paused = await ReadAccess(owner, account.AccountId, organization, member, true);
        Assert.NotEqual(initial, paused);
        Assert.Equal(NoContent, await Send(owner, path + "/resume",
            new { account.AccountId, operationId = Guid.NewGuid(), version = paused }));
        await AssertIsolated();

        Assert.Equal(Conflict, await Send(owner, Spaces(first.SpaceId) + "/invite", Target(account.AccountId, first, member)));
        Assert.Equal(NoContent, await Send(owner, Invite(old.AssignmentId) + "/revoke", Command(account.AccountId)));
        var renewed = await Assign(store, owner, account.AccountId, first, employee, actor);
        Assert.NotEqual(old.AssignmentId, renewed.AssignmentId);
        Assert.NotEqual(old.Member.Generation, renewed.Member.Generation);
        Assert.Null(await store.ResolveAsync(actor, second.SpaceId));
        Assert.Equal(2, probe.Activations(organization, member).Length);
        Assert.Empty(probe.Activations(outside.OrganizationId!.Value, member));
        Assert.Empty(probe.Activations(organization, peer.Identity.User.Value));
    });

    [Fact]
    public Task MemberAccessDecisionsAreVersionedAndIdempotent() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
        await Assign(store, owner, manager.AccountId, space, employee, actor);

        var path = Access(organization, member);
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var first = new { manager.AccountId, operationId = Guid.NewGuid(), version };
        var second = first with { operationId = Guid.NewGuid() };
        Assert.Equal(Conflict, await Send(owner, path + "/resume", first with { operationId = Guid.NewGuid() }));
        var results = await Task.WhenAll(Send(owner, path + "/pause", first), Send(owner, path + "/pause", second));
        Assert.Equal(new[] { NoContent, Conflict }, results.Order());
        var winner = results[0] == NoContent ? first : second;
        Assert.Equal(NoContent, await Send(owner, path + "/pause", winner));
        var paused = await ReadAccess(owner, manager.AccountId, organization, member, true);
        var resume = new { manager.AccountId, operationId = Guid.NewGuid(), version = paused };
        Assert.Equal(Conflict, await Send(owner, path + "/pause", resume));
        Assert.Equal(Conflict, await Send(owner, path + "/resume", resume with { operationId = winner.operationId }));
        Assert.Equal(Conflict, await Send(owner, path + "/resume", resume with { version = version }));
        using var response = await owner.PostAsJsonAsync(path + "/resume", resume);
        Assert.Equal(NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());

        // Returning to the same state must not make an earlier decision current again.
        var current = await ReadAccess(owner, manager.AccountId, organization, member, false);
        Assert.NotEqual(version, current);
        Assert.Equal(Conflict, await Send(owner, path + "/pause", first with { operationId = Guid.NewGuid() }));
        Assert.Equal(Conflict, await Send(owner, path + "/pause", winner with { version = current }));
        Assert.Equal(NoContent, await Send(owner, path + "/pause", winner));
        Assert.Equal(NoContent, await Send(owner, path + "/resume", resume));
        Assert.Equal(current, await ReadAccess(owner, manager.AccountId, organization, member, false));

        await using var db = Factory(app).CreateDbContext();
        var receipts = await db.Database.SqlQuery<Guid>($"""
            SELECT "OperationId" AS "Value" FROM "DirectoryReceipts"
            WHERE "OrganizationId" = {organization} AND "Action" = 'SetLocalSuspension'
              AND "ActorUserId" = {manager.AccountId} AND "TargetUserId" = {member} AND "InvalidationPending"
            ORDER BY "PolicyRevision"
            """).ToArrayAsync();
        Assert.Equal(new[] { winner.operationId, resume.operationId }, receipts);
        var audit = await db.AuditEvents.AsNoTracking().Where(e => e.Action == "organization.member_access")
            .OrderBy(e => e.Seq).ToArrayAsync();
        Assert.Equal(receipts.Length, audit.Length);
        for (var i = 0; i < audit.Length; i++)
        {
            var row = audit[i];
            Assert.Equal(("organization", organization.ToString("N"), manager.AccountId.ToString("N"), "user", "sso", "success"),
                (row.TargetType, row.TargetId, row.ActorId, row.ActorType, row.AuthKind, row.Outcome));
            Assert.Null(row.SpaceId);
            using var details = JsonDocument.Parse(row.DetailsJson!);
            var data = details.RootElement;
            Assert.Equal(new[] { "action", "memberId", "operationId" },
                data.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal(i == 0 ? "pause" : "resume", data.GetProperty("action").GetString());
            Assert.Equal(member, data.GetProperty("memberId").GetGuid());
            Assert.Equal(receipts[i], data.GetProperty("operationId").GetGuid());
        }
    });

    [Fact]
    public Task MemberAccessRequiresCurrentAdminAndBrowserProof() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "owner");
        using var outsider = await Login(app, "other-owner");
        using var employee = await Login(app, "employee");
        using var successor = await Login(app, "successor");
        var manager = await Overview(owner);
        var other = await Overview(outsider);
        var space = await Enable(owner, manager);
        var otherSpace = await Enable(outsider, other);
        var organization = space.OrganizationId!.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var original = await Assign(store, owner, manager.AccountId, space, employee, actor);
        var next = await Assign(store, owner, manager.AccountId, space, successor, await Actor(app, successor));
        var path = Access(organization, member);
        var query = $"{path}?accountId={manager.AccountId}";
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var command = new { manager.AccountId, operationId = Guid.NewGuid(), version };

        async Task Denied(HttpClient client, Guid account, string route, System.Net.HttpStatusCode expected)
        {
            using var read = await client.GetAsync($"{route}?accountId={account}");
            Assert.Equal(expected, read.StatusCode);
            Assert.Equal(expected, await Send(client, route + "/pause", command with { AccountId = account }));
        }

        using var anonymous = app.GetTestClient();
        using var unauthorized = await anonymous.GetAsync(query);
        Assert.Equal(Unauthorized, unauthorized.StatusCode);
        await Denied(outsider, other.AccountId, path, NotFound);
        await Denied(successor, next.Member.User.Value, path, NotFound);
        await Denied(owner, manager.AccountId, Access(otherSpace.OrganizationId!.Value, member), NotFound);
        await Denied(owner, manager.AccountId, Access(organization, Guid.NewGuid()), NotFound);
        await Denied(owner, manager.AccountId, Access(organization, manager.AccountId), NotFound);
        await Denied(owner, member, path, Conflict);
        owner.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
        await Denied(owner, manager.AccountId, path, Forbidden);
        owner.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(BadRequest, await Send(owner, path + "/pause", new
        {
            command.AccountId, command.operationId, command.version, memberId = member
        }));
        Assert.Equal(BadRequest, await Send(owner, path + "/pause", command with { operationId = Guid.Empty }));
        Assert.Equal(BadRequest, await Send(owner, path + "/pause", command with { version = "" }));
        using var withoutCsrf = app.GetTestClient();
        withoutCsrf.DefaultRequestHeaders.Add("Cookie", owner.DefaultRequestHeaders.GetValues("Cookie"));
        Assert.Equal(BadRequest, await Send(withoutCsrf, path + "/pause", command));
        Assert.Equal(original, await store.ResolveAsync(actor, space.SpaceId));

        // A matching account ID alone is insufficient after the SSO subject changes.
        await using var db = factory.CreateDbContext();
        var login = db.ExternalLogins.Where(l => l.Id == actor.LoginId);
        Assert.Equal(1, await login.ExecuteUpdateAsync(set => set.SetProperty(l => l.ProviderUserId, "replacement")));
        await Denied(owner, manager.AccountId, path, NotFound);
        Assert.Equal(1, await login.ExecuteUpdateAsync(set => set.SetProperty(l => l.ProviderUserId, actor.Identity.Subject)));
        var directory = new EfOrganizationDirectory(factory, TimeProvider.System);
        var admin = (await directory.SignInAsync(new(organization), (await Actor(app, owner)).Identity))!;
        await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(admin, next.Member.User, next.Member.Generation, true));
        await Denied(owner, manager.AccountId, Access(organization, next.Member.User.Value), NotFound);
        var beforeDemotion = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var demote = new SetAdministrator(next.Member, admin.User, admin.Generation, false);
        await directory.ApplyAsync(Guid.NewGuid(), demote);
        await Denied(owner, manager.AccountId, path, NotFound);
        await directory.ApplyAsync(Guid.NewGuid(), demote with { Enabled = true });
        // A decision from a former term of office stays stale even after reappointment.
        Assert.Equal(Conflict, await Send(owner, path + "/pause", command with { version = beforeDemotion }));
        var fresh = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var pause = command with { version = fresh };
        Assert.Equal(NoContent, await Send(owner, path + "/pause", pause));
        await directory.ApplyAsync(Guid.NewGuid(), demote);
        // An old receipt must not authorize a demoted actor to replay the change.
        Assert.Equal(NotFound, await Send(owner, path + "/pause", pause));

        var replacement = await Actor(app, successor);
        var nextAccount = next.Member.User.Value;
        var paused = await ReadAccess(successor, nextAccount, organization, member, true);
        Assert.Equal(1, await db.AuthSessions.Where(s => s.Id == replacement.SessionId)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, DateTimeOffset.UtcNow)));
        using var revoked = await successor.GetAsync($"{path}?accountId={nextAccount}");
        Assert.Equal(Forbidden, revoked.StatusCode);
        Assert.Equal(Forbidden, await Send(successor, path + "/resume",
            new { accountId = nextAccount, operationId = Guid.NewGuid(), version = paused }));
        Assert.Null(await directory.SignInAsync(new(organization), actor.Identity));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == "organization.member_access"));
    });

    [Fact]
    public Task MemberAccessRequiresUnambiguousIdentityAndFreshProfile() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        var original = await Assign(store, owner, manager.AccountId, space, employee, actor);
        var path = Access(organization, member);
        await using var db = factory.CreateDbContext();
        await SetDisplayName(db, member, "Anna Moreno");
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false, expectedName: "Anna Moreno");

        // The accepted invitation still identifies the original login. A new
        // organization-wide decision must not choose between two work identities.
        var login = await db.ExternalLogins.AsNoTracking().SingleAsync(l => l.Id == actor.LoginId);
        var additional = login with
        {
            Id = Guid.NewGuid(), ProviderUserId = "second-subject", EmailAtLink = "second@example.test"
        };
        db.ExternalLogins.Add(additional);
        await db.SaveChangesAsync();
        using var ambiguous = await owner.GetAsync($"{path}?accountId={manager.AccountId}");
        Assert.Equal(NotFound, ambiguous.StatusCode);
        Assert.Equal(NotFound, await Send(owner, path + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version }));
        Assert.Equal(original, await store.ResolveAsync(actor, space.SpaceId));
        db.ExternalLogins.Remove(additional);
        await db.SaveChangesAsync();

        var beforeRename = await ReadAccess(owner, manager.AccountId, organization, member, false, expectedName: "Anna Moreno");
        await SetDisplayName(db, member, "Anna Silva");
        Assert.Equal(Conflict, await Send(owner, path + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = beforeRename }));
        Assert.Equal(original, await store.ResolveAsync(actor, space.SpaceId));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == "organization.member_access"));

        var current = await ReadAccess(owner, manager.AccountId, organization, member, false, expectedName: "Anna Silva");
        Assert.NotEqual(beforeRename, current);
        Assert.Equal(NoContent, await Send(owner, path + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = current }));
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        await ReadAccess(owner, manager.AccountId, organization, member, true, expectedName: "Anna Silva");
    });

    [Theory]
    [InlineData("stale")]
    [InlineData("suspended")]
    public Task MemberAccessRespectsDirectoryState(string unavailable) => WithFreshDatabaseAsync(async connection =>
    {
        var clock = new Clock();
        await using var app = await Host(connection, time: clock);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var directory = new EfOrganizationDirectory(factory, clock);
        await using var db = factory.CreateDbContext();
        var config = await DirectoryConfig(db, organization);
        var source = config.Source;
        var person = new DirectoryPerson("staff-1", actor.Identity, null, [], true);
        Task Snapshot(long revision, DateTimeOffset observed, params DirectoryPerson[] people) =>
            directory.ApplyAsync(Guid.NewGuid(), new ReconcileDirectory(source, revision, observed, [], [],
                [new DirectoryPage(source, revision, 1, 1, [.. people])]));

        // Expire the snapshot at its exact boundary while the web proof is still fresh.
        await Snapshot(1, clock.Now - config.MaximumAge + TimeSpan.FromMinutes(1), person);
        var store = new EfOrganizationSharing(factory, clock);
        await Assign(store, owner, manager.AccountId, space, employee, actor);
        var empty = await ReadAccessView(owner, manager.AccountId, organization, member, false, "current");
        AssertDirectoryPage(empty, clock.Now - config.MaximumAge + TimeSpan.FromMinutes(1),
            clock.Now + TimeSpan.FromMinutes(1), 0, [], []);
        if (unavailable == "stale")
            clock.Now += TimeSpan.FromMinutes(1);
        else
            await directory.ApplyAsync(Guid.NewGuid(), new SuspendDirectoryObject(source, 2, person.ObjectId));

        var path = Access(organization, member);
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false, unavailable);
        Assert.Equal(NoContent, await Send(owner, path + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version }));
        var paused = await ReadAccess(owner, manager.AccountId, organization, member, true, unavailable);
        Assert.Equal(Conflict, await Send(owner, path + "/resume",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = paused }));
        await Snapshot(3, clock.Now, person);
        var restored = await ReadAccessView(owner, manager.AccountId, organization, member, true, "current");
        AssertDirectoryPage(restored, clock.Now, clock.Now + config.MaximumAge, 0, [], []);
        var current = restored.GetProperty("version").GetString();
        Assert.Null(await directory.SignInAsync(new(organization), actor.Identity));
        Assert.Equal(NoContent, await Send(owner, path + "/resume",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = current }));
        Assert.NotNull(await directory.SignInAsync(new(organization), actor.Identity));
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));

        var latest = await ReadAccess(owner, manager.AccountId, organization, member, false, "current");
        await Snapshot(4, clock.Now);
        using var removed = await owner.GetAsync($"{path}?accountId={manager.AccountId}");
        Assert.Equal(NotFound, removed.StatusCode);
        Assert.Equal(NotFound, await Send(owner, path + "/pause",
            new { manager.AccountId, operationId = Guid.NewGuid(), version = latest }));
    });

    [Fact]
    public Task MemberPauseRollsBackWithItsReceiptWhenAuditFails() => WithFreshDatabaseAsync(async connection =>
    {
        await using var app = await Host(connection);
        using var owner = await Login(app, "owner");
        using var employee = await Login(app, "employee");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var organization = space.OrganizationId!.Value;
        var actor = await Actor(app, employee);
        var member = actor.Identity.User.Value;
        var factory = Factory(app);
        var store = new EfOrganizationSharing(factory, TimeProvider.System);
        var original = await Assign(store, owner, manager.AccountId, space, employee, actor);
        var path = Access(organization, member) + "/pause";
        var version = await ReadAccess(owner, manager.AccountId, organization, member, false);
        var command = new { manager.AccountId, operationId = Guid.NewGuid(), version };
        var verifier = new AuditVerifier(factory);
        var before = await verifier.VerifyAsync();
        Assert.True(before.Ok);

        await using var db = factory.CreateDbContext();
        var receipts = db.Database.SqlQuery<Guid>($"""
            SELECT "OperationId" AS "Value" FROM "DirectoryReceipts"
            WHERE "OrganizationId" = {organization} AND "OperationId" = {command.operationId}
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AuditEvents" ADD CONSTRAINT reject_member_access_audit
            CHECK ("Action" <> 'organization.member_access') NOT VALID
            """);
        try
        {
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Send(owner, path, command));
            Assert.Equal("reject_member_access_audit", Assert.IsType<PostgresException>(ex.GetBaseException()).ConstraintName);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT reject_member_access_audit""");
        }
        Assert.Equal(before, await verifier.VerifyAsync());
        Assert.False(await receipts.AnyAsync());
        Assert.Equal(version, await ReadAccess(owner, manager.AccountId, organization, member, false));
        Assert.Equal(original, await store.ResolveAsync(actor, space.SpaceId));

        Assert.Equal(NoContent, await Send(owner, path, command));
        Assert.Null(await store.ResolveAsync(actor, space.SpaceId));
        Assert.Equal(command.operationId, await receipts.SingleAsync());
        var after = await verifier.VerifyAsync();
        Assert.True(after.Ok);
        Assert.Equal(before.CheckedCount + 1, after.CheckedCount);
    });
}
