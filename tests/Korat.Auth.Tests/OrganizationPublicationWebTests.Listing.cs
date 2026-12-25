using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Auth.Options;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        SharingSpace space, string mode = "anonymousHttp", string organization = "Support", string? requestEndpoint = null,
        string sourceName = SourceName)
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
        if (requestEndpoint is not null)
        {
            fields = [..fields, "requestEndpoint"];
            Assert.True(json.TryGetProperty("requestEndpoint", out var endpoint), "Missing configured request endpoint.");
            Assert.Equal(requestEndpoint, endpoint.GetString());
        }
        Assert.Equal(fields.Order(), json.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(recipient.Id, json.GetProperty("accountId").GetGuid());
        Assert.Equal(id, json.GetProperty("id").GetGuid());
        Assert.Equal(sourceName, json.GetProperty("name").GetString());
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
    public Task ListingOffersTheConfiguredSharedAddressOnlyWithMemberRequestsEnabled() =>
        WithFreshDatabaseAsync(async connection =>
        {
            const string guideHeader = "X-Korat-Request-Guide";
            var clock = new ReviewClock();
            await using var app = await StartConsentHostAsync(connection, clock: clock, catalog: new CatalogReader());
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
            app.Configuration[RequestSwitch] = "true";
            employee.Client.DefaultRequestHeaders.Add(guideHeader, "1");
            await AssertListingDeniedAsync(employee.Client, id);
            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));

            await using var db = Database(app);
            var auditCount = await db.AuditEvents.CountAsync();
            employee.Client.DefaultRequestHeaders.Host = "unrelated.example.test";
            employee.Client.DefaultRequestHeaders.Add("X-Forwarded-Host", "forwarded.example.test");
            var options = app.Services.GetRequiredService<IOptions<CliOptions>>().Value;

            // Older clients require the unchanged set of fields, even when both
            // request switches and the configured origin make the guide available.
            employee.Client.DefaultRequestHeaders.Remove(guideHeader);
            await AssertListingAsync(db, employee, id, space);
            foreach (string[] unsupported in new[]
            {
                new[] { "" }, new[] { "0" }, new[] { "2" }, new[] { "01" },
                new[] { "1, 1" }, new[] { "1", "1" }, new[] { "1", "2" }
            })
            {
                Assert.True(employee.Client.DefaultRequestHeaders.TryAddWithoutValidation(guideHeader, unsupported));
                await AssertListingAsync(db, employee, id, space);
                employee.Client.DefaultRequestHeaders.Remove(guideHeader);
            }
            employee.Client.DefaultRequestHeaders.Add(guideHeader, "1");

            // The fixture has no employee issuance pilot. The address still guides a request.
            await AssertListingAsync(db, employee, id, space, requestEndpoint: ConsentOrigin + "/mcp");
            options.PublicOrigin = "https://SelfHosted.example.test:8443/";
            await AssertListingAsync(db, employee, id, space, requestEndpoint: "https://SelfHosted.example.test:8443/mcp");
            options.PublicOrigin = "https://selfhosted.example.test:443";
            await AssertListingAsync(db, employee, id, space, requestEndpoint: "https://selfhosted.example.test:443/mcp");

            Assert.DoesNotContain("requestEndpoint", await employee.Client.GetStringAsync(Services));
            Assert.DoesNotContain("requestEndpoint", await employee.Client.GetStringAsync("/api/catalog"));
            foreach (var other in new[] { owner, reviewer, colleague })
            {
                other.Client.DefaultRequestHeaders.Add(guideHeader, "1");
                await AssertListingDeniedAsync(other.Client, id);
            }
            using var anonymous = app.GetTestClient();
            anonymous.DefaultRequestHeaders.Add(guideHeader, "1");
            await AssertListingDeniedAsync(anonymous, id, Unauthorized);
            employee.Client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
            await AssertListingDeniedAsync(employee.Client, id, Forbidden);
            employee.Client.DefaultRequestHeaders.Authorization = null;

            foreach (var key in new[] { RequestSwitch, MemberConsentWorkflow.EnabledKey })
            {
                foreach (var disabled in new[] { "false", null, "invalid" })
                {
                    app.Configuration[key] = disabled;
                    await AssertListingAsync(db, employee, id, space);
                }
                app.Configuration[key] = "true";
            }
            foreach (var invalid in new[]
            {
                null, "", " ", "not-a-url", "http://hub.example.test", "//hub.example.test",
                "https://hub.example.test/path", "https://hub.example.test/path/..", "https://hub.example.test/.",
                "https://hub.example.test/%2e", "https://hub.example.test/%2e%2e/", "https:///",
                "https://hub.example.test:65536",
                "https://hub.example.test//", "https://hub.example.test?", "https://hub.example.test#",
                "https://hub.example.test/?query=1", "https://hub.example.test/#fragment",
                "https://synthetic@hub.example.test", "https://@hub.example.test",
                " https://hub.example.test", "https://hub.example.test ", "https://hub.example.test\\"
            })
            {
                options.PublicOrigin = invalid;
                await AssertListingAsync(db, employee, id, space);
            }

            options.PublicOrigin = ConsentOrigin;
            await AssertListingAsync(db, employee, id, space, requestEndpoint: ConsentOrigin + "/mcp");
            Assert.False(await db.AgentClients.AnyAsync());
            Assert.False(await db.Grants.AnyAsync());
            Assert.False(await db.Set<MemberServiceRequest>().AnyAsync());
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync());
            Assert.Equal(auditCount, await db.AuditEvents.CountAsync());
            Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
            await AssertListingDeniedAsync(employee.Client, id);
            clock.Now += OrganizationSsoProof.Lifetime;
            await AssertListingDeniedAsync(employee.Client, id, Forbidden);
        });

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
