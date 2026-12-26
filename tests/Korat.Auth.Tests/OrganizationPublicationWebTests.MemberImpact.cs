using System.Data.Common;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberImpactFollowsCatalogAcrossClockCorrections() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartAsync(connection, clock);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            await AddSourceAsync(app, space.SpaceId);
            var assign = await AssignmentAsync(owner, review, audience);
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assign));
            var draft = Assert.Single((await ReadServicesAsync(owner)).Work);
            clock.Now -= TimeSpan.FromSeconds(2);
            Assert.Equal(NoContent, await ActAsync(owner, draft.Id, "submit"));
            Assert.True(Assert.Single((await ReadServicesAsync(reviewer)).Work).CanDecide);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 0, 0, 1);
            clock.Now -= TimeSpan.FromSeconds(2);
            Assert.Equal(NoContent, await ActAsync(reviewer, draft.Id, "approve"));
            Assert.Equal(draft.Id, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 1, 1, 0);
        });

    [Fact]
    public Task MemberImpactDiscardsResultsWhenAdministratorProofExpiresAtCommit() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var observer = new AdvanceLiveBindingClockOnCommit(clock);
            await using var app = await StartAsync(connection, clock, observer);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            await SubmitPausePublicationAsync(app, owner, space, owner, null, reviewer, review, audience);
            clock.Now += OrganizationSsoProof.Lifetime - TimeSpan.FromSeconds(3);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 1, 1, 0);
            observer.Armed = true;
            using var expired = await owner.Client.GetAsync($"{MemberPausePath(space, reviewer)}?accountId={owner.Id}");
            Assert.False(observer.Armed);
            Assert.Equal(Forbidden, expired.StatusCode);
            Assert.Empty(await expired.Content.ReadAsByteArrayAsync());
        });

    private static void AssertImpact(JsonElement view, int approved, int recipients, int pending)
    {
        // No recipient, role, source, Space or decision identifiers in the response.
        string[] fields = ["accountId", "directoryState", "memberId", "memberName", "organizationId",
            "organizationName", "paused", "publicationImpact", "version"];
        Assert.Equal(fields, view.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var impact = view.GetProperty("publicationImpact");
        Assert.Equal(new[] { "approvedPublications", "otherRecipients", "pendingReviews" },
            impact.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(approved, impact.GetProperty("approvedPublications").GetInt32());
        Assert.Equal(recipients, impact.GetProperty("otherRecipients").GetInt32());
        Assert.Equal(pending, impact.GetProperty("pendingReviews").GetInt32());
    }

    [Fact]
    public Task MemberImpactCountsDistinctApprovedRecipientsAndPendingReviewsAcrossRoles() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var admin = await SignInAsync(app, "delegated");
            using var anna = await SignInAsync(app, "anna");
            using var peer = await SignInAsync(app, "peer");
            using var first = await SignInAsync(app, "first");
            using var second = await SignInAsync(app, "second");
            var space = await EnableAsync(owner);
            var a = await InviteAsync(owner, space, anna);
            var p = await InviteAsync(owner, space, peer);
            var one = await InviteAsync(owner, space, first);
            var two = await InviteAsync(owner, space, second);
            var invite = await InviteAsync(owner, space, admin);
            await using var db = Database(app);
            var directory = new EfOrganizationDirectory(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                TimeProvider.System);
            var manager = new OrganizationSession(new(space.OrganizationId!.Value), new(owner.Id),
                (await ReadPauseMemberAsync(db, space, owner)).Generation);
            await directory.ApplyAsync(Guid.NewGuid(), new SetAdministrator(manager, new(admin.Id),
                (await ReadPauseMemberAsync(db, space, admin)).Generation, true));
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{invite}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            AssertNoServices(await ReadServicesAsync(admin));
            AssertImpact(await ReadMemberPauseViewAsync(admin, space, anna, false), 0, 0, 0);

            await SubmitPausePublicationAsync(app, owner, space, anna, a, peer, p, one);
            await SubmitPausePublicationAsync(app, owner, space, owner, null, anna, a, one);
            await SubmitPausePublicationAsync(app, owner, space, peer, p, anna, a, two, approve: false);
            await SubmitPausePublicationAsync(app, owner, space, anna, a, peer, p, two, approve: false);
            await SubmitPausePublicationAsync(app, owner, space, owner, null, peer, p, a);
            AssertImpact(await ReadMemberPauseViewAsync(admin, space, anna, false), 2, 1, 2);
            await SubmitPausePublicationAsync(app, owner, space, anna, a, peer, p, two);
            AssertImpact(await ReadMemberPauseViewAsync(admin, space, anna, false), 3, 2, 2);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, first, false), 0, 0, 0);
            AssertNoServices(await ReadServicesAsync(admin));
            using var denied = await first.Client.GetAsync($"{MemberPausePath(space, anna)}?accountId={first.Id}");
            Assert.Equal(NotFound, denied.StatusCode);
            Assert.Empty(await denied.Content.ReadAsByteArrayAsync());
        });

    [Fact]
    public Task MemberImpactExcludesReplacedWithdrawnInvalidatedAndUnsubmittedPublications() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            var server = await AddSourceAsync(app, space.SpaceId);
            var metadata = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            Task<Guid> Publish(bool approve) => SubmitPausePublicationAsync(app, owner, space,
                owner, null, reviewer, review, audience, approve, server.Id.Value);
            async Task Check(int approved, int pending) =>
                AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), approved, approved, pending);

            var initial = await Publish(true);
            await Check(1, 0);
            server.RemoteUrl = SourceUrl + "-edited";
            await metadata.UpsertMcpServerAsync(server);
            server.RemoteUrl = SourceUrl;
            await metadata.UpsertMcpServerAsync(server);
            await Check(0, 0);
            await WithdrawStaleAsync(owner, initial);

            var rejected = await Publish(false);
            await Check(0, 1);
            Assert.Equal(NoContent, await ActAsync(reviewer, rejected, "reject"));
            await Check(0, 0);
            Assert.Equal(NoContent, await ActAsync(owner, rejected, "withdraw"));
            var withdrawn = await Publish(true);
            await Check(1, 0);
            Assert.Equal(NoContent, await ActAsync(owner, withdrawn, "withdraw"));
            await Check(0, 0);

            var invalidated = await Publish(true);
            await using var db = Database(app);
            var account = db.Users.Where(u => u.Id == new UserId(employee.Id));
            Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended)));
            Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Active)));
            Assert.NotNull((await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == invalidated)).InvalidatedAt);
            await Check(0, 0);
            await WithdrawStaleAsync(owner, invalidated);
            var pending = await Publish(false);
            await Check(0, 1);
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{audience}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            var replacement = await InviteAsync(owner, space, employee);
            Assert.NotEqual(audience, replacement);
            await Check(0, 0);
            await WithdrawStaleAsync(owner, pending);
            var draft = await AssignmentAsync(owner, review, replacement);
            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", draft));
            await Check(0, 0);
        });

    // Gate only the estimate read. An ordinary approval on a different HTTP request
    // must be able to commit without waiting for the administrator's preview.
    private sealed class ObserveImpact : DbCommandInterceptor
    {
        public Func<Task>? OnPublications;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"OrganizationPublications\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref OnPublications, null) is { } callback)
                await callback();
            return result;
        }
    }

    [Fact]
    public Task MemberImpactDuringApprovalUsesOneSnapshotAndRefreshesBeforePause() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var observer = new ObserveImpact();
            await using var app = await StartAsync(connection, observer: observer);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            var pending = await SubmitPausePublicationAsync(app, owner, space, owner, null,
                reviewer, review, audience, approve: false);
            observer.OnPublications = async () =>
                Assert.Equal(NoContent, await ActAsync(reviewer, pending, "approve"));
            var before = await ReadMemberPauseViewAsync(owner, space, reviewer, false);
            Assert.Null(observer.OnPublications);
            AssertImpact(before, 0, 0, 1);
            var after = await ReadMemberPauseViewAsync(owner, space, reviewer, false);
            AssertImpact(after, 1, 1, 0);
            Assert.Equal(before.GetProperty("version").GetString(), after.GetProperty("version").GetString());
            Assert.Equal(NoContent, await ActAsync(owner, pending, "withdraw"));
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 0, 0, 0);
        });

    [Fact]
    public Task MemberImpactUnavailableStillAllowsImmediatePause() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var observer = new ObserveImpact();
            await using var app = await StartAsync(connection, observer: observer);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, employee);
            var id = await SubmitPausePublicationAsync(app, owner, space, owner, null, reviewer, review, audience);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 1, 1, 0);
            static Task Unavailable() => throw new TimeoutException("unavailable estimate");
            observer.OnPublications = Unavailable;
            var view = await ReadMemberPauseViewAsync(owner, space, reviewer, false);
            Assert.Null(observer.OnPublications);
            Assert.False(view.TryGetProperty("publicationImpact", out _));

            // Approvals can outlive the server. At the read limit we still
            // verify every source. One more candidate must omit the whole
            // estimate, even if the first page happened to include a live one.
            await using var db = Database(app);
            Assert.Equal(511, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "OrganizationPublications"
                SELECT (jsonb_populate_record(p, jsonb_build_object(
                    'Id', gen_random_uuid(), 'ServerId', 'removed-' || n, 'CandidateId', gen_random_uuid()))).*
                FROM "OrganizationPublications" p CROSS JOIN generate_series(1,511) n
                WHERE p."Id" = {id}
                """));
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 1, 1, 0);
            await SubmitPausePublicationAsync(app, owner, space, owner, null, reviewer, review, audience);
            view = await ReadMemberPauseViewAsync(owner, space, reviewer, false);
            Assert.False(view.TryGetProperty("publicationImpact", out _));
            observer.OnPublications = Unavailable;
            Assert.Equal(NoContent, await PostAsync(owner.Client, MemberPausePath(space, reviewer) + "/pause",
                new { AccountId = owner.Id, OperationId = Guid.NewGuid(), Version = view.GetProperty("version").GetString() }));
            Assert.NotNull(observer.OnPublications);
            observer.OnPublications = null;
            await AssertListingDeniedAsync(employee.Client, id);
        });

    [Fact]
    public Task MemberImpactExpiresWithDirectoryEvenForLocalReviewer() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartAsync(connection, clock);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var directory = new EfOrganizationDirectory(
                app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock);
            await using var db = Database(app);
            var state = await db.Database.SqlQuery<string>($"""
                SELECT "StateJson" AS "Value" FROM "Organizations" WHERE "Id" = {space.OrganizationId!.Value}
                """).SingleAsync();
            using var parsed = JsonDocument.Parse(state);
            var config = parsed.RootElement.GetProperty("Configuration").Deserialize<DirectoryConfiguration>()!;
            var identity = new LinkedIdentity(new(employee.Id), config.Issuer, "employee");
            var page = new DirectoryPage(config.Source, 1, 1, 1, [new("a", identity, null, [], true)]);
            var observed = clock.Now - config.MaximumAge + TimeSpan.FromSeconds(5);
            await directory.ApplyAsync(Guid.NewGuid(), new ReconcileDirectory(config.Source, 1, observed, [], [], [page]));
            var audience = await InviteAsync(owner, space, employee);
            await SubmitPausePublicationAsync(app, owner, space, owner, null, reviewer, review, audience);
            AssertImpact(await ReadMemberPauseViewAsync(owner, space, reviewer, false), 1, 1, 0);
            clock.Now += TimeSpan.FromSeconds(5);
            var stale = await ReadMemberPauseViewAsync(owner, space, reviewer, false);
            Assert.False(stale.TryGetProperty("publicationImpact", out _));
        });
}
