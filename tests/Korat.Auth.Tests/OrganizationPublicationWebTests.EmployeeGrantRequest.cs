using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static string EmployeeGrantRequestPath(Account owner, Guid requestId) =>
        $"{EmployeeGrantReviewRoute}/by-request/{requestId:D}?accountId={owner.Id:D}";

    [Fact]
    public Task EmployeeGrantRequestKeepsSameNameDecisionsSeparateAcrossWithdrawalAndReissue() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            const string secondClient = "synthetic-second-editor";
            await RegisterConsentClientAsync(writer, secondClient);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var viewer = await SignInAsync(reader, "owner");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var first = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            var (authorize, _) = BeginRenewalAuthorization(ConsentOrigin + "/mcp", offline: true, clientId: secondClient);
            await SubmitServiceRequestAsync(browser, url: authorize);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.ClientId == secondClient && r.Status == "pending");
            await AssertEmployeeGrantStatusAsync(viewer.Client, EmployeeGrantRequestPath(viewer, pending.Id), NotFound);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var other = Assert.Single((await ReadRequestsAsync(employee)).Sent, r => r.Id == pending.Id);
            Assert.Equal("approved", other.Status);
            Assert.Equal(first.Request.ClientName, other.ClientName);
            Assert.Equal(first.Request.Name, other.Name);
            Assert.NotEqual(first.Request.Id, other.Id);

            var firstPath = EmployeeGrantRequestPath(viewer, first.Request.Id);
            var otherPath = EmployeeGrantRequestPath(viewer, other.Id);
            await AssertEmployeeGrantStatusAsync(viewer.Client, otherPath, NotFound);
            await AssertEmployeeGrantStatusAsync(employee.Client, EmployeeGrantRequestPath(employee, first.Request.Id), NotFound);
            await AssertEmployeeGrantStatusAsync(reviewer.Client, EmployeeGrantRequestPath(reviewer, first.Request.Id), NotFound);
            await AssertEmployeeGrantStatusAsync(viewer.Client, EmployeeGrantRequestPath(employee, first.Request.Id), Conflict);
            await using var db = Database(reader);
            await AssertEmployeeGrantDetailAsync(viewer, first, space, db, clock, byRequest: true);
            var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.EmployeeGrantReview);
            Assert.Equal(("member_activation", first.Binding.Key.ActivationId.ToString("N"), viewer.Id.ToString("N"),
                "user", "sso", "success", space.SpaceId),
                (audit.TargetType, audit.TargetId, audit.ActorId, audit.ActorType, audit.AuthKind, audit.Outcome, audit.SpaceId));
            using var details = JsonDocument.Parse(audit.DetailsJson!);
            AssertEmployeeGrantProperties(details.RootElement, "organizationId", "activationIds", "actionListStatus");
            Assert.Equal(space.OrganizationId, details.RootElement.GetProperty("organizationId").GetGuid());
            Assert.Equal(first.Binding.Key.ActivationId,
                Assert.Single(details.RootElement.GetProperty("activationIds").EnumerateArray()).GetGuid());
            Assert.Equal("unconfirmed", details.RootElement.GetProperty("actionListStatus").GetString());

            var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, other), secondClient);
            AssertRenewalSuccess(tokens, offline: true);
            var otherBinding = await ValidateRenewalMemberAsync(reader, tokens.Access!, other, accessOffline: true);
            await AssertEmployeeGrantDetailAsync(viewer, (other, otherBinding), space, db, clock, byRequest: true);
            Assert.Equal(NoContent, await ActOnRequestAsync(employee, first.Request, "withdraw"));
            await AssertEmployeeGrantStatusAsync(viewer.Client, firstPath, NotFound);
            clock.Now += TimeSpan.FromSeconds(1);
            var replacement = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            Assert.NotEqual(first.Request.Id, replacement.Request.Id);
            Assert.NotEqual(first.Binding.Approval.Grant, replacement.Binding.Approval.Grant);
            await AssertEmployeeGrantDetailAsync(viewer, replacement, space, db, clock, byRequest: true);
            await AssertEmployeeGrantDetailAsync(viewer, (other, otherBinding), space, db, clock, byRequest: true);
            await AssertEmployeeGrantStatusAsync(viewer.Client, firstPath, NotFound);
        }, observeMemberTools: true);

    [Fact]
    public Task EmployeeGrantRequestClosesAtTheDecisionDeadlineWithAnActiveStoredGrant() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var tokenClient = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, space);
            var issued = await IssueEmployeeGrantAsync(reader, browser, tokenClient, owner, employee, publication);
            await using var db = Database(reader);
            await DateIssuedAccessAsync(db);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == issued.Request.Id);
            Assert.Equal(issued.Request.ExpiresAt, activation.ExpiresAt);

            clock.Now = issued.Request.ExpiresAt.AddSeconds(-1);
            using var viewer = await SignInAsync(reader, "owner");
            await AssertEmployeeGrantDetailAsync(viewer, issued, space, db, clock, byRequest: true);
            clock.Now = issued.Request.ExpiresAt;
            await AssertEmployeeGrantStatusAsync(viewer.Client, EmployeeGrantRequestPath(viewer, issued.Request.Id), NotFound);
            Assert.Equal(GrantStatus.Active, await db.Grants.AsNoTracking().Where(g => g.Id == activation.GrantId)
                .Select(g => g.Status).SingleAsync());
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.EmployeeGrantReview));
        }, observeMemberTools: true);

    [Fact]
    public Task EmployeeGrantRequestRequiresOnlyTheOriginalRequestAndOneExpectedAccount() =>
        WithRenewalHostsAsync(async (writer, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            var request = Guid.NewGuid();
            var prefix = $"{EmployeeGrantReviewRoute}/by-request";
            var barePath = $"{prefix}/{request:D}";
            var valid = EmployeeGrantRequestPath(owner, request);
            foreach (var path in new[]
            {
                $"{prefix}/invalid?accountId={owner.Id:D}", EmployeeGrantRequestPath(owner, Guid.Empty),
                barePath, barePath + "?accountId=", barePath + "?accountId=invalid", $"{barePath}?accountId={Guid.Empty:D}",
                $"{valid}&accountId={owner.Id:D}", $"{valid}&grantId={Guid.NewGuid():N}", valid + "&extra=1"
            })
                await AssertEmployeeGrantStatusAsync(owner.Client, path, BadRequest);
            await AssertEmployeeGrantStatusAsync(owner.Client, valid, NotFound);
        }, observeMemberTools: true);
}
