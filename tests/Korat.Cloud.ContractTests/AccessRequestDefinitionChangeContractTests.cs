using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.IntegrationTests;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Cloud.ContractTests;

public sealed class AccessRequestDefinitionChangeContractTests(KoratIntegrationFixture fixture)
    : IClassFixture<KoratIntegrationFixture>
{
    [Fact]
    public async Task DefinitionChange_IsProjectedOnlyForTheOwnersPendingReview()
    {
        const string previousCommand = "previous-fixture-executable";
        const string previousArguments = "previous-fixture-arguments";
        const string currentCommand = "current-fixture-executable";
        const string currentArguments = "current-fixture-arguments";
        var owner = await fixture.SeedUserAsync("definition-owner@example.test", "Definition Owner");
        var otherOwner = await fixture.SeedUserAsync("definition-other@example.test", "Other Space Owner");
        var space = fixture.ClusterClient.GetGrain<ISpaceGrain>(owner.SpaceId);
        var publisher = NodeId.New();
        var consumer = ConsumerId.New();
        var changed = (await space.PublishMcpServerAsync(publisher, "Changed", previousCommand, previousArguments))!;
        var approved = await space.CreateAccessRequestAsync(consumer, changed.Id, publisher);
        await space.ApproveAccessRequestAsync(approved.Id, owner.UserId);
        var republished = (await space.PublishMcpServerAsync(publisher, "Changed", currentCommand, currentArguments))!;
        var pending = await space.CreateAccessRequestAsync(consumer, changed.Id, publisher);
        var denied = await space.CreateAccessRequestAsync(ConsumerId.New(), changed.Id, publisher);
        await space.DenyAccessRequestAsync(denied.Id, owner.UserId);
        var unchanged = (await space.PublishMcpServerAsync(publisher, "Unchanged", "echo", "unchanged-fixture"))!;
        var unchangedRequest = await space.CreateAccessRequestAsync(consumer, unchanged.Id, publisher);

        using var client = await fixture.CreateAuthenticatedClientAsync(owner.UserId);
        var overview = await client.GetFromJsonAsync<JsonElement>("/api/space");
        var overviewRequests = overview.GetProperty("pendingAccessRequests");
        Assert.True(FindRequest(overviewRequests, pending.Id).GetProperty("hasDefinitionChange").GetBoolean());
        Assert.False(FindRequest(overviewRequests, unchangedRequest.Id).GetProperty("hasDefinitionChange").GetBoolean());
        Assert.DoesNotContain("\"definitionChange\"", overview.GetRawText());
        AssertNoLaunchData(overview);

        using var listResponse = await client.GetAsync("/api/access-requests");
        listResponse.EnsureSuccessStatusCode();
        Assert.True(listResponse.Headers.CacheControl?.NoStore);
        var list = await listResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, FindRequest(list, unchangedRequest.Id).GetProperty("definitionChange").ValueKind);

        var detailPath = $"/api/access-requests/{pending.Id.Value}";
        using var detailResponse = await client.GetAsync(detailPath);
        detailResponse.EnsureSuccessStatusCode();
        Assert.True(detailResponse.Headers.CacheControl?.NoStore);
        var detail = await detailResponse.Content.ReadFromJsonAsync<JsonElement>();
        var definition = detail.GetProperty("definitionChange");
        Assert.NotNull(republished.DefinitionChangedAt);
        var expected = JsonSerializer.SerializeToElement(new
        {
            changedAt = republished.DefinitionChangedAt,
            previousCommand,
            previousArguments,
            currentCommand,
            currentArguments
        });
        Assert.True(JsonElement.DeepEquals(expected, definition), definition.GetRawText());
        var listedDefinition = FindRequest(list, pending.Id).GetProperty("definitionChange");
        Assert.True(JsonElement.DeepEquals(expected, listedDefinition), listedDefinition.GetRawText());

        foreach (var request in new[] { approved, denied, unchangedRequest })
        {
            var inactiveDetail = await client.GetFromJsonAsync<JsonElement>($"/api/access-requests/{request.Id.Value}");
            Assert.Equal(JsonValueKind.Null, inactiveDetail.GetProperty("definitionChange").ValueKind);
            AssertNoLaunchData(inactiveDetail);
        }

        using var otherClient = await fixture.CreateAuthenticatedClientAsync(otherOwner.UserId);
        using var crossSpace = await otherClient.GetAsync(detailPath);
        Assert.Equal(HttpStatusCode.NotFound, crossSpace.StatusCode);
        using var anonymousClient = fixture.Factory.CreateClient();
        using var anonymous = await anonymousClient.GetAsync(detailPath);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        static void AssertNoLaunchData(JsonElement payload)
        {
            var json = payload.GetRawText();
            Assert.DoesNotContain(previousCommand, json);
            Assert.DoesNotContain(previousArguments, json);
            Assert.DoesNotContain(currentCommand, json);
            Assert.DoesNotContain(currentArguments, json);
            Assert.DoesNotContain("unchanged-fixture", json);
        }
    }

    private static JsonElement FindRequest(JsonElement requests, AccessRequestId id) =>
        requests.EnumerateArray().Single(row => row.GetProperty("id").GetProperty("value").GetString() == id.Value);
}
