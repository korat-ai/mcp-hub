using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string Sharing = "/api/organization-sharing";
    private const string Services = Sharing + "/services";
    private const string CsrfHeader = "X-XSRF-TOKEN";
    private const string SourceUrl = "https://fixture.invalid/private-source-marker";
    private const string SourceName = "Synthetic release handbook";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(Sharing)]
    [InlineData(Services)]
    public Task OwnerOverviewChecksProofWhenTheReadCommits(string path) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var observer = new AdvanceLiveBindingClockOnCommit(clock);
            await using var app = await StartAsync(connection, clock, observer);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            await InviteAsync(owner, space, employee);
            clock.Now += OrganizationSsoProof.Lifetime - TimeSpan.FromSeconds(3);
            using var before = await owner.Client.GetAsync(path);
            Assert.Equal(OK, before.StatusCode);
            observer.Armed = true;
            using var expired = await owner.Client.GetAsync(path);
            Assert.False(observer.Armed);
            Assert.Equal(Forbidden, expired.StatusCode);
            Assert.Empty(await expired.Content.ReadAsByteArrayAsync());
        });

    [Fact]
    public Task OnlyDesignatedAccountsSeeOrActOnThePublicationAndApprovalGrantsNothing() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            using var outsider = await SignInAsync(app, "outsider");
            var space = await EnableAsync(owner);
            var reviewerAssignment = await InviteAsync(owner, space, reviewer);
            var recipientAssignment = await InviteAsync(owner, space, recipient);
            await InviteAsync(owner, space, outsider, accept: false);
            var server = await AddSourceAsync(app, space.SpaceId);
            await AddSourceAsync(app, space.SpaceId, McpServerAuthModes.Bearer, "Synthetic credential-backed service");
            var privateServer = await AddSourceAsync(app, outsider.PrivateSpaceId);
            await using var db = Database(app);
            var privateSource = await PublicationSourceReader.ReadAsync(db, privateServer.SpaceId, privateServer.Id);
            Assert.NotNull(privateSource);

            var managed = Assert.Single((await ReadServicesAsync(owner)).Managed);
            Assert.Equal(space.BindingId, managed.BindingId);
            Assert.Equal(space.Name, managed.SpaceName);
            Assert.Equal(new Member(reviewerAssignment, reviewer.Id), managed.Members.Single(m => m.AccountId == reviewer.Id));
            Assert.Equal(new Member(recipientAssignment, recipient.Id), managed.Members.Single(m => m.AccountId == recipient.Id));
            Assert.DoesNotContain(managed.Members, member => member.AccountId == outsider.Id);
            var source = Assert.Single(managed.Sources);
            Assert.Equal(server.Id.Value, source.ServerId);
            Assert.Equal(SourceName, source.Name);
            Assert.Equal("anonymousHttp", source.Mode);
            Assert.NotEqual(Guid.Empty, source.SourceRevision);
            var assign = new Assign(owner.Id, Guid.NewGuid(), managed.BindingId, source.ServerId, source.SourceRevision,
                null, reviewerAssignment, recipientAssignment);
            await AssertEndpointGuardsAsync(app, owner, assign);
            Assert.Equal(BadRequest, await PostAsync(owner.Client, Services + "/assign",
                assign with { RecipientAssignmentId = reviewerAssignment }));
            Assert.Equal(NotFound, await PostAsync(owner.Client, Services + "/assign",
                assign with { ServerId = privateServer.Id.Value, SourceRevision = privateSource.Revision }));
            Assert.Equal(NotFound, await PostAsync(outsider.Client, Services + "/assign", assign with { AccountId = outsider.Id }));
            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assign));
            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assign));
            // With a fresh operation ID this is a valid publication for a different recipient.
            Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign",
                assign with { ReviewerAssignmentId = recipientAssignment, RecipientAssignmentId = reviewerAssignment }));
            Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign", assign with { OperationId = Guid.NewGuid() }));

            var draft = Assert.Single((await ReadServicesAsync(owner)).Work);
            Assert.Equal("assigned", draft.Status);
            Assert.Equal(owner.Id, draft.PublisherId);
            Assert.Equal(reviewer.Id, draft.ReviewerId);
            Assert.Equal(recipient.Id, draft.RecipientId);
            Assert.True(draft.CanSubmit);
            Assert.False(draft.CanDecide);
            foreach (var other in new[] { reviewer, recipient, outsider })
                AssertNoServices(await ReadServicesAsync(other));
            Assert.Equal(NotFound, await ActAsync(recipient, draft.Id, "submit"));
            Assert.Equal(NotFound, await ActAsync(outsider, draft.Id, "approve"));

            var submit = new Operation(owner.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await ActAsync(owner, draft.Id, "submit", submit));
            Assert.Equal(NoContent, await ActAsync(owner, draft.Id, "submit", submit));
            var pending = Assert.Single((await ReadServicesAsync(reviewer)).Work);
            Assert.Equal(draft.Id, pending.Id);
            Assert.Equal("pending", pending.Status);
            Assert.True(pending.CanDecide);
            Assert.False(pending.CanSubmit);
            Assert.Empty((await ReadServicesAsync(owner)).Catalog);
            Assert.Empty((await ReadServicesAsync(reviewer)).Catalog);
            AssertNoServices(await ReadServicesAsync(recipient));
            Assert.Equal(NotFound, await ActAsync(recipient, draft.Id, "approve"));
            Assert.Equal(NotFound, await ActAsync(owner, draft.Id, "approve"));

            var approve = new Operation(reviewer.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await ActAsync(reviewer, draft.Id, "approve", approve));
            Assert.Equal(NoContent, await ActAsync(reviewer, draft.Id, "approve", approve));
            var recipientView = await ReadServicesAsync(recipient);
            Assert.Empty(recipientView.Managed);
            Assert.Empty(recipientView.Work);
            Assert.Equal(new CatalogEntry(draft.Id, space.Name, source.Name, source.Mode), Assert.Single(recipientView.Catalog));
            Assert.Empty((await ReadServicesAsync(owner)).Catalog);
            Assert.Empty((await ReadServicesAsync(reviewer)).Catalog);
            AssertNoServices(await ReadServicesAsync(outsider));
            Assert.Equal(0, await db.Grants.CountAsync());
            Assert.Equal(0, await db.AgentClients.CountAsync());
            await AssertChangeAsync(db, assign.AccountId, assign.OperationId, draft.Id, "assign");
            await AssertChangeAsync(db, submit.AccountId, submit.OperationId, draft.Id, "submit");
            await AssertChangeAsync(db, approve.AccountId, approve.OperationId, draft.Id, "approve");
            await AssertAuditAsync(db, assign.OperationId, submit.OperationId, approve.OperationId);
        });

    [Fact]
    public Task ConcurrentReviewHasOneWinnerAndWithdrawalRemovesTheCatalogEntry() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            using var publisher = await SignInAsync(app, "publisher");
            var space = await EnableAsync(owner);
            var reviewerAssignment = await InviteAsync(owner, space, reviewer);
            var recipientAssignment = await InviteAsync(owner, space, recipient);
            var publisherAssignment = await InviteAsync(owner, space, publisher);
            await AddSourceAsync(app, space.SpaceId);
            var assign = await AssignmentAsync(owner, reviewerAssignment, recipientAssignment, publisherAssignment);
            var publication = await SubmitAsync(owner, publisher, assign);
            Assert.False(Assert.Single((await ReadServicesAsync(owner)).Work).CanSubmit);

            var approve = new Operation(reviewer.Id, Guid.NewGuid());
            var reject = new Operation(reviewer.Id, Guid.NewGuid());
            var results = await Task.WhenAll(ActAsync(reviewer, publication, "approve", approve),
                ActAsync(reviewer, publication, "reject", reject));
            Assert.Single(results, status => status == NoContent);
            Assert.Single(results, status => status == Conflict);
            var approved = results[0] == NoContent;
            var work = Assert.Single((await ReadServicesAsync(reviewer)).Work);
            Assert.Equal(approved ? "approved" : "rejected", work.Status);
            Assert.Equal(approved ? 1 : 0, (await ReadServicesAsync(recipient)).Catalog.Length);
            await using var db = Database(app);
            await AssertChangeAsync(db, reviewer.Id, (approved ? approve : reject).OperationId, publication,
                approved ? "approve" : "reject");
            Assert.False(await db.Set<OrganizationPublicationChange>().AnyAsync(c => c.ActorId == reviewer.Id &&
                c.OperationId == (approved ? reject : approve).OperationId));

            if (!approved)
            {
                Assert.Equal(NoContent, await ActAsync(owner, publication, "withdraw"));
                publication = await SubmitAsync(owner, publisher, assign with { OperationId = Guid.NewGuid() });
                Assert.Equal(NoContent, await ActAsync(reviewer, publication, "approve"));
            }

            Assert.Equal(publication, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            var otherServer = await AddSourceAsync(app, space.SpaceId, name: "Synthetic onboarding handbook");
            var otherAssignment = await AssignmentAsync(owner, reviewerAssignment, recipientAssignment,
                publisherAssignment, otherServer.Id.Value);
            var otherPublication = await SubmitAsync(owner, publisher, otherAssignment);
            Assert.Equal(NoContent, await ActAsync(reviewer, otherPublication, "approve"));
            Assert.Equal(2, (await ReadServicesAsync(recipient)).Catalog.Length);
            Assert.Equal(NotFound, await ActAsync(recipient, publication, "withdraw"));
            var withdraw = new Operation(publisher.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await ActAsync(publisher, publication, "withdraw", withdraw));
            Assert.Equal(NoContent, await ActAsync(publisher, publication, "withdraw", withdraw));
            Assert.Equal(otherPublication, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            await AssertChangeAsync(db, publisher.Id, withdraw.OperationId, publication, "withdraw");
        });

    [Fact]
    public Task RestoringOldSourceAndReinvitingTheSameRecipientCannotRestorePriorApproval() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var recipient = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var reviewerAssignment = await InviteAsync(owner, space, reviewer);
            var recipientAssignment = await InviteAsync(owner, space, recipient);
            var server = await AddSourceAsync(app, space.SpaceId);
            var assign = await AssignmentAsync(owner, reviewerAssignment, recipientAssignment);
            var original = await SubmitAsync(owner, owner, assign);
            Assert.Equal(NoContent, await ActAsync(reviewer, original, "approve"));
            Assert.Equal(original, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            await using var db = Database(app);
            var originalRevision = await AssertListingAsync(db, recipient, original, space);

            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            server.RemoteUrl = SourceUrl + "-edited";
            await repository.UpsertMcpServerAsync(server);
            var edited = await AssignmentAsync(owner, reviewerAssignment, recipientAssignment);
            Assert.NotEqual(assign.SourceRevision, edited.SourceRevision);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);

            server.RemoteUrl = SourceUrl;
            await repository.UpsertMcpServerAsync(server);
            var restored = await AssignmentAsync(owner, reviewerAssignment, recipientAssignment);
            Assert.NotEqual(assign.SourceRevision, restored.SourceRevision);
            Assert.NotEqual(edited.SourceRevision, restored.SourceRevision);
            await AssertListingDeniedAsync(recipient.Client, original);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            // The reviewer who approved the old definition can retire it.
            var staleReview = Assert.Single((await ReadServicesAsync(reviewer)).Work);
            Assert.True(staleReview.CanWithdraw);
            Assert.False(staleReview.CanDecide);
            Assert.Null(staleReview.RetainedSourceName);
            Assert.Null(Assert.Single((await ReadServicesAsync(owner)).Work).RetainedSourceName);
            Assert.DoesNotContain(SourceName, await reviewer.Client.GetStringAsync(Services));
            await WithdrawStaleAsync(reviewer, original);

            var pending = await SubmitAsync(owner, owner, restored);
            server.RemoteUrl = SourceUrl + "-new-review";
            await repository.UpsertMcpServerAsync(server);
            Assert.Equal(Conflict, await ActAsync(reviewer, pending, "approve"));
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            await WithdrawStaleAsync(owner, pending);
            var fresh = await SubmitAsync(owner, owner, await AssignmentAsync(owner, reviewerAssignment, recipientAssignment));
            Assert.Equal(NoContent, await ActAsync(reviewer, fresh, "approve"));
            Assert.Equal(fresh, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);

            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{recipientAssignment}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            var replacement = await InviteAsync(owner, space, recipient);
            Assert.NotEqual(recipientAssignment, replacement);
            await AssertListingDeniedAsync(recipient.Client, fresh);
            Assert.Empty((await ReadServicesAsync(recipient)).Catalog);
            var stale = Assert.Single((await ReadServicesAsync(owner)).Work);
            Assert.Equal((fresh, "stale", SourceName), (stale.Id, stale.Status, stale.RetainedSourceName));
            Assert.Null(stale.RecipientName);
            Assert.False(stale.CanSubmit || stale.CanDecide);
            var reviewerView = Assert.Single((await ReadServicesAsync(reviewer)).Work);
            Assert.True(reviewerView.CanWithdraw);
            Assert.Null(reviewerView.RetainedSourceName);
            await WithdrawStaleAsync(owner, fresh);
            var next = await SubmitAsync(owner, owner, await AssignmentAsync(owner, reviewerAssignment, replacement));
            Assert.Equal(NoContent, await ActAsync(reviewer, next, "approve"));
            Assert.Equal(next, Assert.Single((await ReadServicesAsync(recipient)).Catalog).Id);
            Assert.NotEqual(originalRevision, await AssertListingAsync(db, recipient, next, space));
            await AssertListingDeniedAsync(recipient.Client, original);
            await AssertListingDeniedAsync(recipient.Client, fresh);
        });

    private static async Task<WebApplication> StartAsync(string connection, TimeProvider? clock = null,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? observer = null,
        ICatalogSpaceReader? catalog = null, bool sharingEnabled = true,
        Action<WebApplicationBuilder>? configureConsent = null, Func<HttpContext, Task>? onStarting = null,
        string? initialMigration = null, Orleans.IClusterClient? publicationCluster = null)
    {
        var builder = OrganizationSsoHost.CreateBuilder();
        if (clock != null) builder.Services.AddSingleton(clock);
        builder.Services.AddDbContextFactory<KoratDbContext>(options =>
        {
            options.UseNpgsql(connection);
            if (observer != null) options.AddInterceptors(observer);
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IAuditLog, AuditLogger>();
        builder.Services.AddScoped<EfOrganizationSharing>();
        builder.Services.AddLocalBindingFixture();
        builder.Services.AddScoped<OrganizationPublications>();
        if (publicationCluster != null)
        {
            builder.Services.AddSingleton(publicationCluster);
            builder.Services.AddPublicationCommands();
        }
        if (catalog is not null)
        {
            builder.Services.AddScoped<SpaceResolver>();
            builder.Services.AddSingleton(catalog);
        }
        builder.Services.AddAntiforgery(options => options.HeaderName = CsrfHeader);
        configureConsent?.Invoke(builder);
        var app = builder.Build();
        if (onStarting != null)
            app.Use((HttpContext context, RequestDelegate next) =>
            {
                context.Response.OnStarting(() => onStarting(context));
                return next(context);
            });
        OrganizationSsoHost.Map(app);
        app.UseAntiforgery();
        app.MapOrganizationSharing();
        if (configureConsent is not null) Korat.Cloud.Web.Oauth.KoratAuthorizeEndpoints.MapKoratAuthorizeEndpoints(app, sharingEnabled);
        if (catalog is not null) app.MapPersonalCatalog(sharingEnabled);
        app.MapGet("/test/csrf", (HttpContext context, IAntiforgery csrf) =>
            Results.Text(csrf.GetAndStoreTokens(context).RequestToken!));
        await using var db = Database(app);
        await db.GetService<IMigrator>().MigrateAsync(initialMigration);
        await app.StartAsync();
        return app;
    }

    private static KoratDbContext Database(WebApplication app) =>
        app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>().CreateDbContext();

    private static async Task<Account> SignInAsync(WebApplication app, string subject, string? returnUrl = null)
    {
        var client = await OrganizationSsoHost.SignInAsync(app, subject, returnUrl);
        using var response = await client.GetAsync("/test/csrf");
        response.EnsureSuccessStatusCode();
        var cookies = client.DefaultRequestHeaders.GetValues("Cookie").Single();
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", cookies + "; " + response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        client.DefaultRequestHeaders.Add(CsrfHeader, await response.Content.ReadAsStringAsync());
        var overview = await client.GetFromJsonAsync<SharingOverview>(Sharing);
        Assert.NotNull(overview);
        return new(client, overview.AccountId, Assert.Single(overview.OwnedSpaces).SpaceId);
    }

    private static async Task<SharingSpace> EnableAsync(Account owner, string organization = "Support")
    {
        Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/spaces/{owner.PrivateSpaceId}/enable",
            new { AccountId = owner.Id, OperationId = Guid.NewGuid(), OrganizationName = organization }));
        return Assert.Single((await owner.Client.GetFromJsonAsync<SharingOverview>(Sharing))!.OwnedSpaces);
    }

    private static async Task<Guid> InviteAsync(Account owner, SharingSpace space, Account member, bool accept = true)
    {
        Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/spaces/{space.SpaceId}/invite",
            new { AccountId = owner.Id, OperationId = Guid.NewGuid(), space.OrganizationId, space.BindingId, RecipientId = member.Id }));
        var invitation = Assert.Single((await member.Client.GetFromJsonAsync<SharingOverview>(Sharing))!.Received,
            i => i.SpaceId == space.SpaceId && i.Status == "pending");
        if (accept)
            Assert.Equal(NoContent, await PostAsync(member.Client, $"{Sharing}/invitations/{invitation.Id}/accept",
                new Operation(member.Id, Guid.NewGuid())));
        return invitation.Id;
    }

    private static async Task<McpServer> AddSourceAsync(WebApplication app, string spaceId,
        string authMode = McpServerAuthModes.None, string name = SourceName)
    {
        var server = new McpServer
        {
            Id = McpServerId.New(), SpaceId = new(spaceId), PublisherNodeId = new(string.Empty),
            DisplayName = name, Transport = McpServerTransports.HttpCloud, RemoteUrl = SourceUrl,
            AuthMode = authMode, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        await repository.UpsertMcpServerAsync(server);
        return server;
    }

    private static async Task<CatalogView> ReadServicesAsync(Account account)
    {
        using var response = await account.Client.GetAsync(Services);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SourceUrl, body);
        var overview = JsonSerializer.Deserialize<CatalogView>(body, WebJson);
        Assert.NotNull(overview);
        Assert.Equal(account.Id, overview.AccountId);
        return overview;
    }

    private static void AssertNoServices(CatalogView view)
    {
        Assert.Empty(view.Managed);
        Assert.Empty(view.Work);
        Assert.Empty(view.Catalog);
    }

    private static async Task<Assign> AssignmentAsync(Account owner, Guid reviewer, Guid recipient, Guid? publisher = null,
        string? serverId = null)
    {
        var managed = Assert.Single((await ReadServicesAsync(owner)).Managed);
        var source = Assert.Single(managed.Sources, source => serverId is null || source.ServerId == serverId);
        return new(owner.Id, Guid.NewGuid(), managed.BindingId, source.ServerId, source.SourceRevision, publisher, reviewer, recipient, source.ProfileRevision);
    }

    private static async Task<Guid> SubmitAsync(Account owner, Account publisher, Assign assign)
    {
        Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assign));
        var draft = Assert.Single((await ReadServicesAsync(publisher)).Work, row => row.Status == "assigned");
        Assert.Equal(publisher.Id, draft.PublisherId);
        Assert.Equal(assign.SourceRevision, draft.SourceRevision);
        Assert.True(draft.CanSubmit);
        Assert.Equal(NoContent, await ActAsync(publisher, draft.Id, "submit"));
        return draft.Id;
    }

    private static Task<HttpStatusCode> ActAsync(Account actor, Guid id, string action, Operation? command = null) =>
        PostAsync(actor.Client, $"{Services}/{id}/{action}", command ?? new Operation(actor.Id, Guid.NewGuid()));

    private static async Task WithdrawStaleAsync(Account manager, Guid id)
    {
        var stale = Assert.Single((await ReadServicesAsync(manager)).Work, row => row.Id == id);
        Assert.Equal("stale", stale.Status);
        Assert.True(stale.CanWithdraw);
        Assert.Equal(NoContent, await ActAsync(manager, id, "withdraw"));
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        return response.StatusCode;
    }

    private static async Task AssertEndpointGuardsAsync(WebApplication app, Account owner, Assign assign)
    {
        using var anonymous = app.GetTestClient();
        using var unauthorized = await anonymous.GetAsync(Services);
        Assert.Equal(Unauthorized, unauthorized.StatusCode);
        var session = owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ")
            .Single(cookie => cookie.StartsWith(CanonicalSigninHandler.SessionCookieName + "=", StringComparison.Ordinal));
        anonymous.DefaultRequestHeaders.Add("Cookie", session);
        using var forbidden = await anonymous.GetAsync(Services);
        Assert.Equal(Forbidden, forbidden.StatusCode);
        Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign", assign with { AccountId = Guid.NewGuid() }));
        var csrf = owner.Client.DefaultRequestHeaders.GetValues(CsrfHeader).Single();
        owner.Client.DefaultRequestHeaders.Remove(CsrfHeader);
        Assert.Equal(BadRequest, await PostAsync(owner.Client, Services + "/assign", assign));
        owner.Client.DefaultRequestHeaders.Add(CsrfHeader, csrf);
    }

    private static async Task AssertChangeAsync(KoratDbContext db, Guid actor, Guid operation, Guid publication, string action)
    {
        var change = await db.Set<OrganizationPublicationChange>().AsNoTracking()
            .SingleAsync(c => c.ActorId == actor && c.OperationId == operation);
        Assert.Equal(publication, change.PublicationId);
        Assert.Equal(action, change.Action);
    }

    private static async Task AssertAuditAsync(KoratDbContext db, params Guid[] operations)
    {
        var audit = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.OrganizationPublication).ToListAsync();
        Assert.Equal(operations.Length, audit.Count);
        foreach (var id in operations)
        {
            var entry = Assert.Single(audit, e => e.DetailsJson?.Contains(id.ToString(), StringComparison.Ordinal) == true);
            Assert.Equal("publication", entry.TargetType);
            var details = entry.DetailsJson!;
            Assert.DoesNotContain(SourceUrl, details);
            Assert.DoesNotContain(SourceName, details);
            Assert.DoesNotContain("serverId", details);
            Assert.DoesNotContain("reviewerAssignmentId", details);
            Assert.DoesNotContain("@example.test", details);
        }
    }

    private sealed record Account(HttpClient Client, Guid Id, string PrivateSpaceId) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private sealed record Operation(Guid AccountId, Guid OperationId);
    private sealed record Assign(Guid AccountId, Guid OperationId, Guid BindingId, string ServerId, Guid SourceRevision,
        Guid? PublisherAssignmentId, Guid ReviewerAssignmentId, Guid RecipientAssignmentId, Guid? ProfileRevision = null);
    private sealed record CatalogView(Guid AccountId, Managed[] Managed, Work[] Work, CatalogEntry[] Catalog);
    private sealed record Managed(Guid BindingId, string SpaceName, Member[] Members, Source[] Sources);
    private sealed record Member(Guid AssignmentId, Guid AccountId);
    private sealed record Source(string ServerId, Guid SourceRevision, string Name, string Mode, Guid? ProfileRevision);
    private sealed record Work(Guid Id, Guid SourceRevision, Guid PublisherId, Guid ReviewerId, Guid RecipientId,
        string Status, bool CanSubmit, bool CanDecide, bool CanWithdraw, string? RetainedSourceName, string? RecipientName);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CatalogEntry(Guid Id, string SpaceName, string Name, string Mode);
}
