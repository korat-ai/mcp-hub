using System.Net.Http.Json;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string RemovalPath(Account actor, SharingSpace space, Guid? id = null, Guid? after = null) =>
        $"{Sharing}/removals/{space.BindingId}" + (id.HasValue ? $"/{id}" : "") +
        $"?accountId={actor.Id}&organizationId={space.OrganizationId}&spaceId={Uri.EscapeDataString(space.SpaceId)}" +
        (after.HasValue ? $"&after={after}" : "");

    private static async Task<JsonElement> ReadRemovalPageAsync(Account owner, SharingSpace space, Guid? id = null,
        Guid? after = null)
    {
        using var response = await owner.Client.GetAsync(RemovalPath(owner, space, id, after));
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public Task RemovalHistoryDistinguishesOwnerActionsFromDeclinesAndNewInvitations() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var member = await SignInAsync(app, "recipient");
            await using var db = Database(app);
            Assert.Equal(1, await db.Users.Where(u => u.Id == new UserId(member.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.DisplayName, "Anna Moreno")));
            var space = await EnableAsync(owner);
            var declined = await InviteAsync(owner, space, member, accept: false);
            Assert.Equal(NoContent, await PostAsync(member.Client, $"{Sharing}/invitations/{declined}/decline",
                new Operation(member.Id, Guid.NewGuid())));
            var cancelled = await InviteAsync(owner, space, member, accept: false);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, cancelled, new(owner.Id, Guid.NewGuid())));
            var removed = await InviteAsync(owner, space, member);
            var action = new Operation(owner.Id, Guid.NewGuid());
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, removed, action));
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, removed, action));
            var replacement = await InviteAsync(owner, space, member);

            var list = await ReadRemovalPageAsync(owner, space);
            var results = list.GetProperty("items").EnumerateArray()
                .ToDictionary(s => s.GetProperty("assignmentId").GetGuid(), s => s.GetProperty("status").GetString());
            Assert.Equal(2, results.Count);
            Assert.Equal("no_grants", results[removed]);
            Assert.Equal("cancelled", results[cancelled]);
            Assert.All(list.GetProperty("items").EnumerateArray(),
                item => Assert.Equal("Anna Moreno", item.GetProperty("recipientName").GetString()));
            Assert.DoesNotContain(member.Id.ToString(), list.GetRawText(), StringComparison.OrdinalIgnoreCase);
            foreach (var id in new[] { removed, cancelled })
            {
                var page = await ReadRemovalPageAsync(owner, space, id);
                var summary = page.GetProperty("summary");
                Assert.Equal(results[id], summary.GetProperty("status").GetString());
                Assert.Equal(0, summary.GetProperty("issuanceCount").GetInt32());
                Assert.Equal(0, summary.GetProperty("serviceCount").GetInt32());
                Assert.Empty(page.GetProperty("items").EnumerateArray());
            }
            foreach (var id in new[] { declined, replacement, Guid.NewGuid() })
                Assert.Equal(NotFound, (await owner.Client.GetAsync(RemovalPath(owner, space, id))).StatusCode);
        });

    [Fact]
    public Task RemovalHistoryRequiresTheOriginalActiveOwnerAndBindingOnEveryPage() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var secondOwner = await SignInAsync(app, "reviewer");
            var space = await EnableAsync(owner);
            var other = await EnableAsync(secondOwner);
            var id = await InviteAsync(owner, space, employee);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, id, new(owner.Id, Guid.NewGuid())));
            var returned = await InviteAsync(owner, space, employee);
            using var publicClient = app.GetTestClient();
            foreach (var detail in new Guid?[] { null, id })
            {
                var path = RemovalPath(owner, space, detail);
                _ = await ReadRemovalPageAsync(owner, space, detail);
                Assert.Equal(Unauthorized, (await publicClient.GetAsync(path)).StatusCode);
                Assert.Equal(Conflict, (await employee.Client.GetAsync(path)).StatusCode);
                Assert.Equal(NotFound, (await employee.Client.GetAsync(RemovalPath(employee, space, detail))).StatusCode);
                Assert.Equal(NotFound, (await secondOwner.Client.GetAsync(RemovalPath(secondOwner, space, detail))).StatusCode);
                foreach (var mismatch in new[] { space with { SpaceId = other.SpaceId },
                    space with { OrganizationId = other.OrganizationId }, space with { BindingId = other.BindingId } })
                    Assert.Equal(NotFound, (await owner.Client.GetAsync(RemovalPath(owner, mismatch, detail))).StatusCode);
            }
            Assert.Equal(NotFound, (await secondOwner.Client.GetAsync(RemovalPath(secondOwner, other, id))).StatusCode);
            Assert.Equal(NotFound, (await secondOwner.Client.GetAsync(RemovalPath(secondOwner, other, after: id))).StatusCode);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, returned, new(owner.Id, Guid.NewGuid())));
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/spaces/{space.SpaceId}/disable",
                new { AccountId = owner.Id, OperationId = Guid.NewGuid(), space.OrganizationId, space.BindingId }));
            var rebound = await EnableAsync(owner, "New team");
            Assert.NotEqual(space.BindingId, rebound.BindingId);
            Assert.Equal(NotFound, (await owner.Client.GetAsync(RemovalPath(owner, space, id))).StatusCode);
            Assert.Equal(NotFound, (await owner.Client.GetAsync(RemovalPath(owner, rebound, id))).StatusCode);
            Assert.Empty((await ReadRemovalPageAsync(owner, rebound)).GetProperty("items").EnumerateArray());
        });

    [Theory]
    [InlineData("space")]
    [InlineData("role")]
    [InlineData("generation")]
    [InlineData("epoch")]
    public Task RemovalHistoryEndsWithOwnerAuthorityOnTheSameBinding(string change) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartAsync(connection);
            using var owner = await SignInAsync(app, "owner");
            using var colleague = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var id = await InviteAsync(owner, space, colleague);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, id, new(owner.Id, Guid.NewGuid())));
            _ = await ReadRemovalPageAsync(owner, space, id);
            await using var db = Database(app);
            var changed = change switch
            {
                "space" => await db.Spaces.Where(s => s.Id == space.SpaceId)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.IsDefault, false)
                        .SetProperty(s => s.OwnerUserId, colleague.Id.ToString("N"))),
                "role" => await db.SpaceMembers.Where(m => m.SpaceId == space.SpaceId &&
                    m.UserId == owner.Id.ToString("N")).ExecuteDeleteAsync(),
                "generation" => await db.Database.ExecuteSqlAsync($"""
                    UPDATE "OrganizationSpaceBindings" SET "OwnerGeneration" = "OwnerGeneration" + 1
                    WHERE "Id" = {space.BindingId}
                    """),
                "epoch" => await db.Database.ExecuteSqlAsync($"""
                    UPDATE "OrganizationSpaceBindings" SET "AdministrationEpoch" = "AdministrationEpoch" + 1
                    WHERE "Id" = {space.BindingId}
                    """),
                _ => throw new InvalidOperationException()
            };
            Assert.Equal(1, changed);
            if (change == "space")
            {
                // Keep the new owner's personal Space as their only default.
                Assert.Equal(1, await db.SpaceMembers.Where(m => m.SpaceId == space.SpaceId &&
                    m.UserId == owner.Id.ToString("N")).ExecuteUpdateAsync(set =>
                        set.SetProperty(m => m.UserId, colleague.Id.ToString("N"))));
            }
            foreach (var actor in new[] { owner, colleague })
            {
                Assert.Equal(NotFound, (await actor.Client.GetAsync(RemovalPath(actor, space))).StatusCode);
                Assert.Equal(NotFound, (await actor.Client.GetAsync(RemovalPath(actor, space, id))).StatusCode);
            }
        });

    [Fact]
    public Task RemovalHistoryUsesStablePagesForSimultaneousClosuresAndKeepsOnlyOwnerReceipts() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            await using var app = await StartAsync(connection, clock);
            using var owner = await SignInAsync(app, "owner");
            using var person = await SignInAsync(app, "recipient");
            var space = await EnableAsync(owner);
            var expected = new HashSet<Guid>();
            for (var index = 0; index < 21; ++index)
            {
                var id = await InviteAsync(owner, space, person, accept: false);
                Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, id, new(owner.Id, Guid.NewGuid())));
                Assert.True(expected.Add(id));
            }
            var first = await ReadRemovalPageAsync(owner, space);
            Assert.Equal(20, first.GetProperty("items").GetArrayLength());
            var cursor = first.GetProperty("next").GetGuid();
            clock.Now += TimeSpan.FromSeconds(1);
            var newest = await InviteAsync(owner, space, person, accept: false);
            Assert.Equal(NoContent, await PostOwnerAssignmentCloseAsync(owner, newest, new(owner.Id, Guid.NewGuid())));
            var tail = await ReadRemovalPageAsync(owner, space, after: cursor);
            Assert.Single(tail.GetProperty("items").EnumerateArray());
            Assert.False(tail.TryGetProperty("next", out var end) && end.ValueKind != JsonValueKind.Null);
            var actual = first.GetProperty("items").EnumerateArray().Concat(tail.GetProperty("items").EnumerateArray());
            foreach (var row in actual) Assert.True(expected.Remove(row.GetProperty("assignmentId").GetGuid()));
            Assert.Empty(expected);
            var refreshed = await ReadRemovalPageAsync(owner, space);
            Assert.Equal(newest, refreshed.GetProperty("items")[0].GetProperty("assignmentId").GetGuid());
        });
}
