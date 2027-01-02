using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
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

            Assert.NotEqual(employee.Id, peer.Id);
            Assert.NotEqual(fixture.Publication, fixture.PeerPublication);
            Assert.Equal(fixture.Publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            var assignments = Assert.Single((await ReadServicesAsync(owner)).Managed).Members;
            var peerAssignment = Assert.Single(assignments, member => member.AccountId == peer.Id).AssignmentId;
            Assert.NotEqual(fixture.Assignment, peerAssignment);

            var removed = await RequestRenewalApprovalAsync(employeeBrowser, owner, employee,
                fixture.Publication, offline: false);
            var retained = await RequestRenewalApprovalAsync(peerBrowser, owner, peer,
                fixture.PeerPublication, offline: false);
            Assert.NotEqual(removed.Id, retained.Id);
            Assert.Equal("returnToApp", removed.Confirmation);
            Assert.Equal("returnToApp", retained.Confirmation);

            var firstAttempt = BeginRenewalAuthorization(removed.Resource, removed.OfflineAccess);
            var peerAttempt = BeginRenewalAuthorization(retained.Resource, retained.OfflineAccess);
            var firstPage = await ReadReturnPageAsync(employeeBrowser, firstAttempt.Url);
            var peerPage = await ReadReturnPageAsync(peerBrowser, peerAttempt.Url);
            AssertReturnRow(firstPage, removed, "Approved. Ready to connect.", canActivate: true);
            AssertRequestIdAbsent(firstPage, retained.Id);
            AssertReturnRow(peerPage, retained, "Approved. Ready to connect.", canActivate: true);
            AssertRequestIdAbsent(peerPage, removed.Id);
            var firstForm = ParseConfirmationForms(firstPage).Activate;
            var peerForm = ParseConfirmationForms(peerPage).Activate;
            var approvals = (await ReadRequestsAsync(owner)).Received;
            Assert.Equal(2, approvals.Length);
            Assert.Contains(removed, approvals);
            Assert.Contains(retained, approvals);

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
            var callback = ReadRenewalCode(accepted, peerForm, peerAttempt.Verifier);
            var confirmed = retained with { Confirmation = "confirmed" };
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(peer)).Sent));
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(owner)).Received));
            Assert.Empty((await ReadRequestsAsync(employee)).Sent);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            await ReadWebIssueAsync(app, confirmed, peerAssignment, ct, callback);

            Assert.Equal(1, await db.Set<MemberActivation>().CountAsync());
            Assert.Equal(1, await db.Grants.CountAsync());
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync());
            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync());
            Assert.False(await db.Sessions.AnyAsync());
            AssertNoClusterCalls(app);
        }, dcr: false);
}
