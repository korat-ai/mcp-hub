using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("publisher")]
    [InlineData("reviewer")]
    [InlineData("recipient")]
    [InlineData("reviewerAndRecipient")]
    public Task MemberPauseBreaksOnlyDependentPublicationApprovalsEvenAfterResume(string role) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var reader = new CatalogReader();
            await using var app = await StartAsync(connection, catalog: reader);
            using var admin = await SignInAsync(app, "admin");
            using var otherAdmin = await SignInAsync(app, "other-admin");
            using var anna = await SignInAsync(app, "anna");
            using var publisher = await SignInAsync(app, "publisher");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var colleague = await SignInAsync(app, "colleague");
            var space = await EnableAsync(admin);
            var otherSpace = await EnableAsync(otherAdmin, "Other organization");
            var primaryPublisher = role == "publisher" ? anna : publisher;
            var primaryReviewer = role is "reviewer" or "reviewerAndRecipient" ? anna : reviewer;
            var primaryRecipient = role == "recipient" ? anna : colleague;

            async Task<Dictionary<Guid, Guid>> InviteParticipantsAsync(Account owner, SharingSpace target)
            {
                var assignments = new Dictionary<Guid, Guid>();
                foreach (var person in new[] { anna, publisher, reviewer, colleague })
                    assignments.Add(person.Id, await InviteAsync(owner, target, person));
                return assignments;
            }

            var local = await InviteParticipantsAsync(admin, space);
            var external = await InviteParticipantsAsync(otherAdmin, otherSpace);

            Task<Guid> ApproveAsync(Account owner, SharingSpace target, Dictionary<Guid, Guid> assignments,
                Account author, Account judge, Account audience) =>
                SubmitPausePublicationAsync(app, owner, target, author, assignments[author.Id],
                    judge, assignments[judge.Id], assignments[audience.Id]);

            var dependent = await ApproveAsync(admin, space, local, primaryPublisher, primaryReviewer, primaryRecipient);
            var independent = await ApproveAsync(admin, space, local, publisher, reviewer, colleague);
            // Use the same three accounts in both organizations, so a global
            // suspension would also break a real independent publication.
            var outside = await ApproveAsync(otherAdmin, otherSpace, external,
                primaryPublisher, primaryReviewer, primaryRecipient);
            var lost = new List<(Guid Id, Account Recipient)> { (dependent, primaryRecipient) };
            if (role == "reviewerAndRecipient")
            {
                var receivedByAnna = await ApproveAsync(admin, space, local, publisher, reviewer, anna);
                lost.Add((receivedByAnna, anna));
            }

            var annaPersonal = await AddSourceAsync(app, anna.PrivateSpaceId);
            var colleaguePersonal = await AddSourceAsync(app, colleague.PrivateSpaceId);
            reader.Snapshot = new([annaPersonal, colleaguePersonal], []);
            await using var db = Database(app);
            var rows = await db.Set<OrganizationPublication>().AsNoTracking().ToListAsync();
            Assert.Equal(lost.Count + 2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.True(row.Approved);
                Assert.NotNull(row.CandidateId);
                Assert.NotNull(row.DecidedAt);
                Assert.Null(row.WithdrawnAt);
                Assert.Null(row.InvalidatedAt);
            });

            async Task AssertStateAsync(bool eligible)
            {
                foreach (var (id, employee) in lost)
                    await AssertPausePublicationEligibilityAsync(app, db, employee, space, "Support",
                        rows.Single(row => row.Id == id), eligible);
                await AssertPausePublicationEligibilityAsync(app, db, colleague, space, "Support",
                    rows.Single(row => row.Id == independent), true);
                await AssertPausePublicationEligibilityAsync(app, db, primaryRecipient, otherSpace, "Other organization",
                    rows.Single(row => row.Id == outside), true);

                var expected = new List<(Guid Id, Account Recipient)> { (independent, colleague), (outside, primaryRecipient) };
                if (eligible) expected.AddRange(lost);
                foreach (var person in new[] { anna, colleague })
                {
                    var ids = expected.Where(item => item.Recipient.Id == person.Id).Select(item => item.Id).Order().ToArray();
                    Assert.Equal(ids, (await ReadServicesAsync(person)).Catalog.Select(item => item.Id).Order());
                    var catalog = await ReadCatalogAsync(person);
                    Assert.Equal("ready", catalog.Shared.Status);
                    Assert.Equal(ids, catalog.Shared.Services.Select(item => item.Id).Order());
                    var personal = person.Id == anna.Id ? annaPersonal : colleaguePersonal;
                    Assert.Equal(new OwnedServiceDto(personal.Id.Value, SourceName, "http", "setup"),
                        Assert.Single(catalog.Owned.Services));
                    Assert.Equal(person.PrivateSpaceId, reader.Reads.Last().Value);
                }
                // Verify the original decisions persist independently of their current eligibility.
                var retained = await db.Set<OrganizationPublication>().AsNoTracking().OrderBy(row => row.Id).ToListAsync();
                Assert.Equal(rows.OrderBy(row => row.Id).Select(row => JsonSerializer.Serialize(row)),
                    retained.Select(row => JsonSerializer.Serialize(row)));
                await NoCredentialsAsync(db);
            }

            var startingMember = await ReadPauseMemberAsync(db, space, anna);
            var unrelatedMember = await ReadPauseMemberAsync(db, space, colleague);
            var outsideMember = await ReadPauseMemberAsync(db, otherSpace, anna);
            Assert.False(startingMember.Paused);
            foreach (var (id, _) in lost)
            {
                var row = rows.Single(row => row.Id == id);
                var generation = row.PublisherId == anna.Id ? row.PublisherGeneration :
                    row.ReviewerId == anna.Id ? row.ReviewerGeneration : row.RecipientGeneration;
                Assert.Equal(startingMember.Generation, generation);
            }
            await AssertStateAsync(true);

            var initial = await ReadMemberPauseViewAsync(admin, space, anna, false);
            var others = role == "recipient" ? 0 : 1;
            AssertImpact(initial, others, others, 0);
            var pause = Guid.NewGuid();
            Assert.Equal(NoContent, await PostAsync(admin.Client, MemberPausePath(space, anna) + "/pause",
                new { AccountId = admin.Id, OperationId = pause, Version = initial.GetProperty("version").GetString() }));
            var pausedMember = await ReadPauseMemberAsync(db, space, anna);
            Assert.True(pausedMember.Paused);
            Assert.True(pausedMember.Generation > startingMember.Generation);
            Assert.Equal(unrelatedMember, await ReadPauseMemberAsync(db, space, colleague));
            Assert.Equal(outsideMember, await ReadPauseMemberAsync(db, otherSpace, anna));
            await AssertStateAsync(false);

            var paused = await ReadMemberPauseViewAsync(admin, space, anna, true);
            Assert.False(paused.TryGetProperty("publicationImpact", out _));
            Assert.NotEqual(initial.GetProperty("version").GetString(), paused.GetProperty("version").GetString());
            var resume = Guid.NewGuid();
            Assert.Equal(NoContent, await PostAsync(admin.Client, MemberPausePath(space, anna) + "/resume",
                new { AccountId = admin.Id, OperationId = resume, Version = paused.GetProperty("version").GetString() }));
            var resumed = await ReadMemberPauseViewAsync(admin, space, anna, false);
            AssertImpact(resumed, 0, 0, 0);
            Assert.NotEqual(paused.GetProperty("version").GetString(), resumed.GetProperty("version").GetString());
            var resumedMember = await ReadPauseMemberAsync(db, space, anna);
            Assert.False(resumedMember.Paused);
            Assert.True(resumedMember.Generation > pausedMember.Generation);
            Assert.Equal(unrelatedMember, await ReadPauseMemberAsync(db, space, colleague));
            Assert.Equal(outsideMember, await ReadPauseMemberAsync(db, otherSpace, anna));
            await AssertStateAsync(false);

            var receipts = await db.Database.SqlQuery<Guid>($"""
                SELECT "OperationId" AS "Value" FROM "DirectoryReceipts"
                WHERE "OrganizationId" = {space.OrganizationId!.Value} AND "Action" = 'SetLocalSuspension'
                  AND "ActorUserId" = {admin.Id} AND "TargetUserId" = {anna.Id}
                ORDER BY "PolicyRevision"
                """).ToArrayAsync();
            Assert.Equal(new[] { pause, resume }, receipts);
        });

    private static string MemberPausePath(SharingSpace space, Account member) =>
        $"{Sharing}/organizations/{space.OrganizationId!.Value}/members/{member.Id}/access";

    private static async Task<JsonElement> ReadMemberPauseViewAsync(Account admin, SharingSpace space, Account member, bool paused)
    {
        using var response = await admin.Client.GetAsync($"{MemberPausePath(space, member)}?accountId={admin.Id}");
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(admin.Id, view.GetProperty("accountId").GetGuid());
        Assert.Equal(space.OrganizationId, view.GetProperty("organizationId").GetGuid());
        Assert.Equal(member.Id, view.GetProperty("memberId").GetGuid());
        Assert.Equal(paused, view.GetProperty("paused").GetBoolean());
        Assert.Equal("local", view.GetProperty("directoryState").GetString());
        Assert.False(string.IsNullOrWhiteSpace(view.GetProperty("version").GetString()));
        return view;
    }

    private static async Task<(long Generation, bool Paused)> ReadPauseMemberAsync(KoratDbContext db, SharingSpace space, Account member)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT "MemberJson"::text AS "Value" FROM "OrganizationMembers"
            WHERE "OrganizationId" = {space.OrganizationId!.Value} AND "UserId" = {member.Id}
            """).SingleAsync();
        using var parsed = JsonDocument.Parse(json);
        return (parsed.RootElement.GetProperty("Generation").GetInt64(),
            parsed.RootElement.GetProperty("LocallySuspended").GetBoolean());
    }

    private static async Task<Guid> SubmitPausePublicationAsync(WebApplication app, Account admin, SharingSpace space,
        Account publisher, Guid? publisherAssignment, Account reviewer, Guid reviewerAssignment, Guid recipientAssignment,
        bool approve = true, string? serverId = null)
    {
        serverId ??= (await AddSourceAsync(app, space.SpaceId, name: $"{SourceName} {Guid.NewGuid():N}")).Id.Value;
        var assignment = await AssignmentAsync(admin, reviewerAssignment, recipientAssignment, publisherAssignment, serverId);
        var id = await SubmitAsync(admin, publisher, assignment);
        if (approve) Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
        return id;
    }

    private static async Task AssertPausePublicationEligibilityAsync(WebApplication app, KoratDbContext db, Account recipient,
        SharingSpace space, string organizationName, OrganizationPublication original, bool eligible)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Cookie = recipient.Client.DefaultRequestHeaders.GetValues("Cookie").Single();
        var actor = Assert.IsType<SharingActor>(await services.GetRequiredService<OrganizationSsoProof>().ResolveAsync(context, default));
        Assert.Equal(recipient.Id, actor.Identity.User.Value);
        var selected = await services.GetRequiredService<OrganizationPublications>().ResolveRecipientAsync(actor, original.Id, default);
        if (!eligible)
        {
            Assert.Null(selected);
            await AssertListingDeniedAsync(recipient.Client, original.Id);
            return;
        }

        Assert.NotNull(selected);
        Assert.Equal(original.RecipientAssignmentId, selected.Assignment.AssignmentId);
        Assert.Equal(original.BindingId, selected.Assignment.BindingId);
        Assert.Equal(original.RecipientGeneration, selected.Assignment.Member.Generation);
        Assert.Equal(actor.LoginId, selected.LoginId);
        Assert.Equal(space.OrganizationId, selected.Review.Service.Organization.Value);
        Assert.Equal(space.SpaceId, selected.Review.Service.Space.Value);
        Assert.Equal(original.ServerId, selected.Review.Service.Server.Value);
        Assert.Equal(original.DefinitionDigest, selected.Review.ApprovedDigest);
        Assert.Equal(original.CandidateId, selected.Review.Revision);
        var name = await db.McpServers.Where(s => s.Id == original.ServerId && s.SpaceId == space.SpaceId)
            .Select(s => s.DisplayName).SingleAsync();
        Assert.Equal(original.CandidateId, await AssertListingAsync(db, recipient, original.Id, space,
            organization: organizationName, sourceName: name));
    }
}
