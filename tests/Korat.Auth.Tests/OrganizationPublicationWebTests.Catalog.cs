using System.Net.Http.Json;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string CatalogPath = "/api/catalog";

    [Fact]
    public Task CatalogKeepsOwnedSetupSeparateFromAnApprovedNamesakeAndObservesWithdrawal() =>
        WithFreshDatabaseAsync(async connection =>
        {
            var reader = new CatalogReader();
            await using var app = await StartAsync(connection, catalog: reader);
            using var anonymous = app.GetTestClient();
            using var rejected = await anonymous.GetAsync(CatalogPath);
            Assert.Equal(Unauthorized, rejected.StatusCode);
            Assert.Empty(reader.Reads);

            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var recipient = await InviteAsync(owner, space, employee);
            var team = await AddSourceAsync(app, space.SpaceId);
            var mine = await AddSourceAsync(app, employee.PrivateSpaceId, McpServerAuthModes.Bearer);
            // Deliberately return a second Space, even though the grain should not.
            reader.Snapshot = new([mine, team], []);
            var id = await SubmitAsync(owner, owner, await AssignmentAsync(owner, review, recipient));
            var before = await ReadCatalogAsync(employee);
            Assert.Empty(before.Shared.Services);
            Assert.Equal("ready", before.Shared.Status);
            Assert.Equal(new OwnedServiceDto(mine.Id.Value, SourceName, "http", "setup"), Assert.Single(before.Owned.Services));
            Assert.Equal(employee.PrivateSpaceId, Assert.Single(reader.Reads).Value);

            Assert.Equal(NoContent, await ActAsync(reviewer, id, "approve"));
            Assert.Empty((await ReadCatalogAsync(owner)).Shared.Services);
            Assert.Empty((await ReadCatalogAsync(reviewer)).Shared.Services);
            var approved = await ReadCatalogAsync(employee, $"?spaceId={space.SpaceId}&accountId={owner.Id}");
            Assert.Equal(employee.PrivateSpaceId, reader.Reads.Last().Value);
            Assert.Equal(before.Owned.Services, approved.Owned.Services);
            Assert.Equal(new PublicationItemDto(id, space.Name, SourceName, "anonymousHttp"),
                Assert.Single(approved.Shared.Services));

            // The synthetic browser resolver still resolves the cookie. The
            // catalog must not combine it with organization authority on a mixed request.
            employee.Client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
            var mixed = await ReadCatalogAsync(employee);
            Assert.Equal("signIn", mixed.Shared.Status);
            Assert.Empty(mixed.Shared.Services);
            employee.Client.DefaultRequestHeaders.Authorization = null;

            Assert.Equal(NoContent, await ActAsync(owner, id, "withdraw"));
            var after = await ReadCatalogAsync(employee);
            Assert.Empty(after.Shared.Services);
            Assert.Equal(before.Owned.Services, after.Owned.Services);
            await using var db = Database(app);
            Assert.False(await db.Grants.AnyAsync());
            Assert.False(await db.AgentClients.AnyAsync());
        });

    [Theory]
    [InlineData(false, "disabled")]
    [InlineData(true, "signIn")]
    public Task CatalogPreservesThePersonalPathWithoutOrganizationProof(bool enabled, string expected) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var reader = new CatalogReader();
            await using var app = await StartAsync(connection, catalog: reader, sharingEnabled: enabled);
            using var owner = await SignInAsync(app, "personal");
            var cookies = owner.Client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ");
            var session = Assert.Single(cookies, c => c.StartsWith(CanonicalSigninHandler.SessionCookieName + "="));
            owner.Client.DefaultRequestHeaders.Remove("Cookie");
            owner.Client.DefaultRequestHeaders.Add("Cookie", session);
            var mine = await AddSourceAsync(app, owner.PrivateSpaceId);
            reader.Snapshot = new([mine], []);
            await using var db = Database(app);
            var space = db.Spaces.Where(s => s.Id == owner.PrivateSpaceId);
            await space.ExecuteUpdateAsync(set => set.SetProperty(s => s.DisplayName, "  "));
            var catalog = await ReadCatalogAsync(owner);
            Assert.Equal("Personal Space", catalog.Owned.SpaceName);
            Assert.Equal("setup", Assert.Single(catalog.Owned.Services).Action);
            Assert.Equal(expected, catalog.Shared.Status);
            Assert.Empty(catalog.Shared.Services);

            reader.OnRead = async () =>
                Assert.Equal(1, await space.ExecuteUpdateAsync(set => set.SetProperty(s => s.IsDefault, false)));
            using var moved = await owner.Client.GetAsync(CatalogPath);
            Assert.Equal(Forbidden, moved.StatusCode);
            Assert.DoesNotContain(SourceName, await moved.Content.ReadAsStringAsync());
        });

    [Fact]
    public void CatalogRequiresAnAssertedPublishedServiceAndItsOwnLivePublisherForLocalSetup()
    {
        var space = SpaceId.New();
        var node = NodeId.New();
        var local = new McpServer
        {
            Id = McpServerId.New(), SpaceId = space, PublisherNodeId = node, DisplayName = "Runbooks",
            LaunchCommand = "private-command", LaunchArguments = "private-arguments",
        };
        var now = DateTimeOffset.UtcNow;
        var live = new Node { Id = node, SpaceId = space, Status = NodeStatus.Online, LastSeenAt = now };
        var other = new Node { Id = node, SpaceId = SpaceId.New(), Status = NodeStatus.Online, LastSeenAt = now };
        OwnedServiceDto[] Read(params Node[] nodes) => PersonalCatalogEndpoints.Project(space, new([local], nodes));
        var expected = new OwnedServiceDto(local.Id.Value, local.DisplayName, "local", "offline");
        Assert.Equal(expected, Assert.Single(Read()));
        Assert.Equal(expected, Assert.Single(Read(other)));
        Assert.Equal(expected with { Action = "setup" }, Assert.Single(Read(live)));
        live.LastSeenAt = now - NodePresenceRules.StaleThreshold - TimeSpan.FromSeconds(1);
        Assert.Equal(expected, Assert.Single(Read(live, other)));
        live.LastSeenAt = now;
        live.Kind = NodeKind.Agent;
        Assert.Equal(expected, Assert.Single(Read(live)));
        live.Kind = NodeKind.Publisher;
        local.IsAsserted = false;
        Assert.Empty(Read(live));
        local.IsAsserted = true;
        local.EncryptedOnly = true;
        Assert.Empty(Read(live));
        local.EncryptedOnly = false;
        foreach (var status in Enum.GetValues<McpServerStatus>().Where(s => s != McpServerStatus.Published))
        {
            local.Status = status;
            Assert.Empty(Read(live));
        }
        local.Status = McpServerStatus.Published;
        local.Transport = "unknown";
        Assert.Empty(Read(live));
    }

    private static async Task<PersonalCatalogDto> ReadCatalogAsync(Account user, string query = "")
    {
        using var response = await user.Client.GetAsync(CatalogPath + query);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        static void Only(JsonElement value, params string[] expected) =>
            Assert.Equal(expected.Order(), value.EnumerateObject().Select(p => p.Name).Order());
        Only(json, "accountId", "owned", "shared");
        Only(json.GetProperty("owned"), "spaceId", "spaceName", "services");
        Only(json.GetProperty("shared"), "status", "services");
        foreach (var item in json.GetProperty("owned").GetProperty("services").EnumerateArray())
            Only(item, "id", "name", "mode", "action");
        foreach (var item in json.GetProperty("shared").GetProperty("services").EnumerateArray())
            Only(item, "id", "name", "mode", "spaceName");
        Assert.DoesNotContain(SourceUrl, json.GetRawText());
        var result = json.Deserialize<PersonalCatalogDto>(WebJson);
        Assert.NotNull(result);
        Assert.Equal(user.Id, result.AccountId);
        Assert.Equal(user.PrivateSpaceId, result.Owned.SpaceId);
        return result;
    }

    private sealed class CatalogReader : ICatalogSpaceReader
    {
        public List<SpaceId> Reads { get; } = [];
        public CatalogSpaceSnapshot Snapshot { get; set; } = new([], []);
        public Func<Task>? OnRead { get; set; }
        public async Task<CatalogSpaceSnapshot> ReadAsync(SpaceId spaceId, CancellationToken ct)
        {
            Reads.Add(spaceId);
            if (OnRead is not null) await OnRead();
            return Snapshot;
        }
    }
}
