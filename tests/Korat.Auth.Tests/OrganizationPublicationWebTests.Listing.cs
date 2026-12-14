using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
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
    private static string ListingPath(Guid id) => $"{Services}/{id}/listing";

    private static async Task AssertListingDeniedAsync(HttpClient client, Guid id, HttpStatusCode status = NotFound)
    {
        using var response = await client.GetAsync(ListingPath(id));
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    // Verify the wire contract independently of the server projection. Revision
    // and time identify the persisted decision, not the current source or read.
    private static async Task<Guid> AssertListingAsync(KoratDbContext db, Account recipient, Guid id,
        SharingSpace space, string mode = "anonymousHttp", string organization = "Support")
    {
        var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.True(row.Approved);
        Assert.Equal(recipient.Id, row.RecipientId);
        Assert.Equal(space.BindingId, row.BindingId);
        using var response = await recipient.Client.GetAsync(ListingPath(id));
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        string[] fields = ["accountId", "id", "name", "spaceName", "organizationName", "mode", "revision", "approvedAt"];
        Assert.Equal(fields.Order(), json.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(recipient.Id, json.GetProperty("accountId").GetGuid());
        Assert.Equal(id, json.GetProperty("id").GetGuid());
        Assert.Equal(SourceName, json.GetProperty("name").GetString());
        Assert.Equal(organization, json.GetProperty("organizationName").GetString());
        Assert.Equal(space.Name, json.GetProperty("spaceName").GetString());
        Assert.Equal(mode, json.GetProperty("mode").GetString());
        var revision = json.GetProperty("revision").GetGuid();
        Assert.NotEqual(Guid.Empty, revision);
        Assert.Equal(row.CandidateId, revision);
        var approved = json.GetProperty("approvedAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, approved.Offset);
        Assert.Equal(row.DecidedAt, approved);
        return revision;
    }

    [Fact]
    public Task ListingNeverFollowsASameNamedServiceWhenOneTeamWithdraws() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection, catalog: new CatalogReader());
            using var first = await SignInAsync(app, "first");
            using var second = await SignInAsync(app, "second");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");

            async Task<(SharingSpace Space, Guid Id)> PublishAsync(Account owner, string organization)
            {
                var space = await EnableAsync(owner, organization);
                var review = await InviteAsync(owner, space, reviewer);
                var recipient = await InviteAsync(owner, space, employee);
                await AddSourceAsync(app, space.SpaceId);
                var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, recipient));
                Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
                return (space, id);
            }

            var a = await PublishAsync(first, "Equipo de soporte");
            var b = await PublishAsync(second, "Биллинг");
            var catalog = (await ReadCatalogAsync(employee)).Shared.Services;
            Assert.Equal(new[] { a.Id, b.Id }.Order(), catalog.Select(item => item.Id).Order());
            Assert.All(catalog, item => Assert.Equal(SourceName, item.Name));
            await using var db = Database(app);
            var revisionA = await AssertListingAsync(db, employee, a.Id, a.Space, organization: "Equipo de soporte");
            var revisionB = await AssertListingAsync(db, employee, b.Id, b.Space, organization: "Биллинг");
            Assert.NotEqual(revisionA, revisionB);

            // Check the internal target as well. Identical visible names do not
            // establish whose assignment or which Space a later decision uses.
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Headers.Cookie = employee.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
            var actor = await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default);
            Assert.NotNull(actor);
            var publications = services.GetRequiredService<OrganizationPublications>();
            async Task CheckTargetAsync(SharingSpace space, Guid id, Guid revision)
            {
                var assignment = await services.GetRequiredService<EfOrganizationSharing>()
                    .ResolveAsync(actor, space.SpaceId);
                Assert.NotNull(assignment);
                var selected = await publications.ResolveRecipientAsync(actor, id, default);
                Assert.NotNull(selected);
                var row = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == id);
                Assert.Equal(assignment, selected.Assignment);
                Assert.Equal(row.RecipientAssignmentId, selected.Assignment.AssignmentId);
                Assert.Equal(actor.LoginId, selected.LoginId);
                Assert.Equal(space.OrganizationId, selected.Review.Service.Organization.Value);
                Assert.Equal(space.SpaceId, selected.Review.Service.Space.Value);
                Assert.Equal(row.ServerId, selected.Review.Service.Server.Value);
                Assert.Equal(row.DefinitionDigest, selected.Review.ApprovedDigest);
                Assert.Equal(revision, selected.Review.Revision);
            }

            await CheckTargetAsync(a.Space, a.Id, revisionA);
            await CheckTargetAsync(b.Space, b.Id, revisionB);
            Assert.Equal(NoContent, await ActAsync(first, a.Id, "withdraw"));
            Assert.Null(await publications.ResolveRecipientAsync(actor, a.Id, default));
            await CheckTargetAsync(b.Space, b.Id, revisionB);
            await AssertListingDeniedAsync(employee.Client, a.Id);
            Assert.Equal(b.Id, Assert.Single((await ReadCatalogAsync(employee)).Shared.Services).Id);
            Assert.Equal(revisionB, await AssertListingAsync(db, employee, b.Id, b.Space, organization: "Биллинг"));
        });

    [Fact]
    public Task ListingChecksCurrentRecipientAndProofWithoutCreatingClientOrGrant() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartAsync(connection, clock);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var colleague = await SignInAsync(app, "colleague");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var recipient = await InviteAsync(owner, space, employee);
            await InviteAsync(owner, space, colleague);
            await AddSourceAsync(app, space.SpaceId);
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, recipient));
            await AssertListingDeniedAsync(employee.Client, id);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));

            using var anonymous = app.GetTestClient();
            await AssertListingDeniedAsync(anonymous, id, Unauthorized);
            foreach (var other in new[] { owner, reviewer, colleague })
                await AssertListingDeniedAsync(other.Client, id);
            await AssertListingDeniedAsync(employee.Client, Guid.NewGuid());

            employee.Client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
            await AssertListingDeniedAsync(employee.Client, id, Forbidden);
            employee.Client.DefaultRequestHeaders.Authorization = null;
            await using var db = Database(app);
            clock.Now = clock.Now.AddMinutes(1);
            await AssertListingAsync(db, employee, id, space);

            clock.Now += OrganizationSsoProof.Lifetime;
            await AssertListingDeniedAsync(employee.Client, id, Forbidden);
            Assert.False(await db.AgentClients.AnyAsync());
            Assert.False(await db.Grants.AnyAsync());
        });
}
