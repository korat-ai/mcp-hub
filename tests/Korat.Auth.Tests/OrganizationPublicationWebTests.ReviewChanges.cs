using System.Net.Http.Json;
using System.Text.Json;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Read the optional comparison from the actual HTTP response, independently
    // of the production DTO. Missing/null differs from an available empty array.
    private static async Task<string[]?> ReadReviewChangesAsync(Account account, Guid id, bool canDecide)
    {
        using var response = await account.Client.GetAsync(Services);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(SourceUrl, json.GetRawText());
        var work = Assert.Single(json.GetProperty("work").EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
        Assert.Equal(canDecide, work.GetProperty("canDecide").GetBoolean());
        if (!work.TryGetProperty("reviewChanges", out var changes) || changes.ValueKind == JsonValueKind.Null)
            return null;
        return changes.EnumerateArray().Select(change => change.GetString()!).ToArray();
    }

    [Fact]
    public Task ReinvitedRecipientAndNewReviewKeepTheirOwnPublicationDetails() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var returning = await SignInAsync(app, "returning");
            using var colleague = await SignInAsync(app, "colleague");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var oldMembership = await InviteAsync(owner, space, returning);
            var otherMembership = await InviteAsync(owner, space, colleague);
            await AddSourceAsync(app, space.SpaceId);

            // Two publications of the same source. One recipient rejoins,
            // the other has a new review after an earlier approval.
            var stale = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, oldMembership));
            Assert.Equal(NoContent, await ActAsync(reviewer, stale, "approve"));
            var previous = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, otherMembership));
            Assert.Equal(NoContent, await ActAsync(reviewer, previous, "approve"));
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{oldMembership}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            Assert.NotEqual(oldMembership, await InviteAsync(owner, space, returning));
            Assert.Equal(NoContent, await ActAsync(owner, previous, "withdraw"));
            var current = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, otherMembership));

            var managed = (await ReadServicesAsync(owner)).Work;
            Assert.Equal(2, managed.Length);
            var old = Assert.Single(managed, row => row.Id == stale);
            Assert.Equal(("stale", returning.Id, SourceName), (old.Status, old.RecipientId, old.RetainedSourceName));
            Assert.True(old.CanWithdraw);
            Assert.False(old.CanDecide);
            Assert.Null(Assert.Single(managed, row => row.Id == current).RetainedSourceName);
            Assert.Null(await ReadReviewChangesAsync(owner, current, false));

            var reviewed = (await ReadServicesAsync(reviewer)).Work;
            Assert.Equal(2, reviewed.Length);
            Assert.All(reviewed, row => Assert.Null(row.RetainedSourceName));
            Assert.Null(await ReadReviewChangesAsync(reviewer, stale, false));
            Assert.Empty((await ReadReviewChangesAsync(reviewer, current, true))!);
            AssertNoServices(await ReadServicesAsync(returning));
            AssertNoServices(await ReadServicesAsync(colleague));

            await WithdrawStaleAsync(owner, stale);
            Assert.Equal(NoContent, await ActAsync(reviewer, current, "approve"));
            Assert.Equal(current, Assert.Single((await ReadServicesAsync(colleague)).Catalog).Id);
            AssertNoServices(await ReadServicesAsync(returning));
        });

    [Fact]
    public Task ReviewChangesDistinguishChangedAndRestoredDefinitions() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            var server = await AddSourceAsync(app, space.SpaceId);
            var firstAssignment = await AssignmentAsync(owner, review, audience);
            var first = await SubmitAsync(owner, owner, firstAssignment);
            Assert.Null(await ReadReviewChangesAsync(reviewer, first, true));
            Assert.Equal(NoContent, await ActAsync(reviewer, first, "approve"));

            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            server.RemoteUrl = SourceUrl + "-edited";
            await repository.UpsertMcpServerAsync(server);
            server.RemoteUrl = SourceUrl;
            await repository.UpsertMcpServerAsync(server);
            await WithdrawStaleAsync(owner, first);
            var restored = await AssignmentAsync(owner, review, audience);
            Assert.NotEqual(firstAssignment.SourceRevision, restored.SourceRevision);
            var second = await SubmitAsync(owner, owner, restored);
            Assert.Equal(new[] { "source" }, await ReadReviewChangesAsync(reviewer, second, true));
            Assert.Null(await ReadReviewChangesAsync(owner, second, false));
            AssertNoServices(await ReadServicesAsync(recipient));
            Assert.Equal(NotFound, await ActAsync(recipient, second, "approve"));
            Assert.Equal(Conflict, await ActAsync(reviewer, first, "approve"));
            var approval = new Operation(reviewer.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await ActAsync(reviewer, second, "approve", approval));
            Assert.Equal(NoContent, await ActAsync(reviewer, second, "approve", approval));
            Assert.Equal(Conflict, await ActAsync(reviewer, second, "reject", approval));
            Assert.Null(await ReadReviewChangesAsync(reviewer, second, false));
            Assert.Equal(second, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            await using var db = Database(app);
            await AssertChangeAsync(db, reviewer.Id, approval.OperationId, second, "approve");

            Assert.Equal(NoContent, await ActAsync(owner, second, "withdraw"));
            server.RemoteUrl = SourceUrl + "-new-definition";
            await repository.UpsertMcpServerAsync(server);
            var third = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(new[] { "source", "definition" }, await ReadReviewChangesAsync(reviewer, third, true));
            AssertNoServices(await ReadServicesAsync(recipient));

            // A comparison on the preceding GET cannot authorize a stale POST.
            server.RemoteUrl = SourceUrl + "-changed-again";
            await repository.UpsertMcpServerAsync(server);
            Assert.Equal(Conflict, await ActAsync(reviewer, third, "approve"));
            Assert.Empty((await ReadServicesAsync(reviewer)).Work);
            Assert.Null(await ReadReviewChangesAsync(owner, third, false));
            AssertNoServices(await ReadServicesAsync(recipient));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ReviewChangesRequireLatestDecisionAndStayPrivate() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var otherOwner = await SignInAsync(app, "other-owner");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var author = await InviteAsync(owner, space, publisher);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            var server = await AddSourceAsync(app, space.SpaceId);
            var firstAssignment = await AssignmentAsync(owner, review, audience, author, server.Id.Value);
            var history = await SubmitAsync(owner, publisher, firstAssignment);
            Assert.Equal(NoContent, await ActAsync(reviewer, history, "reject"));
            Assert.Equal(NoContent, await ActAsync(owner, history, "withdraw"));
            var next = await SubmitAsync(owner, publisher, firstAssignment with { OperationId = Guid.NewGuid() });
            Assert.Empty((await ReadReviewChangesAsync(reviewer, next, true))!);
            Assert.Null(await ReadReviewChangesAsync(owner, next, false));
            Assert.Null(await ReadReviewChangesAsync(publisher, next, false));
            AssertNoServices(await ReadServicesAsync(recipient));

            // Change only the source within this binding. The same three
            // people and their current assignments must not share a history
            // across services, nor can the other withdrawal hide this one.
            var sibling = await AddSourceAsync(app, space.SpaceId, name: "Other release handbook");
            Assert.NotEqual(server.Id, sibling.Id);
            var parallel = await SubmitAsync(owner, publisher,
                await AssignmentAsync(owner, review, audience, author, sibling.Id.Value));
            Assert.Null(await ReadReviewChangesAsync(reviewer, parallel, true));
            Assert.Empty((await ReadReviewChangesAsync(reviewer, next, true))!);
            Assert.Equal(NoContent, await ActAsync(reviewer, parallel, "reject"));
            Assert.Equal(NoContent, await ActAsync(owner, parallel, "withdraw"));
            Assert.Empty((await ReadReviewChangesAsync(reviewer, next, true))!);

            // A namesake in another Space, with the same participants, has
            // no decision history in its own scope.
            var otherSpace = await EnableAsync(otherOwner);
            var otherAuthor = await InviteAsync(otherOwner, otherSpace, publisher);
            var otherReview = await InviteAsync(otherOwner, otherSpace, reviewer);
            var otherAudience = await InviteAsync(otherOwner, otherSpace, recipient);
            var namesake = await AddSourceAsync(app, otherSpace.SpaceId);
            Assert.Equal(server.DisplayName, namesake.DisplayName);
            var other = await SubmitAsync(otherOwner, publisher,
                await AssignmentAsync(otherOwner, otherReview, otherAudience, otherAuthor, namesake.Id.Value));
            Assert.Null(await ReadReviewChangesAsync(reviewer, other, true));
            Assert.Empty((await ReadReviewChangesAsync(reviewer, next, true))!);

            // The most recent assignment was withdrawn before it had a verdict.
            // Do not silently fall back to the much older rejection.
            Assert.Equal(NoContent, await ActAsync(owner, next, "withdraw"));
            var afterGap = await SubmitAsync(owner, publisher, firstAssignment with { OperationId = Guid.NewGuid() });
            Assert.Null(await ReadReviewChangesAsync(reviewer, afterGap, true));
            AssertNoServices(await ReadServicesAsync(recipient));

            Assert.Equal(NoContent, await ActAsync(reviewer, afterGap, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, afterGap, "withdraw"));
            var afterDecision = await SubmitAsync(owner, publisher, firstAssignment with { OperationId = Guid.NewGuid() });
            Assert.Empty((await ReadReviewChangesAsync(reviewer, afterDecision, true))!);
            await using var db = Database(app);
            // Synthetic inconsistent historical data must not select a decision
            // by arbitrary ID when two withdrawals claim the same latest time.
            var publications = db.Set<OrganizationPublication>();
            var withdrawnAt = await publications.Where(p => p.Id == afterGap).Select(p => p.WithdrawnAt).SingleAsync();
            Assert.NotNull(withdrawnAt);
            Assert.Equal(1, await publications.Where(p => p.Id == history)
                .ExecuteUpdateAsync(update => update.SetProperty(p => p.WithdrawnAt, withdrawnAt)));
            Assert.Null(await ReadReviewChangesAsync(reviewer, afterDecision, true));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ReviewChangesDoNotFollowOtherReviewersOrAudiences() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var alternateReviewer = await SignInAsync(app, "other-reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            using var alternateRecipient = await SignInAsync(app, "other-recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var otherReview = await InviteAsync(owner, space, alternateReviewer);
            var audience = await InviteAsync(owner, space, recipient);
            var otherAudience = await InviteAsync(owner, space, alternateRecipient);
            await AddSourceAsync(app, space.SpaceId);
            var history = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(NoContent, await ActAsync(reviewer, history, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, history, "withdraw"));

            var changedReviewer = await SubmitAsync(owner, owner, await AssignmentAsync(owner, otherReview, audience));
            Assert.Null(await ReadReviewChangesAsync(alternateReviewer, changedReviewer, true));
            AssertNoServices(await ReadServicesAsync(reviewer));
            Assert.Equal(NotFound, await ActAsync(reviewer, changedReviewer, "approve"));
            Assert.Equal(NoContent, await ActAsync(alternateReviewer, changedReviewer, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, changedReviewer, "withdraw"));

            // The older matching reviewer must not take precedence over the
            // latest decision, which belongs to another reviewer.
            var originalReviewer = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Null(await ReadReviewChangesAsync(reviewer, originalReviewer, true));
            var changedAudience = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, otherAudience));
            Assert.Null(await ReadReviewChangesAsync(reviewer, changedAudience, true));
            AssertNoServices(await ReadServicesAsync(recipient));
            AssertNoServices(await ReadServicesAsync(alternateRecipient));
            await using var db = Database(app);
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ReviewChangesOmitInvalidatedAndReplacedAssignments() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await AddSourceAsync(app, space.SpaceId);
            var first = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Equal(NoContent, await ActAsync(reviewer, first, "approve"));
            await using var db = Database(app);
            var account = db.Users.Where(u => u.Id == new UserId(recipient.Id));
            Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended)));
            Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Active)));
            Assert.NotNull((await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == first)).InvalidatedAt);
            await WithdrawStaleAsync(owner, first);
            var second = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            Assert.Null(await ReadReviewChangesAsync(reviewer, second, true));
            Assert.Equal(NoContent, await ActAsync(reviewer, second, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, second, "withdraw"));

            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{audience}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            var replacement = await InviteAsync(owner, space, recipient);
            Assert.NotEqual(audience, replacement);
            var third = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, replacement));
            Assert.Null(await ReadReviewChangesAsync(reviewer, third, true));
            AssertNoServices(await ReadServicesAsync(recipient));
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task ReviewChangesDistinguishExecutionModeAndLocalProfile() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await using var db = Database(app);
            var now = DateTimeOffset.UtcNow;
            var node = NodeId.New();
            db.Nodes.Add(new NodeRecord
            {
                Id = node.Value, Kind = NodeKind.Publisher, SpaceId = space.SpaceId,
                DisplayName = "Synthetic publisher", CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
            var server = new McpServer
            {
                Id = McpServerId.New(), SpaceId = new(space.SpaceId), PublisherNodeId = node,
                DisplayName = SourceName, LaunchCommand = "synthetic-review-marker", CreatedAt = now, UpdatedAt = now
            };
            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            await repository.UpsertMcpServerAsync(server);
            var source = await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id);
            Assert.NotNull(source);
            var profile = new OrganizationPublisherProfile
            {
                BindingId = space.BindingId!.Value, ServerId = server.Id.Value,
                NodeId = node.Value, SourceRevision = source.Revision, ProfileId = Guid.NewGuid()
            };
            db.Add(profile);
            await db.SaveChangesAsync();
            db.Entry(profile).State = EntityState.Detached;
            var initial = await AssignmentAsync(owner, review, audience);
            Assert.NotNull(initial.ProfileRevision);
            var first = await SubmitAsync(owner, owner, initial);
            Assert.Equal(NoContent, await ActAsync(reviewer, first, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, first, "withdraw"));

            var profiles = db.Set<OrganizationPublisherProfile>().Where(p => p.BindingId == profile.BindingId && p.ServerId == profile.ServerId);
            Assert.Equal(1, await profiles.ExecuteUpdateAsync(x => x.SetProperty(p => p.ProfileId, Guid.NewGuid())));
            var changed = await AssignmentAsync(owner, review, audience);
            Assert.Equal(initial.SourceRevision, changed.SourceRevision);
            Assert.NotEqual(initial.ProfileRevision, changed.ProfileRevision);
            var second = await SubmitAsync(owner, owner, changed);
            Assert.Equal(new[] { "localProfile" }, await ReadReviewChangesAsync(reviewer, second, true));
            Assert.Equal(NoContent, await ActAsync(reviewer, second, "approve"));
            Assert.Equal(NoContent, await ActAsync(owner, second, "withdraw"));

            // Same server identity, newly eligible anonymous HTTP definition.
            await repository.UpsertMcpServerAsync(new McpServer
            {
                Id = server.Id, SpaceId = server.SpaceId, PublisherNodeId = new(string.Empty),
                DisplayName = server.DisplayName, Transport = McpServerTransports.HttpCloud,
                RemoteUrl = SourceUrl, AuthMode = McpServerAuthModes.None, CreatedAt = now, UpdatedAt = now
            });
            var http = await AssignmentAsync(owner, review, audience);
            Assert.Null(http.ProfileRevision);
            var third = await SubmitAsync(owner, owner, http);
            Assert.Equal(new[] { "source", "definition", "executionMode" }, await ReadReviewChangesAsync(reviewer, third, true));
            AssertNoServices(await ReadServicesAsync(recipient));
            await NoCredentialsAsync(db);
        });
}
