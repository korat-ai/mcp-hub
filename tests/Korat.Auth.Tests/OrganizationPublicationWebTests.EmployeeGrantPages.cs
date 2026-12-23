using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeGrantReviewPagesRecheckAccessAndAuditOnlyDisclosedPermissions() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var ownerReader = await SignInAsync(reader, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var issued = new Dictionary<Guid, (RequestRow Request, LiveMemberBinding Binding)>();
            for (int i = 0; i < 5; i++)
            {
                var clientId = $"synthetic-editor-{i}";
                await RegisterConsentClientAsync(writer, clientId);
                var result = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication, clientId);
                issued.Add(result.Binding.Key.ActivationId, result);
            }

            async Task<(Guid[] Ids, string? Next)> Page(Account actor, string? cursor)
            {
                var path = EmployeeGrantInventoryPath(actor);
                if (cursor != null) path += "&after=" + Uri.EscapeDataString(cursor);
                using var response = await actor.Client.GetAsync(path);
                Assert.Equal(OK, response.StatusCode);
                AssertPrivateEmployeeGrantResponse(response);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                var root = json.RootElement;
                AssertEmployeeGrantEnvelope(root, actor, clock);
                Assert.True(root.GetProperty("recheckAt").GetDateTimeOffset() <= clock.Now.AddMinutes(1));
                return (root.GetProperty("grants").EnumerateArray().Select(x => x.GetProperty("activationId").GetGuid())
                    .ToArray(), root.GetProperty("next").GetString());
            }

            var (first, cursor) = await Page(owner, null);
            Assert.Equal(4, first.Length);
            Assert.False(string.IsNullOrEmpty(cursor));
            await AssertEmployeeGrantStatusAsync(reviewer.Client,
                EmployeeGrantInventoryPath(reviewer) + "&after=" + Uri.EscapeDataString(cursor), BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantInventoryPath(owner) + "&after=invalid", BadRequest);
            var (last, end) = await Page(ownerReader, cursor);
            Assert.Null(end);
            var final = issued[Assert.Single(last)];
            Assert.Equal(issued.Keys.Order(), first.Concat(last).Order());
            await using var db = Database(reader);
            await AssertEmployeeGrantDetailAsync(ownerReader, final, space, db, clock);

            // A non-null cursor can follow a page with no eligible rows.
            // The remaining permission must be reachable from the other host.
            var retired = first.Select(id => issued[id].Binding.Key.AuthorizationId).ToArray();
            Assert.Equal(4, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .Where(a => retired.Contains(a.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.Status, Statuses.Revoked)));
            var empty = await Page(owner, null);
            Assert.Empty(empty.Ids);
            Assert.False(string.IsNullOrEmpty(empty.Next));
            var remaining = await Page(ownerReader, empty.Next);
            Assert.Equal(last, remaining.Ids);
            Assert.Null(remaining.Next);

            Assert.Equal(NoContent, await ActOnRequestAsync(employee, final.Request, "withdraw"));
            await AssertEmployeeGrantStatusAsync(owner.Client, EmployeeGrantDetailPath(owner, final.Binding), NotFound);
            var repeated = await Page(owner, cursor);
            Assert.Empty(repeated.Ids);
            Assert.Null(repeated.Next);

            var events = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.EmployeeGrantReview)
                .OrderBy(e => e.Seq).ToArrayAsync();
            Assert.Equal(4, events.Length);
            for (int i = 0; i < events.Length; i++)
            {
                var row = events[i];
                Assert.Equal((owner.Id.ToString("N"), "user", "sso", "success", space.SpaceId),
                    (row.ActorId, row.ActorType, row.AuthKind, row.Outcome, row.SpaceId));
                Assert.Equal(i == 2 ? "member_activation" : "employee_grant_page", row.TargetType);
                Assert.Equal((i == 2 ? last[0] : space.OrganizationId!.Value).ToString("N"), row.TargetId);
                using var json = JsonDocument.Parse(row.DetailsJson!);
                if (i == 2)
                {
                    AssertEmployeeGrantProperties(json.RootElement, "organizationId", "activationIds", "actionListStatus");
                    Assert.Equal("unconfirmed", json.RootElement.GetProperty("actionListStatus").GetString());
                }
                else AssertEmployeeGrantProperties(json.RootElement, "organizationId", "activationIds");
                Assert.Equal(space.OrganizationId, json.RootElement.GetProperty("organizationId").GetGuid());
                Assert.Equal(i == 0 ? first : last,
                    json.RootElement.GetProperty("activationIds").EnumerateArray().Select(v => v.GetGuid()));
            }
        }, observeMemberTools: true);
}
