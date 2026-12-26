using System.Net.Http.Json;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<JsonElement> ReadRecoveryOverviewAsync(Account account)
    {
        using var response = await account.Client.GetAsync(Services);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var overview = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(account.Id, overview.GetProperty("accountId").GetGuid());
        Assert.DoesNotContain(SourceUrl, overview.GetRawText());
        return overview;
    }

    private static JsonElement FindWork(JsonElement overview, Guid id) =>
        Assert.Single(overview.GetProperty("work").EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);

    private static async Task AssertNoRecoveryAsync(Account account, Guid? withdrawableStale = null)
    {
        var overview = await ReadRecoveryOverviewAsync(account);
        if (withdrawableStale is { } id)
        {
            var stale = FindWork(overview, id);
            Assert.Equal("stale", stale.GetProperty("status").GetString());
            Assert.True(stale.GetProperty("canWithdraw").GetBoolean());
        }

        Assert.All(overview.GetProperty("work").EnumerateArray(), row =>
            Assert.False(row.TryGetProperty("recovery", out _)));
        Assert.All(overview.GetProperty("catalog").EnumerateArray(), row =>
            Assert.False(row.TryGetProperty("recovery", out _)));
    }

    private static async Task AssertRecoveryAsync(Account owner, Guid publication, string serverId,
        bool ownerAsPublisher, Guid? publisher, Guid? reviewer, Guid? recipient, bool masked = false)
    {
        var overview = await ReadRecoveryOverviewAsync(owner);
        var row = FindWork(overview, publication);
        Assert.Equal("stale", row.GetProperty("status").GetString());
        Assert.Equal("Unavailable service", row.GetProperty("name").GetString());
        Assert.True(row.GetProperty("canWithdraw").GetBoolean());
        Assert.False(row.GetProperty("canSubmit").GetBoolean());
        Assert.False(row.GetProperty("canDecide").GetBoolean());
        if (masked)
            Assert.Equal(JsonValueKind.Null, row.GetProperty("retainedSourceName").ValueKind);

        Assert.True(row.TryGetProperty("recovery", out var recovery));
        Assert.Equal(JsonValueKind.Object, recovery.ValueKind);
        Assert.Equal(new[] { "ownerAsPublisher", "publisherAssignmentId", "recipientAssignmentId", "reviewerAssignmentId", "serverId" },
            recovery.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(serverId, recovery.GetProperty("serverId").GetString());
        Assert.Equal(ownerAsPublisher, recovery.GetProperty("ownerAsPublisher").GetBoolean());

        void AssertAssignment(string key, Guid? expected)
        {
            var property = recovery.GetProperty(key);
            if (expected is { } assignment)
                Assert.Equal(assignment, property.GetGuid());
            else
                Assert.Equal(JsonValueKind.Null, property.ValueKind);
        }

        AssertAssignment("publisherAssignmentId", publisher);
        AssertAssignment("reviewerAssignmentId", reviewer);
        AssertAssignment("recipientAssignmentId", recipient);
        Assert.All(overview.GetProperty("work").EnumerateArray().Where(x => x.GetProperty("id").GetGuid() != publication),
            other => Assert.False(other.TryGetProperty("recovery", out _)));
    }

    private static async Task<string> ForRecoverySourceAsync(WebApplication app, SharingSpace space, bool local)
    {
        if (!local) return (await AddSourceAsync(app, space.SpaceId)).Id.Value;
        await using var db = Database(app);
        var now = DateTimeOffset.UtcNow;
        var node = NodeId.New();
        db.Nodes.Add(new NodeRecord
        {
            Id = node.Value, Kind = NodeKind.Publisher, SpaceId = space.SpaceId,
            DisplayName = "Synthetic publisher", CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        // Definition and attestation only. The command is never started.
        var server = new McpServer
        {
            Id = McpServerId.New(), SpaceId = new(space.SpaceId), PublisherNodeId = node,
            DisplayName = SourceName, LaunchCommand = "synthetic-review-marker", CreatedAt = now, UpdatedAt = now
        };
        var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
        await repository.UpsertMcpServerAsync(server);
        var source = await PublicationSourceReader.ReadAsync(db, server.SpaceId, server.Id);
        Assert.NotNull(source);
        db.Add(new OrganizationPublisherProfile
        {
            BindingId = space.BindingId!.Value, ServerId = server.Id.Value,
            NodeId = node.Value, SourceRevision = source.Revision, ProfileId = Guid.NewGuid()
        });
        await db.SaveChangesAsync();
        return server.Id.Value;
    }

    [Theory]
    [InlineData("publisher", false)]
    [InlineData("publisher", true)]
    [InlineData("reviewer", false)]
    [InlineData("reviewer", true)]
    public Task RecoverExactlyOnePublicationAfterMemberPause(string role, bool local) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "manager");
            using var outside = await SignInAsync(app, "outside");
            using var author = await SignInAsync(app, "author");
            using var judge = await SignInAsync(app, "judge");
            using var peer = await SignInAsync(app, "peer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var second = await EnableAsync(outside, "Other team");
            var publisher = await InviteAsync(owner, space, author);
            var reviewer = await InviteAsync(owner, space, judge);
            var audience = await InviteAsync(owner, space, employee);
            var backup = await InviteAsync(owner, space, peer);
            var member = role == "publisher" ? author : judge;
            var previous = role == "publisher" ? publisher : reviewer;
            var server = await ForRecoverySourceAsync(app, space, local);
            var otherSource = await ForRecoverySourceAsync(app, second, !local);
            Assert.NotEqual(server, otherSource);
            var source = await AssignmentAsync(owner, reviewer, audience, publisher, server);
            var old = await SubmitAsync(owner, author, source);
            Assert.Equal(NoContent, await ActAsync(judge, old, "approve"));
            var unaffectedSource = await AddSourceAsync(app, space.SpaceId, name: "Independent handbook");
            var unaffected = await SubmitPausePublicationAsync(app, owner, space, owner, null, peer, backup,
                audience, serverId: unaffectedSource.Id.Value);
            var otherPublisher = await InviteAsync(outside, second, author);
            var otherReviewer = await InviteAsync(outside, second, judge);
            var otherAudience = await InviteAsync(outside, second, employee);
            var other = await SubmitPausePublicationAsync(app, outside, second, author, otherPublisher, judge,
                otherReviewer, otherAudience, serverId: otherSource);

            async Task CheckCatalog(Guid? selected)
            {
                var actual = (await ReadServicesAsync(employee)).Catalog;
                var expected = new List<Guid> { other, unaffected };
                if (selected.HasValue) expected.Add(selected.Value);
                Assert.Equal(expected.Order(), actual.Select(p => p.Id).Order());
                Assert.Equal(SourceName, Assert.Single(actual, x => x.Id == other).Name);
                if (selected.HasValue)
                    Assert.Equal(SourceName, Assert.Single(actual, x => x.Id == selected.Value).Name);
            }
            await CheckCatalog(old);
            foreach (var account in new[] { owner, outside, author, judge, peer, employee })
                await AssertNoRecoveryAsync(account);
            async Task Decide(bool pause)
            {
                var card = await ReadMemberPauseViewAsync(owner, space, member, !pause);
                Assert.Equal(NoContent, await PostAsync(owner.Client, MemberPausePath(space, member) + (pause ? "/pause" : "/resume"),
                    new { AccountId = owner.Id, OperationId = Guid.NewGuid(), Version = card.GetProperty("version").GetString() }));
                var list = await ReadServicesAsync(owner);
                var stale = Assert.Single(list.Work, x => x.Id == old);
                Assert.True(stale.CanWithdraw);
                Assert.Equal("stale", stale.Status);
                Assert.Equal(SourceName, stale.RetainedSourceName);
                Assert.Equal(source.SourceRevision, stale.SourceRevision);
                var available = Assert.Single(Assert.Single(list.Managed).Sources, s => s.ServerId == server);
                Assert.Equal(local ? "localProfile" : "anonymousHttp", available.Mode);
                Assert.Equal(stale.SourceRevision, available.SourceRevision);
                Assert.Equal(source.ProfileRevision, available.ProfileRevision);
                Assert.DoesNotContain(Assert.Single(list.Managed).Members, m => m.AssignmentId == previous);
                await AssertRecoveryAsync(owner, old, server, false, role == "publisher" ? null : publisher,
                    role == "reviewer" ? null : reviewer, audience);
                await AssertNoRecoveryAsync(role == "publisher" ? judge : author, old);
                await AssertNoRecoveryAsync(member);
                await AssertNoRecoveryAsync(employee);
                await AssertNoRecoveryAsync(outside);
                await CheckCatalog(null);
                await AssertListingDeniedAsync(employee.Client, old);
            }

            await Decide(true);
            await Decide(false);
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{previous}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            var fresh = await InviteAsync(owner, space, member);
            Assert.NotEqual(fresh, previous);
            Assert.Contains(Assert.Single((await ReadServicesAsync(owner)).Managed).Members,
                m => m.AssignmentId == fresh && m.AccountId == member.Id);
            await AssertRecoveryAsync(owner, old, server, false, role == "publisher" ? null : publisher,
                role == "reviewer" ? null : reviewer, audience);
            var assignment = await AssignmentAsync(owner, role=="reviewer" ? fresh : reviewer, audience,
                role=="publisher" ? fresh : publisher, server);
            Assert.Equal(source.SourceRevision, assignment.SourceRevision);
            Assert.Equal(source.ProfileRevision, assignment.ProfileRevision);
            Assert.Equal(Conflict, await PostAsync(owner.Client, Services + "/assign", assignment));
            await WithdrawStaleAsync(owner, old);
            Assert.DoesNotContain((await ReadServicesAsync(owner)).Work, item => item.Id == old);
            await CheckCatalog(null);
            var replacement = await SubmitAsync(owner, author, assignment with { OperationId = Guid.NewGuid() });
            Assert.NotEqual(old, replacement);
            await CheckCatalog(null);
            Assert.Equal(NoContent, await ActAsync(judge, replacement, "approve"));
            await CheckCatalog(replacement);
            await AssertNoRecoveryAsync(owner);
            await AssertNoRecoveryAsync(judge);
            await AssertNoRecoveryAsync(author);
            await AssertListingDeniedAsync(employee.Client, old);
            await using var db = Database(app);
            await AssertListingAsync(db, employee, replacement, space, local ? "localProfile" : "anonymousHttp");
            await NoCredentialsAsync(db);
        });

    [Theory]
    [InlineData("publisher")]
    [InlineData("reviewer")]
    [InlineData("recipient")]
    public Task OwnerRecoveryUsesOnlyCurrentOriginalAssignments(string role) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var author = await SignInAsync(app, "author");
            using var judge = await SignInAsync(app, "judge");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            // A GUID-looking display label is masked by the existing read model.
            // Recovery must still use the exact server ID.
            var server = await AddSourceAsync(app, space.SpaceId,
                name: role == "recipient" ? Guid.NewGuid().ToString() : SourceName);
            var authorAssignment = await InviteAsync(owner, space, author);
            var review = await InviteAsync(owner, space, judge);
            var audience = await InviteAsync(owner, space, employee);
            var ownerPublisher = role != "publisher";
            var assignment = await AssignmentAsync(owner, review, audience, ownerPublisher ? null : authorAssignment);

            Assert.Equal(NoContent, await PostAsync(owner.Client, Services + "/assign", assignment));
            var draft = Assert.Single((await ReadServicesAsync(owner)).Work);
            Assert.Equal("assigned", draft.Status);
            await AssertNoRecoveryAsync(owner);
            await AssertNoRecoveryAsync(author);
            Assert.Equal(NoContent, await ActAsync(ownerPublisher ? owner : author, draft.Id, "submit"));
            await AssertNoRecoveryAsync(owner);
            await AssertNoRecoveryAsync(judge);
            Assert.Equal(NoContent, await ActAsync(judge, draft.Id, "approve"));

            var (member, original) = role switch
            {
                "publisher" => (author, authorAssignment),
                "reviewer" => (judge, review),
                _ => (employee, audience)
            };
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{original}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));
            var fresh = await InviteAsync(owner, space, member);
            Assert.NotEqual(original, fresh);
            Assert.Contains(Assert.Single((await ReadServicesAsync(owner)).Managed).Members,
                m => m.AssignmentId == fresh && m.AccountId == member.Id);
            await AssertRecoveryAsync(owner, draft.Id, server.Id.Value, ownerPublisher, null,
                role == "reviewer" ? null : review, role == "recipient" ? null : audience, masked: role == "recipient");
            await AssertNoRecoveryAsync(judge, role != "reviewer" ? draft.Id : null);
            await AssertNoRecoveryAsync(author);
            await AssertNoRecoveryAsync(employee);
            await AssertListingDeniedAsync(employee.Client, draft.Id);
            await using var db = Database(app);
            await NoCredentialsAsync(db);

            // An independent reviewer may withdraw the stale approval, but
            // their overview must not offer owner preparation data.
            await WithdrawStaleAsync(role == "reviewer" ? owner : judge, draft.Id);
            Assert.Empty((await ReadServicesAsync(owner)).Work);
        });

    [Theory]
    [InlineData("definition")]
    [InlineData("replacement")]
    [InlineData("profile")]
    [InlineData("invalidated")]
    public Task OwnerRecoveryRequiresUnchangedValidSource(string change) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var judge = await SignInAsync(app, "judge");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, judge);
            var audience = await InviteAsync(owner, space, employee);
            var local = change == "profile";
            var serverId = local
                ? await ForRecoverySourceAsync(app, space, true)
                : (await AddSourceAsync(app, space.SpaceId)).Id.Value;
            var assignment = await AssignmentAsync(owner, review, audience, serverId: serverId);
            var publication = await SubmitAsync(owner, owner, assignment);
            Assert.Equal(NoContent, await ActAsync(judge, publication, "approve"));
            await using var db = Database(app);
            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            if (change == "invalidated")
            {
                var account = db.Users.Where(u => u.Id == new UserId(employee.Id));
                Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Suspended)));
                Assert.Equal(1, await account.ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.Active)));
                Assert.NotNull((await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == publication)).InvalidatedAt);
            }
            else
            {
                // First create a recoverable row. Keep the original row and
                // demonstrate that the new definition invalidates preparation.
                Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{review}/revoke",
                    new Operation(owner.Id, Guid.NewGuid())));
                await AssertRecoveryAsync(owner, publication, serverId, true, null, null, audience);
                if (change == "profile")
                {
                    Assert.Equal(1, await db.Set<OrganizationPublisherProfile>()
                        .Where(p => p.ServerId == serverId)
                        .ExecuteUpdateAsync(x => x.SetProperty(p => p.ProfileId, Guid.NewGuid())));
                }
                else
                {
                    var server = await repository.GetMcpServerAsync(new McpServerId(serverId));
                    Assert.NotNull(server);
                    if (change == "definition")
                    {
                        server.RemoteUrl = SourceUrl + "-edited";
                        await repository.UpsertMcpServerAsync(server);
                    }
                    else
                    {
                        await repository.DeleteMcpServerAsync(server.Id);
                        await AssertNoRecoveryAsync(owner, publication);
                        await repository.UpsertMcpServerAsync(server);
                    }
                }
            }
            var retained = Assert.Single((await ReadServicesAsync(owner)).Work);
            Assert.Equal("stale", retained.Status);
            Assert.Null(retained.RetainedSourceName);
            if (change != "invalidated")
            {
                var source = Assert.Single(Assert.Single((await ReadServicesAsync(owner)).Managed).Sources);
                Assert.Equal(serverId, source.ServerId);
                if (local)
                    Assert.NotEqual(assignment.ProfileRevision, source.ProfileRevision);
                else
                    Assert.NotEqual(assignment.SourceRevision, source.SourceRevision);
            }
            await AssertNoRecoveryAsync(owner, publication);
            await AssertNoRecoveryAsync(judge);
            await AssertNoRecoveryAsync(employee);
            await AssertListingDeniedAsync(employee.Client, publication);
            await WithdrawStaleAsync(owner, publication);
            await NoCredentialsAsync(db);
        });
}
