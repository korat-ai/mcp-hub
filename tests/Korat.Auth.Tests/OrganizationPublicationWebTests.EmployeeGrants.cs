using System.Net;
using System.Text.Json;
using Korat.Cloud.Web.Auth;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string EmployeeGrantReviewRoute = Sharing + "/employee-grants";

    private static async Task<(RequestRow Request, LiveMemberBinding Binding)> IssueEmployeeGrantAsync(
        WebApplication reader, HttpClient browser, HttpClient tokenClient, Account owner, Account employee,
        Guid publication, string clientId = ConsentClientId, int option = 0)
    {
        var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication,
            offline: true, clientId: clientId, option: option);
        var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request), clientId);
        AssertRenewalSuccess(tokens, offline: true);
        var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, request, accessOffline: true);
        return (request, binding);
    }

    [Fact]
    public Task EmployeeGrantReviewKeepsIndependentAppsWithoutAnOpenSessionAndClosesExactOldCards() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            const string alternateClient = "synthetic-second-editor";
            await RegisterConsentClientAsync(writer, alternateClient);
            using var owner = await SignInAsync(writer, "owner");
            using var otherOwner = await SignInAsync(writer, "other-owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            using var ownerReader = await SignInAsync(reader, "owner");
            using var otherOwnerReader = await SignInAsync(reader, "other-owner");

            var northSpace = await EnableAsync(owner, "North");
            var northPublication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, northSpace);
            var first = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, northPublication);
            var second = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, northPublication, alternateClient);
            var southSpace = await EnableAsync(otherOwner, "South");
            var southPublication = await PrepareEmployeeGrantPublicationAsync(writer, otherOwner, reviewer, employee, southSpace);
            var other = await IssueEmployeeGrantAsync(reader, browser, tokenClient, otherOwner, employee, southPublication);
            Assert.Equal(first.Request.ClientName, second.Request.ClientName);
            Assert.Equal(first.Request.Name, other.Request.Name);
            Assert.NotEqual(first.Binding.Key.ActivationId, second.Binding.Key.ActivationId);
            Assert.NotEqual(first.Binding.Key.ServerId, other.Binding.Key.ServerId);

            await using var db = Database(reader);
            Assert.Empty(await db.Sessions.AsNoTracking().ToListAsync());
            var firstCard = await AssertEmployeeGrantDetailAsync(ownerReader, first, northSpace, db, clock);
            var secondCard = await AssertEmployeeGrantDetailAsync(ownerReader, second, northSpace, db, clock);
            var otherCard = await AssertEmployeeGrantDetailAsync(otherOwnerReader, other, southSpace, db, clock);
            Assert.Equal(firstCard.GetProperty("clientName").GetString(), secondCard.GetProperty("clientName").GetString());
            Assert.Equal(firstCard.GetProperty("serviceName").GetString(), otherCard.GetProperty("serviceName").GetString());
            await AssertEmployeeGrantInventoryAsync(ownerReader, clock, first.Binding, second.Binding);
            await AssertEmployeeGrantInventoryAsync(otherOwnerReader, clock, other.Binding);
            await AssertEmployeeGrantInventoryAsync(employee, clock);
            await AssertEmployeeGrantInventoryAsync(reviewer, clock);
            await AssertEmployeeGrantStatusAsync(otherOwnerReader.Client, EmployeeGrantDetailPath(otherOwnerReader, first.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(otherOwnerReader.Client, ActionPath(EmployeeGrantDetailPath(otherOwnerReader, first.Binding)), NotFound);
            await AssertEmployeeGrantStatusAsync(employee.Client, ActionPath(EmployeeGrantDetailPath(employee, first.Binding)), NotFound);
            await AssertEmployeeGrantStatusAsync(employee.Client, EmployeeGrantDetailPath(employee, first.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(reviewer.Client, EmployeeGrantDetailPath(reviewer, first.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantDetailPath(otherOwner, first.Binding), Conflict);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantInventoryPath(otherOwner), Conflict);

            // Revoke one approval through the existing employee route. The replacement's
            // application name and service are deliberately identical to the original.
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, first.Request, "withdraw"));
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantDetailPath(ownerReader, first.Binding), NotFound);
            await AssertEmployeeGrantInventoryAsync(ownerReader, clock, second.Binding);
            await AssertEmployeeGrantDetailAsync(ownerReader, second, northSpace, db, clock);
            clock.Now += TimeSpan.FromSeconds(1);
            var replacement = await IssueEmployeeGrantAsync(reader, browser, tokenClient,
                owner, employee, northPublication);
            Assert.NotEqual(first.Binding.Key.ActivationId, replacement.Binding.Key.ActivationId);
            Assert.NotEqual(first.Binding.Approval.Grant, replacement.Binding.Approval.Grant);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, ActionPath(EmployeeGrantDetailPath(ownerReader, first.Binding)), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client,
                ActionPath(EmployeeGrantDetailPath(ownerReader, second.Binding, replacement.Binding.Approval.Grant.Value)), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantDetailPath(ownerReader, first.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client,
                EmployeeGrantDetailPath(ownerReader, first.Binding, replacement.Binding.Approval.Grant.Value), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client,
                EmployeeGrantDetailPath(ownerReader, replacement.Binding, first.Binding.Approval.Grant.Value), NotFound);
            await AssertEmployeeGrantDetailAsync(ownerReader, replacement, northSpace, db, clock);
            await AssertEmployeeGrantDetailAsync(ownerReader, second, northSpace, db, clock);
            await AssertEmployeeGrantInventoryAsync(ownerReader, clock, replacement.Binding, second.Binding);

            Assert.Equal(NoContent, await ActAsync(owner, northPublication, "withdraw"));
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantDetailPath(ownerReader, replacement.Binding), NotFound);
            await AssertEmployeeGrantStatusAsync(ownerReader.Client, EmployeeGrantDetailPath(ownerReader, second.Binding), NotFound);
            await AssertEmployeeGrantInventoryAsync(ownerReader, clock);
            await AssertEmployeeGrantDetailAsync(otherOwnerReader, other, southSpace, db, clock);
            Assert.Empty(await db.Sessions.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Set<MemberToolObservation>().AsNoTracking().ToListAsync());
        }, observeMemberTools: true);

    [Theory]
    [InlineData("expiry")]
    [InlineData("owner-role")]
    [InlineData("owner-transfer")]
    [InlineData("employee-assignment")]
    [InlineData("registration")]
    public Task EmployeeGrantReviewRechecksAuthorityWithoutRelyingOnGrantStatus(string change) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment);
            var issued = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            await using var db = Database(writer);
            await AssertEmployeeGrantDetailAsync(owner, issued, space, db, clock);
            if (change == "expiry") await DateIssuedAccessAsync(db);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == issued.Binding.Key.ActivationId);

            switch (change)
            {
                case "expiry":
                    clock.Now = activation.ExpiresAt;
                    break;
                case "owner-role":
                    Assert.Equal(1, await db.SpaceMembers.Where(m => m.SpaceId == space.SpaceId &&
                        m.UserId == owner.Id.ToString("N")).ExecuteDeleteAsync());
                    break;
                case "owner-transfer":
                    Assert.Equal(1, await db.Spaces.Where(s => s.Id == space.SpaceId).ExecuteUpdateAsync(set => set
                        .SetProperty(s => s.IsDefault, false).SetProperty(s => s.OwnerUserId, reviewer.Id.ToString("N"))));
                    Assert.Equal(1, await db.SpaceMembers.Where(m => m.SpaceId == space.SpaceId &&
                        m.UserId == owner.Id.ToString("N")).ExecuteUpdateAsync(set => set.SetProperty(m => m.UserId, reviewer.Id.ToString("N"))));
                    break;
                case "employee-assignment":
                    Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke",
                        new Operation(owner.Id, Guid.NewGuid())));
                    break;
                case "registration":
                    Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.Id == issued.Binding.Key.ApplicationId)
                        .ExecuteUpdateAsync(set => set.SetProperty(a => a.ConcurrencyToken, "changed-synthetic-registration")));
                    break;
            }
            // No expiry or reconciliation worker is running in the TestServer. An
            // active status alone cannot keep the expired or stale authority visible.
            if (change != "employee-assignment")
            {
                Assert.Null((await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == activation.Id)).RevokedAt);
                Assert.Equal(GrantStatus.Active, (await db.Grants.AsNoTracking().SingleAsync(g => g.Id == activation.GrantId)).Status);
            }
            // New SSO proof after the clock change. Use the owner identity independently
            // of the original page, even when the owner has since lost their Space.
            using var signedIn = await OrganizationSsoHost.SignInAsync(reader, "owner");
            await AssertEmployeeGrantStatusAsync(signedIn, EmployeeGrantDetailPath(owner, issued.Binding), NotFound);
            using var list = await signedIn.GetAsync(EmployeeGrantInventoryPath(owner));
            Assert.Equal(OK, list.StatusCode);
            AssertPrivateEmployeeGrantResponse(list);
            using var json = JsonDocument.Parse(await list.Content.ReadAsStreamAsync());
            Assert.Empty(json.RootElement.GetProperty("grants").EnumerateArray());
        }, observeMemberTools: true);

    [Fact]
    public Task EmployeeGrantReviewRequiresTheExactRegisteredPilotScope() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            // The fixture with unrestricted employee issuance prepares two valid
            // grants. The separately registered pilot host may see just one.
            await using var setup = await start(true);
            using var owner = await SignInAsync(setup, "owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            using var browser = ConsentBrowser(setup, employee);
            using var tokenClient = CreateRenewalClient(setup);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(setup, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            var selected = await IssueEmployeeGrantAsync(setup, browser, tokenClient, owner, employee, publication);
            var another = await AddSourceAsync(setup, space.SpaceId, name: "Synthetic onboarding handbook");
            var anotherPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, another.Id.Value);
            var outside = await IssueEmployeeGrantAsync(setup, browser, tokenClient, owner, employee, anotherPublication);
            Assert.NotEqual(selected.Binding.Key.ServerId, outside.Binding.Key.ServerId);
            await AssertEmployeeGrantInventoryAsync(owner, clock, selected.Binding, outside.Binding);

            await using var closed = await start();
            using var closedOwner = await SignInAsync(closed, "owner");
            await AssertEmployeeGrantStatusAsync(closedOwner.Client, EmployeeGrantInventoryPath(closedOwner), NotFound);
            await AssertEmployeeGrantStatusAsync(closedOwner.Client, EmployeeGrantRequestPath(closedOwner, selected.Request.Id), NotFound);
            await AssertEmployeeGrantStatusAsync(closedOwner.Client, EmployeeGrantDetailPath(closedOwner, selected.Binding), NotFound);

            await using var pilot = await start(pilot: settings => SetPilot(settings, space.OrganizationId!.Value,
                space.SpaceId, source.Id.Value, selected.Binding.SourceRevision));
            using var pilotOwner = await SignInAsync(pilot, "owner");
            await using var db = Database(pilot);
            await AssertEmployeeGrantInventoryAsync(pilotOwner, clock, selected.Binding);
            await AssertEmployeeGrantDetailAsync(pilotOwner, selected, space, db, clock);
            await AssertEmployeeGrantDetailAsync(pilotOwner, selected, space, db, clock, byRequest: true);
            await AssertEmployeeGrantStatusAsync(pilotOwner.Client, EmployeeGrantRequestPath(pilotOwner, outside.Request.Id), NotFound);
            await AssertEmployeeGrantStatusAsync(pilotOwner.Client, EmployeeGrantDetailPath(pilotOwner, outside.Binding), NotFound);
            Assert.Empty(await db.Sessions.AsNoTracking().ToListAsync());
            AssertNoClusterCalls(setup);
            AssertNoClusterCalls(closed);
            AssertNoClusterCalls(pilot);
        }, dcr: false, configureStartup: settings => settings["Organizations:MemberToolObservationsEnabled"] = "true");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmployeeGrantReviewRequiresThePilotAndFreshBrowserProof(bool pilot) =>
        WithRenewalHostsAsync(async (writer, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var anonymous = OrganizationSsoHost.CreateClient(writer);
            using var withoutProof = OrganizationSsoHost.CreateClient(writer);
            withoutProof.DefaultRequestHeaders.Add("Cookie", string.Join("; ", owner.Client.DefaultRequestHeaders
                .GetValues("Cookie").Single().Split("; ", StringSplitOptions.RemoveEmptyEntries)
                .Where(cookie => !cookie.StartsWith(OrganizationSsoProof.CookieName + "=", StringComparison.Ordinal))));
            var list = EmployeeGrantInventoryPath(owner);
            var detail = $"{EmployeeGrantReviewRoute}/{Guid.NewGuid():D}?accountId={owner.Id:D}&grantId={Guid.NewGuid():N}";
            var actions = ActionPath(detail);
            var byRequest = EmployeeGrantRequestPath(owner, Guid.NewGuid());
            if (!pilot)
            {
                await AssertEmployeeGrantStatusAsync(anonymous, byRequest, NotFound);
                await AssertEmployeeGrantStatusAsync(anonymous, actions, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, actions, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, list, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, detail, NotFound);
                await AssertEmployeeGrantStatusAsync(anonymous, list, NotFound);
                return;
            }

            await AssertEmployeeGrantInventoryAsync(owner, clock);
            foreach (var path in new[] { list, detail, actions, byRequest })
            {
                await AssertEmployeeGrantStatusAsync(anonymous, path, Unauthorized);
                await AssertEmployeeGrantStatusAsync(withoutProof, path, Forbidden);
                owner.Client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
                await AssertEmployeeGrantStatusAsync(owner.Client, path, Forbidden);
                owner.Client.DefaultRequestHeaders.Authorization = null;
            }
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantReviewRoute, BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantReviewRoute + "?accountId=invalid", BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, list + $"&accountId={owner.Id:D}", BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, detail + $"&grantId={Guid.NewGuid():N}", BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, $"{EmployeeGrantReviewRoute}/{Guid.NewGuid():D}?accountId={owner.Id:D}&grantId=invalid", BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, $"{EmployeeGrantReviewRoute}/invalid?accountId={owner.Id:D}&grantId={Guid.NewGuid():N}", BadRequest);
            foreach (var key in new[] { RequestSwitch, MemberConsentWorkflow.EnabledKey, "Sso:Issuer" })
            {
                var original = writer.Configuration[key];
                writer.Configuration[key] = key == "Sso:Issuer" ? null : "false";
                await AssertEmployeeGrantStatusAsync(owner.Client, actions, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, list, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, detail, NotFound);
                await AssertEmployeeGrantStatusAsync(owner.Client, byRequest, NotFound);
                writer.Configuration[key] = original;
            }
            clock.Now += OrganizationSsoProof.Lifetime;
            await AssertEmployeeGrantStatusAsync(owner.Client, byRequest, Forbidden);
            await AssertEmployeeGrantStatusAsync(owner.Client, actions, Forbidden);
            await AssertEmployeeGrantStatusAsync(owner.Client, list, Forbidden);
            await AssertEmployeeGrantStatusAsync(owner.Client, detail, Forbidden);
        }, observeMemberTools: pilot);

    private static async Task<Guid> PrepareEmployeeGrantPublicationAsync(WebApplication app, Account owner, Account reviewer,
        Account employee, SharingSpace space)
    {
        var review = await InviteAsync(owner, space, reviewer);
        var assignment = await InviteAsync(owner, space, employee);
        var source = await AddSourceAsync(app, space.SpaceId);
        return await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
    }

    private static string EmployeeGrantInventoryPath(Account account) =>
        $"{EmployeeGrantReviewRoute}?accountId={account.Id:D}";

    private static string EmployeeGrantDetailPath(Account account, LiveMemberBinding binding, string? grantId = null) =>
        $"{EmployeeGrantReviewRoute}/{binding.Key.ActivationId:D}?accountId={account.Id:D}&grantId={grantId ?? binding.Approval.Grant.Value}";

    private static async Task AssertEmployeeGrantStatusAsync(HttpClient client, string path, HttpStatusCode status)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(status, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
    }

    private static void AssertPrivateEmployeeGrantResponse(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static async Task AssertEmployeeGrantInventoryAsync(Account owner, ReviewClock clock, params LiveMemberBinding[] expected)
    {
        using var response = await owner.Client.GetAsync(EmployeeGrantInventoryPath(owner));
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = document.RootElement;
        AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grants", "next");
        AssertEmployeeGrantEnvelope(root, owner, clock);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("next").ValueKind);
        var grants = root.GetProperty("grants").EnumerateArray().ToArray();
        Assert.Equal(expected.Select(b => (b.Key.ActivationId, b.Approval.Grant.Value)).Order(),
            grants.Select(g => (g.GetProperty("activationId").GetGuid(), g.GetProperty("grantId").GetString()!)).Order());
        Assert.All(grants, AssertEmployeeGrantCardProperties);
    }

    private static async Task<JsonElement> AssertEmployeeGrantDetailAsync(Account owner,
        (RequestRow Request, LiveMemberBinding Binding) expected, SharingSpace space, KoratDbContext db, ReviewClock clock,
        bool byRequest = false)
    {
        var (request, binding) = expected;
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == binding.Key.ActivationId);
        var path = byRequest ? EmployeeGrantRequestPath(owner, request.Id) : EmployeeGrantDetailPath(owner, binding);
        using var response = await owner.Client.GetAsync(path);
        Assert.Equal(OK, response.StatusCode);
        AssertPrivateEmployeeGrantResponse(response);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = document.RootElement;
        if (byRequest)
        {
            AssertEmployeeGrantProperties(root, "requestId", "accountId", "checkedAt", "recheckAt", "grant", "actionList");
            Assert.Equal(request.Id, root.GetProperty("requestId").GetGuid());
        }
        else AssertEmployeeGrantProperties(root, "accountId", "checkedAt", "recheckAt", "grant", "actionList");
        var actions = root.GetProperty("actionList");
        AssertEmployeeGrantProperties(actions, "status", "lastCompletedAt");
        Assert.Equal("unconfirmed", actions.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, actions.GetProperty("lastCompletedAt").ValueKind);
        AssertEmployeeGrantEnvelope(root, owner, clock);
        var card = root.GetProperty("grant");
        AssertEmployeeGrantCardProperties(card);
        Assert.Equal(binding.Key.ActivationId.ToString("D"), card.GetProperty("activationId").GetString());
        Assert.Equal(activation.GrantId, card.GetProperty("grantId").GetString());
        Assert.Equal(request.EmployeeId.ToString("D"), card.GetProperty("employeeId").GetString());
        Assert.Equal(request.EmployeeName, card.GetProperty("employeeName").GetString());
        Assert.Equal(request.ClientId, card.GetProperty("clientId").GetString());
        Assert.Equal(request.ClientName, card.GetProperty("clientName").GetString());
        Assert.Equal(space.OrganizationId!.Value.ToString("D"), card.GetProperty("organizationId").GetString());
        Assert.Equal(request.OrganizationName, card.GetProperty("organizationName").GetString());
        Assert.Equal(space.SpaceId, card.GetProperty("spaceId").GetString());
        Assert.Equal(space.Name, card.GetProperty("spaceName").GetString());
        Assert.Equal(binding.Key.ServerId, card.GetProperty("serverId").GetString());
        Assert.Equal(request.Name, card.GetProperty("serviceName").GetString());
        Assert.Equal(binding.PublicationId.ToString("D"), card.GetProperty("publicationId").GetString());
        Assert.Equal(binding.ExecutionBinding.ToString("D"), card.GetProperty("executionBinding").GetString());
        Assert.Equal("anonymousHttp", card.GetProperty("mode").GetString());
        Assert.Equal(activation.IssuedAt, card.GetProperty("issuedAt").GetDateTimeOffset());
        if (activation.ExpiresAt == MemberActivation.UntilRevoked)
            Assert.Equal(JsonValueKind.Null, card.GetProperty("expiresAt").ValueKind);
        else
            Assert.Equal(activation.ExpiresAt, card.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= activation.ExpiresAt);
        return card.Clone();
    }

    private static void AssertEmployeeGrantEnvelope(JsonElement root, Account owner, ReviewClock clock)
    {
        Assert.Equal(owner.Id.ToString("D"), root.GetProperty("accountId").GetString());
        var checkedAt = root.GetProperty("checkedAt").GetDateTimeOffset();
        var recheckAt = root.GetProperty("recheckAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, checkedAt.Offset);
        Assert.Equal(TimeSpan.Zero, recheckAt.Offset);
        Assert.True(checkedAt <= clock.Now && clock.Now - checkedAt <= TimeSpan.FromSeconds(1));
        Assert.True(recheckAt > checkedAt);
    }

    private static void AssertEmployeeGrantCardProperties(JsonElement card)
    {
        AssertEmployeeGrantProperties(card, "activationId", "grantId", "employeeId", "employeeName", "clientId", "clientName",
            "organizationId", "organizationName", "spaceId", "spaceName", "serverId", "serviceName", "publicationId",
            "executionBinding", "mode", "issuedAt", "expiresAt");
        Assert.False(card.GetRawText().Contains(SourceUrl, StringComparison.Ordinal));
    }

    private static void AssertEmployeeGrantProperties(JsonElement node, params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal), node.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
}
