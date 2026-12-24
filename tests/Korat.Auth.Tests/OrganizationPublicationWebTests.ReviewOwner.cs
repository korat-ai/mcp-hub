using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task PendingReviewShowsVerifiedSpaceOwnerOnlyToItsReviewer() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection, catalog: new CatalogReader());
            using var owner = await SignInAsync(app, "owner");
            using var otherOwner = await SignInAsync(app, "other-owner");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            using var anonymous = app.GetTestClient();
            const string sameName = "Alex Morgan";
            await using var db = Database(app);
            Assert.Equal(3, await db.Users.Where(u => u.Id == new UserId(owner.Id) ||
                    u.Id == new UserId(otherOwner.Id) || u.Id == new UserId(publisher.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.DisplayName, sameName)));

            var space = await EnableAsync(owner);
            var otherSpace = await EnableAsync(otherOwner);
            var author = await InviteAsync(owner, space, publisher);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            var otherReview = await InviteAsync(otherOwner, otherSpace, reviewer);
            var otherAudience = await InviteAsync(otherOwner, otherSpace, recipient);
            var source = await AddSourceAsync(app, space.SpaceId);
            await AddSourceAsync(app, otherSpace.SpaceId);

            var assigned = await AssignmentAsync(owner, review, audience, author);
            var otherAssigned = await AssignmentAsync(otherOwner, otherReview, otherAudience);
            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assigned));
            var draft = Assert.Single((await ReadReviewOwnerOverviewAsync(publisher)).GetProperty("work").EnumerateArray());
            Assert.Equal("assigned", draft.GetProperty("status").GetString());
            Assert.False(draft.TryGetProperty("spaceOwner", out _));
            var delegated = draft.GetProperty("id").GetGuid();
            Assert.Equal(NoContent, await ActAsync(publisher, delegated, "submit"));
            var direct = await SubmitAsync(otherOwner, otherOwner, otherAssigned);

            var reviewerOverview = await ReadReviewOwnerOverviewAsync(reviewer);
            var delegatedReview = FindReviewOwnerWork(reviewerOverview, delegated);
            Assert.Equal((assigned.BindingId, assigned.SourceRevision, publisher.Id, reviewer.Id, recipient.Id),
                (delegatedReview.GetProperty("bindingId").GetGuid(), delegatedReview.GetProperty("sourceRevision").GetGuid(),
                    delegatedReview.GetProperty("publisherId").GetGuid(), delegatedReview.GetProperty("reviewerId").GetGuid(),
                    delegatedReview.GetProperty("recipientId").GetGuid()));
            Assert.Equal(sameName, delegatedReview.GetProperty("publisherName").GetString());
            AssertPendingSpaceOwner(delegatedReview, owner.Id, sameName);
            Assert.NotEqual(assigned.BindingId, otherAssigned.BindingId);
            var directReview = FindReviewOwnerWork(reviewerOverview, direct);
            Assert.Equal(otherAssigned.BindingId, directReview.GetProperty("bindingId").GetGuid());
            Assert.Equal(otherOwner.Id, directReview.GetProperty("publisherId").GetGuid());
            AssertPendingSpaceOwner(directReview, otherOwner.Id, sameName);

            foreach (var account in new[] { owner, otherOwner, publisher, recipient })
                Assert.DoesNotContain("\"spaceOwner\"", (await ReadReviewOwnerOverviewAsync(account)).GetRawText());
            Assert.DoesNotContain("\"spaceOwner\"", await reviewer.Client.GetStringAsync(Sharing));
            Assert.Empty((await ReadCatalogAsync(reviewer)).Shared.Services);
            using var unauthorized = await anonymous.GetAsync(Services);
            Assert.Equal(Unauthorized, unauthorized.StatusCode);
            Assert.Empty(await unauthorized.Content.ReadAsByteArrayAsync());

            Assert.Equal(1, await db.Users.Where(u => u.Id == new UserId(otherOwner.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.DisplayName, (string?)null)));
            AssertPendingSpaceOwner(FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(reviewer), direct), otherOwner.Id, null);

            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            source.RemoteUrl = SourceUrl + "-updated";
            await repository.UpsertMcpServerAsync(source);
            var stale = FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(owner), delegated);
            Assert.Equal("stale", stale.GetProperty("status").GetString());
            Assert.False(stale.TryGetProperty("spaceOwner", out _));
            Assert.Equal(Conflict, await ActAsync(reviewer, delegated, "approve"));
            var stillCurrent = Assert.Single((await ReadReviewOwnerOverviewAsync(reviewer)).GetProperty("work").EnumerateArray());
            Assert.Equal(direct, stillCurrent.GetProperty("id").GetGuid());
            AssertPendingSpaceOwner(stillCurrent, otherOwner.Id, null);

            Assert.Equal(NoContent, await PostAsync(otherOwner.Client, $"{Sharing}/invitations/{otherReview}/revoke",
                new Operation(otherOwner.Id, Guid.NewGuid())));
            Assert.Empty((await ReadReviewOwnerOverviewAsync(reviewer)).GetProperty("work").EnumerateArray());
            Assert.False(FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(otherOwner), direct)
                .TryGetProperty("spaceOwner", out _));
        });

    [Theory]
    [InlineData("approve", "approved")]
    [InlineData("reject", "rejected")]
    public Task CompletedReviewOmitsSpaceOwnerAndRetainsItsReceiptWhenTheReplyIsInterrupted(string action, string status) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var interrupt = false;
            await using var app = await StartAsync(connection, catalog: new CatalogReader(), onStarting: context =>
            {
                if (interrupt && context.Request.Method == HttpMethods.Post && context.Request.Path.Value!.EndsWith('/' + action, StringComparison.Ordinal))
                {
                    Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
                    interrupt = false;
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                }
                return Task.CompletedTask;
            });
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var audience = await InviteAsync(owner, space, recipient);
            await AddSourceAsync(app, space.SpaceId);
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, audience));
            var pending = FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(reviewer), id);
            Assert.Equal(owner.Id, pending.GetProperty("spaceOwner").GetProperty("accountId").GetGuid());

            var decision = new Operation(reviewer.Id, Guid.NewGuid());
            interrupt = true;
            Assert.Equal(ServiceUnavailable, await ActAsync(reviewer, id, action, decision));
            Assert.False(interrupt);
            var completed = FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(reviewer), id);
            Assert.Equal(status, completed.GetProperty("status").GetString());
            Assert.False(completed.GetProperty("canDecide").GetBoolean());
            Assert.False(completed.TryGetProperty("spaceOwner", out _));
            Assert.Equal(NoContent, await ActAsync(reviewer, id, action, decision));
            Assert.False(FindReviewOwnerWork(await ReadReviewOwnerOverviewAsync(reviewer), id).TryGetProperty("spaceOwner", out _));

            var catalog = await ReadCatalogAsync(recipient);
            Assert.Equal(action == "approve" ? new[] { id } : [], catalog.Shared.Services.Select(service => service.Id));
            await using var db = Database(app);
            // Count both possible verdicts for this publication. Looking up the
            // original operation alone would miss a second decision after retry.
            var verdict = await db.Set<OrganizationPublicationChange>().AsNoTracking().SingleAsync(c =>
                c.PublicationId == id && (c.Action == "approve" || c.Action == "reject"));
            Assert.Equal((reviewer.Id, decision.OperationId, action), (verdict.ActorId, verdict.OperationId, verdict.Action));
            var target = id.ToString("N");
            var events = await db.AuditEvents.AsNoTracking()
                .Where(e => e.Action == AuditActions.OrganizationPublication && e.TargetId == target)
                .Select(e => e.DetailsJson).ToListAsync();
            var audit = Assert.Single(events.Select(json => JsonSerializer.Deserialize<JsonElement>(json!)),
                details => details.GetProperty("action").GetString() is "approve" or "reject");
            Assert.Equal(action, audit.GetProperty("action").GetString());
            Assert.Equal(decision.OperationId, audit.GetProperty("operationId").GetGuid());
            Assert.Equal(verdict.Version, audit.GetProperty("version").GetInt64());
            Assert.False(await db.Grants.AnyAsync());
            Assert.False(await db.AgentClients.AnyAsync());
        });

    private static async Task<JsonElement> ReadReviewOwnerOverviewAsync(Account account)
    {
        using var response = await account.Client.GetAsync(Services);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var overview = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(account.Id, overview.GetProperty("accountId").GetGuid());
        return overview;
    }

    private static JsonElement FindReviewOwnerWork(JsonElement overview, Guid id) =>
        Assert.Single(overview.GetProperty("work").EnumerateArray(), row => row.GetProperty("id").GetGuid() == id);

    private static void AssertPendingSpaceOwner(JsonElement work, Guid expectedId, string? expectedName)
    {
        Assert.Equal("pending", work.GetProperty("status").GetString());
        Assert.True(work.GetProperty("canDecide").GetBoolean());
        var owner = work.GetProperty("spaceOwner");
        Assert.Equal(new[] { "accountId", "displayName" }, owner.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(expectedId, owner.GetProperty("accountId").GetGuid());
        Assert.Equal(expectedName, owner.GetProperty("displayName").GetString());
    }
}
