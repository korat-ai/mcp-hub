using System.Data;
using Korat.Cloud.Web.Spaces;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task LiveDirectoryRequiresCompleteIdentityAndPolicyButReadsLegacyMembers() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, request) = await ReadLiveBindingKeyAsync(db, command);
            var initial = await ResolveLiveBindingForTestAsync(second, key);
            Assert.NotNull(initial);

            // Each edit starts with the original JSON, independently of any earlier denial.
            var state = await db.Database.SqlQuery<string>($"""
                SELECT "StateJson"::text AS "Value" FROM "Organizations" WHERE "Id" = {request.OrganizationId}
                """).SingleAsync();
            var person = await db.Database.SqlQuery<string>($"""
                SELECT "MemberJson"::text AS "Value" FROM "OrganizationMembers"
                WHERE "OrganizationId" = {request.OrganizationId} AND "UserId" = {request.EmployeeId}
                """).SingleAsync();
            async Task Check(string field, string? replacement = null, bool policy = false)
            {
                var path = field.Split('.');
                var changed = policy
                    ? await db.Database.ExecuteSqlAsync($"""
                        UPDATE "Organizations" SET "StateJson" = coalesce(
                            jsonb_set({state}::jsonb, {path}, {replacement}::jsonb, false), {state}::jsonb #- {path})
                        WHERE "Id" = {request.OrganizationId}
                        """)
                    : await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationMembers" SET "MemberJson" = coalesce(
                            jsonb_set({person}::jsonb, {path}, {replacement}::jsonb, false), {person}::jsonb #- {path})
                        WHERE "OrganizationId" = {request.OrganizationId} AND "UserId" = {request.EmployeeId}
                        """);
                Assert.Equal(1, changed);
                Assert.True(await ResolveLiveBindingForTestAsync(second, key) is null, $"Accepted malformed {field}");
            }
            foreach (var field in new[] { "LocallySuspended", "Status", "Administrator", "Generation", "ObjectId",
                         "Identity.User.Value", "Identity.Subject", "Identity.Issuer", "GroupGenerations" })
                await Check(field);
            await Check("GroupGenerations", "null");
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "OrganizationMembers" SET "MemberJson" = {person}::jsonb - 'ActiveSinceRevision' - 'AdministrationEpoch'
                WHERE "OrganizationId" = {request.OrganizationId} AND "UserId" = {request.EmployeeId}
                """);
            Assert.Equal(initial, await ResolveLiveBindingForTestAsync(second, key));

            foreach (var field in new[] { "Configuration.Source.Connector", "Configuration.Source.Organization.Value",
                         "Configuration.Issuer", "Configuration.MaximumAge", "SnapshotRevision", "Suspensions" })
                await Check(field, policy: true);
            await Check("Configuration.Source.Connector", $"\"{Guid.Empty}\"", policy: true);
            await Check("Configuration.MaximumAge", "\"00:00:00\"", policy: true);
            await Check("Suspensions", "null", policy: true);
        });

    [Fact]
    public Task LiveDirectoryLoadsOnlyTheAssignedPeopleInAnExistingTransaction() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var unrelated = await SignInAsync(app, "unrelated");
            var space = await EnableAsync(owner);
            var author = await InviteAsync(owner, space, publisher);
            var review = await InviteAsync(owner, space, reviewer);
            var recipient = await InviteAsync(owner, space, employee);
            await InviteAsync(owner, space, unrelated);
            await AddSourceAsync(app, space.SpaceId);
            var publication = await SubmitAsync(owner, publisher, await AssignmentAsync(owner, review, recipient, author));
            Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
            using var browser = ConsentBrowser(app, employee);
            await SubmitServiceRequestAsync(browser);

            await using var scope = app.Services.CreateAsyncScope();
            var sharing = scope.ServiceProvider.GetRequiredService<EfOrganizationSharing>();
            await using var db = Database(app);
            var saved = db.Set<MemberServiceRequest>().AsNoTracking();
            var outside = await saved.SingleAsync();
            var publications = db.Set<OrganizationPublication>().AsNoTracking();
            var outsidePublication = await publications.SingleAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sharing.BoundPublicationScopeAsync(db, outside, outsidePublication, default));
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var bound = await sharing.BoundPublicationScopeAsync(db, await saved.SingleAsync(),
                await publications.SingleAsync(), default);
            Assert.NotNull(bound);
            Assert.Equal(owner.Id, bound.Owner.AccountId);
            Assert.Equal(new[] { author, review, recipient }.Order(), bound.Members.Keys.Order());
            Assert.Equal(new[] { owner.Id, publisher.Id, reviewer.Id, employee.Id }.Order(),
                bound.Directory.Members.Keys.Select(user => user.Value).Order());
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "OrganizationSpaceInvitations" SET "AcceptedAt" = "AcceptedAt" + interval '1 minute'
                WHERE "Id" = {author}
                """));
            Assert.Null(await sharing.BoundPublicationScopeAsync(db, await saved.SingleAsync(),
                await publications.SingleAsync(), default));
            await tx.RollbackAsync();
        });

    private static async Task<LiveMemberBinding?> ReadDirectoryBindingAsync(IServiceProvider provider,
        MemberActivation activation, MemberServiceRequest request)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>().ResolveLiveBindingAsync(
            new(activation.Id, activation.AuthorizationId, request.EmployeeId, request.ApplicationId,
                request.ClientId, request.SpaceId, request.ServerId), default);
    }

    [Fact]
    public Task LiveDirectoryDoesNotRequireAnOpenBrowserOrUnexpiredInvitationAfterAcceptance() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var activation = (await CommitActivationAsync(first, member, command)).Activation;
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var original = await ReadDirectoryBindingAsync(second, activation, request);
            Assert.NotNull(original);
            Assert.NotNull(await service.ResolveRecipientAsync(member, request.PublicationId, default));
            Assert.Equal(1, await db.AuthSessions.Where(s => s.Id == member.SessionId)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, clock.Now)));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE "OrganizationSpaceInvitations" SET "ExpiresAt" = "AcceptedAt" + interval '1 second'
                WHERE "Id" = {request.AssignmentId}
                """));
            clock.Now += TimeSpan.FromMinutes(6);
            Assert.True(clock.Now > command.Consent.ExpiresAt);
            Assert.True(clock.Now < member.ProofExpiresAt);
            var rejected = await Assert.ThrowsAsync<SharingRejected>(() =>
                service.ResolveRecipientAsync(member, request.PublicationId, default));
            Assert.Equal(SharingFailure.Unauthenticated, rejected.Reason);
            Assert.Equal(original, await ReadDirectoryBindingAsync(second, activation, request));
        });

    [Theory]
    [InlineData("missing-issuer")]
    [InlineData("blank-issuer")]
    [InlineData("wrong-issuer")]
    [InlineData("subject")]
    [InlineData("suspended")]
    [InlineData("closed")]
    [InlineData("future-acceptance")]
    [InlineData("late-acceptance")]
    [InlineData("assigned-before-membership")]
    [InlineData("owner-transfer")]
    [InlineData("two-owners")]
    [InlineData("admin-epoch")]
    [InlineData("reviewer-permission")]
    [InlineData("null-state")]
    [InlineData("missing-identity")]
    public Task LiveDirectoryDeniesChangedOrIncompleteAuthority(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var activation = (await CommitActivationAsync(first, member, command)).Activation;
            var r = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.NotNull(await ReadDirectoryBindingAsync(second, activation, r));
            switch (change)
            {
                case "missing-issuer":
                    await db.Database.ExecuteSqlRawAsync("""DELETE FROM "OrganizationSsoAuthority" """);
                    break;
                case "blank-issuer":
                case "wrong-issuer":
                    var issuer = change == "blank-issuer" ? " " : "https://other.example.test";
                    await db.Database.ExecuteSqlAsync($"""UPDATE "OrganizationSsoAuthority" SET "Issuer" = {issuer}""");
                    break;
                case "subject":
                    await db.ExternalLogins.Where(l => l.Id == member.LoginId)
                        .ExecuteUpdateAsync(x => x.SetProperty(l => l.ProviderUserId, "replacement"));
                    break;
                case "suspended":
                    await db.Users.Where(u => u.Id == member.Identity.User)
                        .ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended));
                    break;
                case "closed":
                    await new EfOrganizationSharing(first.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock)
                        .ApplyAsync(owner, new RevokeInvitation(Guid.NewGuid(), r.AssignmentId));
                    break;
                case "future-acceptance":
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSpaceInvitations" SET "AcceptedAt" = {clock.Now.AddMinutes(1)}
                        WHERE "Id" = {r.AssignmentId}
                        """);
                    break;
                case "late-acceptance":
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationSpaceInvitations" SET "ExpiresAt" = "AcceptedAt" WHERE "Id" = {r.ReviewerAssignmentId}
                        """);
                    break;
                case "assigned-before-membership":
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationPublications" SET "AssignedAt" = "AssignedAt" - interval '1 day'
                        WHERE "Id" = {r.PublicationId}
                        """));
                    break;
                case "owner-transfer":
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "Spaces" SET "IsDefault" = false, "OwnerUserId" = {r.EmployeeId.ToString("N")}
                        WHERE "Id" = {r.SpaceId};
                        UPDATE "SpaceMembers" SET "UserId" = {r.EmployeeId.ToString("N")} WHERE "SpaceId" = {r.SpaceId}
                        """);
                    break;
                case "two-owners":
                    db.SpaceMembers.Add(new() { SpaceId = r.SpaceId, UserId = r.EmployeeId.ToString("N"), JoinedAt = clock.Now });
                    await db.SaveChangesAsync();
                    break;
                case "admin-epoch":
                    var directory = new EfOrganizationDirectory(first.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock);
                    var admin = new OrganizationSession(new(r.OrganizationId), owner.Identity.User, r.OwnerGeneration);
                    var delegateAdmin = new OrganizationSession(admin.Organization, new(r.ReviewerId), r.ReviewerGeneration);
                    await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(admin, delegateAdmin.User, delegateAdmin.Generation, true));
                    await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(delegateAdmin, admin.User, admin.Generation, false));
                    await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(delegateAdmin, admin.User, admin.Generation, true));
                    var current = await directory.ResolveAsync(admin);
                    Assert.NotNull(current);
                    Assert.True(current.Administrator);
                    Assert.NotEqual(r.AdministrationEpoch, current.AdministrationEpoch);
                    Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
                    Assert.Equal(0, r.AdministrationEpoch);
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationMembers" SET "MemberJson" = "MemberJson" - 'AdministrationEpoch'
                        WHERE "OrganizationId" = {r.OrganizationId} AND "UserId" = {r.OwnerId}
                        AND ("MemberJson" ->> 'AdministrationEpoch')::bigint > 0
                        """));
                    break;
                case "reviewer-permission":
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationPublications" SET "ReviewerPermissionId" = {Guid.NewGuid()} WHERE "Id" = {r.PublicationId}
                        """);
                    break;
                case "null-state":
                    await db.Database.ExecuteSqlAsync($"""UPDATE "Organizations" SET "StateJson" = 'null' WHERE "Id" = {r.OrganizationId}""");
                    break;
                case "missing-identity":
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "OrganizationMembers" SET "MemberJson" = "MemberJson" - 'Identity'
                        WHERE "OrganizationId" = {r.OrganizationId} AND "UserId" = {r.EmployeeId}
                        """);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
            Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
            if (change == "missing-issuer")
                Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "OrganizationSsoAuthority" """).SingleAsync());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LiveDirectoryExpiryRemovalOrSuspensionAndRejoinNeverRestoreAnOldGeneration(bool suspended) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var activation = (await CommitActivationAsync(first, member, command)).Activation;
            var factory = first.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var directory = new EfOrganizationDirectory(factory, clock);
            var sharing = new EfOrganizationSharing(factory, clock);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var r = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var publication = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync();
            var scope = await sharing.BoundPublicationScopeAsync(db, r, publication, default);
            Assert.NotNull(scope);
            var source = scope.Directory.Configuration.Source;
            var reviewer = new DirectoryPerson("r", scope.Directory.Members[new(r.ReviewerId)].Identity, null, [], true);
            var employee = new DirectoryPerson("e", member.Identity, null, [], true);
            await tx.CommitAsync();

            Task Import(long revision, bool present) => directory.ApplyAsync(Guid.NewGuid(),
                new ReconcileDirectory(source, revision, clock.Now, [], [],
                    [new(source, revision, 1, 1, present ? [reviewer, employee] : [reviewer])]));
            var deadline = clock.Now + DirectoryFixtureLifetime;
            clock.Now = deadline.AddSeconds(-1);
            Assert.NotNull(await ReadDirectoryBindingAsync(second, activation, r));
            clock.Now = deadline.AddSeconds(1);
            Assert.True(clock.Now < r.ExpiresAt && clock.Now < member.ProofExpiresAt);
            Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
            await Import(2, true);
            Assert.NotNull(await ReadDirectoryBindingAsync(second, activation, r));
            if (suspended)
            {
                Task<string> EmployeeJson() => db.Database.SqlQuery<string>($"""
                    SELECT "MemberJson"::text AS "Value" FROM "OrganizationMembers"
                    WHERE "OrganizationId" = {r.OrganizationId} AND "UserId" = {r.EmployeeId}
                    """).SingleAsync();
                Task<int> ReplaceEmployee(string json) => db.Database.ExecuteSqlAsync($"""
                    UPDATE "OrganizationMembers" SET "MemberJson" = {json}::jsonb
                    WHERE "OrganizationId" = {r.OrganizationId} AND "UserId" = {r.EmployeeId}
                    """);
                var active = await EmployeeJson();
                await directory.ApplyAsync(Guid.NewGuid(), new SuspendDirectoryObject(source, 3, employee.ObjectId));
                var inactive = await EmployeeJson();
                Assert.NotEqual(active, inactive);
                Assert.Equal(1, await ReplaceEmployee(active));
                Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
                Assert.Equal(1, await ReplaceEmployee(inactive));
            }
            else await Import(3, false);
            Assert.Null(await directory.SignInAsync(source.Organization, member.Identity));
            Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
            await Import(4, true);
            var rejoined = await directory.SignInAsync(source.Organization, member.Identity);
            Assert.NotNull(rejoined);
            Assert.NotEqual(r.MemberGeneration, rejoined.Generation);
            Assert.Null(await ReadDirectoryBindingAsync(second, activation, r));
        }, directoryExpiry: true);
}
