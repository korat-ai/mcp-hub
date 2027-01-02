using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            var fixture = await PreparePilotWebAsync(start, ct);
            await using var app = await start(pilot: settings => SetPilot(settings,
                fixture.Space.OrganizationId!.Value, fixture.Space.SpaceId, fixture.Server, fixture.Revision));
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var peer = await SignInAsync(app, "peer");
            using var employeeBrowser = ConsentBrowser(app, employee);
            using var peerBrowser = ConsentBrowser(app, peer);

            var (removed, retained, firstForm, peerForm, _, peerVerifier, peerAssignment) =
                await OpenBothPilotConfirmationsAsync(fixture, owner, employee, peer, employeeBrowser, peerBrowser);

            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);

            // Both employees keep their original confirmation pages open while the
            // owner removes just one publication through the normal sharing endpoint.
            Assert.Equal(NoContent, await ActAsync(owner, fixture.Publication, "withdraw"));
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(retained, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            Assert.Equal(retained, Assert.Single((await ReadRequestsAsync(owner)).Received));

            using var refused = await PostConsentAsync(employeeBrowser, firstForm.Submit("member_activate", null));
            Assert.Equal(Conflict, refused.StatusCode);
            Assert.Null(refused.Headers.Location);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);
            Assert.Equal(retained, Assert.Single((await ReadRequestsAsync(peer)).Sent));

            // Submit the colleague's original enabled form, without another GET.
            using var accepted = await PostConsentAsync(peerBrowser, peerForm.Submit("member_activate", null));
            var callback = ReadRenewalCode(accepted, peerForm, peerVerifier);
            var confirmed = retained with { Confirmation = "confirmed", AccessUntilRevoked = true };
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(owner)).Received));
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            var issued = await ReadWebIssueAsync(app, confirmed, peerAssignment, ct, callback);
            await AssertPilotGrantRecipientAsync(db, fixture, issued, peer.Id, ct);

            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync());
            Assert.Equal(1, await db.Grants.CountAsync());
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync());
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync());
            Assert.False(await db.Sessions.AnyAsync());
            AssertNoClusterCalls(app);
        }, dcr: false);

    [Fact]
    public Task PilotWebBothEmployeesConfirmTheirOriginalPages() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            var fixture = await PreparePilotWebAsync(start, ct);
            await using var app = await start(pilot: settings => SetPilot(settings,
                fixture.Space.OrganizationId!.Value, fixture.Space.SpaceId, fixture.Server, fixture.Revision));
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var peer = await SignInAsync(app, "peer");
            using var employeeBrowser = ConsentBrowser(app, employee);
            using var peerBrowser = ConsentBrowser(app, peer);
            var (first, second, firstForm, peerForm, firstVerifier, peerVerifier, peerAssignment) =
                await OpenBothPilotConfirmationsAsync(fixture, owner, employee, peer, employeeBrowser, peerBrowser);

            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync(ct));
            await NoCredentialsAsync(db);

            // Both original pages were read before the first employee submits.
            using var acceptedFirst = await PostConsentAsync(employeeBrowser, firstForm.Submit("member_activate", null));
            var firstCallback = ReadRenewalCode(acceptedFirst, firstForm, firstVerifier);
            var confirmedFirst = first with { Confirmation = "confirmed", AccessUntilRevoked = true };

            Assert.Equal(confirmedFirst, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            Assert.Equal(second, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            var approvals = (await ReadRequestsAsync(owner)).Received;
            Assert.Equal(2, approvals.Length);
            Assert.Contains(confirmedFirst, approvals);
            Assert.Contains(second, approvals);
            var firstIssue = await ReadWebIssueAsync(app, confirmedFirst, fixture.Assignment, ct, firstCallback);
            await AssertPilotGrantRecipientAsync(db, fixture, firstIssue, employee.Id, ct);
            var firstInput = await ReadLiveRenewalInputAsync(app, firstCallback.Value,
                OpenIddictConstants.TokenTypeIdentifiers.Private.AuthorizationCode, employee.Id);

            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync(ct));
            Assert.Equal(1, await db.Grants.CountAsync(ct));
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync(ct));
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync(ct));
            Assert.False(await db.Sessions.AnyAsync(ct));

            // The second employee uses the original form and browser session.
            using var acceptedPeer = await PostConsentAsync(peerBrowser, peerForm.Submit("member_activate", null));
            var peerCallback = ReadRenewalCode(acceptedPeer, peerForm, peerVerifier);
            var confirmedPeer = second with { Confirmation = "confirmed", AccessUntilRevoked = true };

            Assert.Equal(confirmedFirst, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            Assert.Equal(confirmedPeer, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            approvals = (await ReadRequestsAsync(owner)).Received;
            Assert.Equal(2, approvals.Length);
            Assert.Contains(confirmedFirst, approvals);
            Assert.Contains(confirmedPeer, approvals);
            Assert.Equal(fixture.Publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);

            Assert.Equal(firstIssue, await ReadWebIssueAsync(app, confirmedFirst, fixture.Assignment, ct, firstCallback));
            Assert.Equal(firstInput, await ReadLiveRenewalInputAsync(app, firstCallback.Value,
                OpenIddictConstants.TokenTypeIdentifiers.Private.AuthorizationCode, employee.Id));
            var peerIssue = await ReadWebIssueAsync(app, confirmedPeer, peerAssignment, ct, peerCallback);
            var peerInput = await ReadLiveRenewalInputAsync(app, peerCallback.Value,
                OpenIddictConstants.TokenTypeIdentifiers.Private.AuthorizationCode, peer.Id);
            await AssertPilotGrantRecipientAsync(db, fixture, firstIssue, employee.Id, ct);
            await AssertPilotGrantRecipientAsync(db, fixture, peerIssue, peer.Id, ct);
            Assert.NotEqual(firstIssue.Activation, peerIssue.Activation);
            Assert.NotEqual(firstIssue.Grant, peerIssue.Grant);
            Assert.NotEqual(firstInput.AuthorizationId, peerInput.AuthorizationId);
            Assert.NotEqual(firstInput.TokenId, peerInput.TokenId);
            var applications = await db.Set<MemberServiceRequest>()
                .Where(r => r.Id == first.Id || r.Id == second.Id)
                .Select(r => r.ApplicationId).Distinct().ToArrayAsync(ct);
            var application = Assert.Single(applications);
            var authorizationApplications = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
                .Where(a => a.Id == firstInput.AuthorizationId || a.Id == peerInput.AuthorizationId)
                .Select(a => a.Application!.Id).ToArrayAsync(ct);
            Assert.Equal(2, authorizationApplications.Length);
            Assert.All(authorizationApplications, id => Assert.Equal(application, id));
            Assert.Equal(2, await db.Set<MemberActivation>().CountAsync(ct));
            Assert.Equal(2, await db.Grants.CountAsync(ct));
            Assert.Equal(2, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync(ct));
            Assert.Equal(2, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync(ct));
            Assert.False(await db.Sessions.AnyAsync(ct));
            AssertNoClusterCalls(app);
        }, dcr: false);

    private static async Task AssertPilotGrantRecipientAsync(KoratDbContext db, PilotWebSetup fixture,
        WebIssue issue, Guid employee, CancellationToken ct)
    {
        var space = fixture.Space.SpaceId;
        var consumer = SpaceMcpConsumerIdentity.DeriveOAuth(ConsentClientId, new(employee), new(space));
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == issue.Grant, ct);
        Assert.Equal((space, fixture.Server, consumer.Value), (grant.SpaceId, grant.McpServerId, grant.ConsumerId));
    }

    private static async Task<(RequestRow First, RequestRow Peer, PageForm FirstForm, PageForm PeerForm,
        string FirstVerifier, string PeerVerifier, Guid PeerAssignment)> OpenBothPilotConfirmationsAsync(
        PilotWebSetup fixture, Account owner, Account employee, Account peer,
        HttpClient employeeBrowser, HttpClient peerBrowser)
    {
        Assert.NotEqual(employee.Id, peer.Id);
        Assert.NotEqual(fixture.Publication, fixture.PeerPublication);
        Assert.Equal(fixture.Publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
        Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
        var assignments = Assert.Single((await ReadServicesAsync(owner)).Managed).Members;
        var peerAssignment = Assert.Single(assignments, member => member.AccountId == peer.Id).AssignmentId;
        Assert.NotEqual(fixture.Assignment, peerAssignment);

        var first = await RequestRenewalApprovalAsync(employeeBrowser, owner, employee,
            fixture.Publication, offline: false);
        var second = await RequestRenewalApprovalAsync(peerBrowser, owner, peer,
            fixture.PeerPublication, offline: false);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("returnToApp", first.Confirmation);
        Assert.Equal("returnToApp", second.Confirmation);

        var firstAttempt = BeginRenewalAuthorization(first.Resource, first.OfflineAccess);
        var peerAttempt = BeginRenewalAuthorization(second.Resource, second.OfflineAccess);
        var firstPage = await ReadReturnPageAsync(employeeBrowser, firstAttempt.Url);
        var peerPage = await ReadReturnPageAsync(peerBrowser, peerAttempt.Url);
        AssertReturnRow(firstPage, first, "Approved. Ready to connect.", canActivate: true);
        AssertRequestIdAbsent(firstPage, second.Id);
        AssertReturnRow(peerPage, second, "Approved. Ready to connect.", canActivate: true);
        AssertRequestIdAbsent(peerPage, first.Id);
        var firstForm = ParseConfirmationForms(firstPage).Activate;
        var peerForm = ParseConfirmationForms(peerPage).Activate;
        var approvals = (await ReadRequestsAsync(owner)).Received;
        Assert.Equal(2, approvals.Length);
        Assert.Contains(first, approvals);
        Assert.Contains(second, approvals);

        return (first, second, firstForm, peerForm, firstAttempt.Verifier, peerAttempt.Verifier, peerAssignment);
    }
}
