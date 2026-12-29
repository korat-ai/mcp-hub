using System.Text.Json;
using Korat.Cloud.Security.Audit;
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
    public Task RejectedListingStaysHiddenAndMemberPublisherCanRetireTheExpiredSource() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var manager = await SignInAsync(app, "owner");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(manager);
            var review = await InviteAsync(manager, space, reviewer);
            var audience = await InviteAsync(manager, space, recipient);
            var author = await InviteAsync(manager, space, publisher);
            var server = await AddSourceAsync(app, space.SpaceId);
            var request = await AssignmentAsync(manager, review, audience, author);
            var id = await SubmitAsync(manager, publisher, request);
            var decline = new Operation(reviewer.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "reject", decline));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "reject", decline));
            Assert.Equal(Conflict, await ActAsync(reviewer, id, "approve"));
            Assert.Equal(NotFound, await ActAsync(reviewer, id, "withdraw"));
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Equal("rejected", Assert.Single((await ReadServicesAsync(publisher)).Work).Status);

            server.RemoteUrl = SourceUrl + "-updated";
            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            await repository.UpsertMcpServerAsync(server);
            Assert.Empty((await ReadServicesAsync(reviewer)).Work);
            await WithdrawStaleAsync(publisher, id);
            var next = await SubmitAsync(manager, publisher, await AssignmentAsync(manager, review, audience, author));
            Assert.NotEqual(id, next);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
        });

    [Fact]
    public Task AccountLinkAndSpaceOwnerChangesRequireFreshReviewEvenAfterRestoration() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            using var other = await SignInAsync(app, "other");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await AddSourceAsync(app, space.SpaceId);
            await using var db = Database(app);

            async Task<Guid> PublishAsync()
            {
                var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
                Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
                Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
                return id;
            }
            async Task CycleStatusAsync(Guid account)
            {
                var user = db.Users.Where(u => u.Id == new UserId(account));
                Assert.Equal(1, await user.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended)));
                Assert.Equal(1, await user.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Active)));
            }

            var first = await PublishAsync();
            await CycleStatusAsync(other.Id);
            Assert.Equal(first, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            await CycleStatusAsync(reviewer.Id);
            await AssertListingDeniedAsync(recipient.Client, first);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            Assert.Empty((await ReadServicesAsync(reviewer)).Work);
            Assert.Equal(NotFound, await ActAsync(reviewer, first, "withdraw"));
            await WithdrawStaleAsync(owner, first);

            var second = await PublishAsync();
            var login = db.ExternalLogins.Where(l => l.UserId == new UserId(recipient.Id));
            var original = await login.Select(l => l.ProviderUserId).SingleAsync();
            await login.ExecuteUpdateAsync(x => x.SetProperty(l => l.ProviderUserId, "replacement-subject"));
            await login.ExecuteUpdateAsync(x => x.SetProperty(l => l.ProviderUserId, original));
            await AssertListingDeniedAsync(recipient.Client, second);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await WithdrawStaleAsync(owner, second);

            var third = await PublishAsync();
            var target = db.Spaces.Where(s => s.Id == space.SpaceId);
            // Existing test accounts already each own one default Space.
            var alternate = Guid.NewGuid().ToString("N");
            await target.ExecuteUpdateAsync(x => x.SetProperty(s => s.OwnerUserId, alternate));
            await target.ExecuteUpdateAsync(x => x.SetProperty(s => s.OwnerUserId, owner.Id.ToString("N")));
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await WithdrawStaleAsync(owner, third);

            var fourth = await PublishAsync();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "SpaceMembers" SET "Role" = 'Member' WHERE "SpaceId" = {space.SpaceId};
                UPDATE "SpaceMembers" SET "Role" = 'Owner' WHERE "SpaceId" = {space.SpaceId}
                """);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await WithdrawStaleAsync(owner, fourth);
        });

    [Fact]
    public Task DirectoryExpiryDuringAuditPreventsReviewersWithdrawalButManagerCanStillRetire() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var observer = new ExpireAfterWrite(clock);
            await using var app = await StartAsync(connection, clock, observer);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var factory = app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var directory = new EfOrganizationDirectory(factory, clock);
            await using var db = Database(app);
            var state = await db.Database.SqlQuery<string>($"""
                SELECT "StateJson" AS "Value" FROM "Organizations" WHERE "Id" = {space.OrganizationId!.Value}
                """).SingleAsync();
            using var parsed = JsonDocument.Parse(state);
            var config = parsed.RootElement.GetProperty("Configuration").Deserialize<DirectoryConfiguration>()!;
            var reviewerIdentity = new LinkedIdentity(new(reviewer.Id), config.Issuer, "reviewer");
            var recipientIdentity = new LinkedIdentity(new(recipient.Id), config.Issuer, "recipient");
            var page = new DirectoryPage(config.Source, 1, 1, 1,
                [new("r", reviewerIdentity, null, [], true), new("a", recipientIdentity, null, [], true)]);
            var observed = clock.GetUtcNow() - config.MaximumAge + TimeSpan.FromSeconds(5);
            await directory.ApplyAsync(Guid.NewGuid(), new ReconcileDirectory(config.Source, 1, observed, [], [], [page]));
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await AddSourceAsync(app, space.SpaceId);
            var assign = await AssignmentAsync(owner, review, audience);
            var id = await SubmitAsync(owner, owner, assign);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            Assert.Equal(id, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            var verifier = new AuditVerifier(factory);
            var before = await verifier.VerifyAsync();
            Assert.True(before.Ok);

            var operation = new Operation(reviewer.Id, Guid.NewGuid());
            observer.Armed = true;
            Assert.Equal(NotFound, await ActAsync(reviewer, id, "withdraw", operation));
            Assert.False(observer.Armed);
            Assert.Null((await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync()).WithdrawnAt);
            Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.OperationId == operation.OperationId));
            Assert.Equal(before, await verifier.VerifyAsync());
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await WithdrawStaleAsync(owner, id);
        });

    private sealed class ReviewClock : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        private DateTimeOffset updated = DateTimeOffset.UtcNow;

        // The default is the frozen business clock used by the existing fixtures.
        internal bool AdvanceWithSystem { get; set; }

        public DateTimeOffset Now
        {
            get
            {
                lock (gate)
                    return AdvanceWithSystem ? now + (DateTimeOffset.UtcNow - updated) : now;
            }
            set
            {
                lock (gate)
                {
                    now = value;
                    updated = DateTimeOffset.UtcNow;
                }
            }
        }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Advance only after the state, receipt and audit rows have been staged and
    // written, before the caller's transaction commits. SSO remains fresh.
    private sealed class ExpireAfterWrite(ReviewClock clock) : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<OrganizationPublicationChange>()
                    .Any(e => e.Entity.Action == "withdraw"))
            {
                Armed = false;
                clock.Now = clock.Now.AddSeconds(6);
            }
            return new(result);
        }
    }
}
