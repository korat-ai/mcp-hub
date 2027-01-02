using System.Collections.Concurrent;
using System.Net.Http.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            var fixture = await PreparePilotWebAsync(start, ct);
            void Configure(IConfiguration settings) => SetPilot(settings, fixture.Space.OrganizationId!.Value,
                fixture.Space.SpaceId, fixture.Server, fixture.Revision);

            // Count receipts at the HTTPS listeners. Do not record form contents or redirect URLs.
            var receipts = new ConcurrentQueue<(int Port, string Method)>();
            void Observe(WebApplication app) => app.Use(async (context, next) =>
            {
                if (context.Request.Path == ConsentEndpoint)
                    receipts.Enqueue((context.Connection.LocalPort, context.Request.Method));
                await next(context);
            });
            await using var first = await start(beforeEntry: Observe, pilot: Configure);
            await using var survivor = await start(beforeEntry: Observe, pilot: Configure);
            var listener = survivor.Services.GetRequiredService<PilotWebListener>();
            using var owner = await SignInAsync(survivor, "owner");
            using var signedIn = await SignInAsync(first, "employee");
            // Keep the same synthetic browser session for the API on the surviving host.
            // Consent forms below use their own antiforgery fields, never the API header.
            using var employee = signedIn with { Client = ConsentBrowser(survivor, signedIn) };
            employee.Client.DefaultRequestHeaders.Add(CsrfHeader, signedIn.Client.DefaultRequestHeaders.GetValues(CsrfHeader));
            using var peer = await SignInAsync(survivor, "peer");
            var members = Assert.Single((await ReadServicesAsync(owner)).Managed).Members;
            var other = Assert.Single(members, m => m.AccountId == peer.Id).AssignmentId;
            Assert.NotEqual(fixture.Assignment, other);

            async Task<(RequestRow Request, WebIssue Issue)> ConfirmAsync(Account member, Guid publication,
                Guid assignment, WebApplication show, WebApplication submit, bool stopAfterGet = false)
            {
                var from = listener.Port(show);
                var to = listener.Port(submit);
                Assert.NotEqual(from, to);
                Assert.Equal(publication, Assert.Single((await ReadServicesAsync(member)).Catalog).Id);
                using var page = ConsentBrowser(show, member);
                using var send = ConsentBrowser(submit, member);
                var approval = await RequestRenewalApprovalAsync(page, owner, member, publication, offline: true);
                Assert.Equal("returnToApp", approval.Confirmation);
                Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == approval.Id));
                await using (var check = Database(submit))
                    Assert.False(await check.Set<MemberActivation>().AnyAsync(a => a.RequestId == approval.Id, ct));

                var (url, verifier) = BeginRenewalAuthorization(approval.Resource, approval.OfflineAccess);
                var form = await ConfirmationFormAsync(page, url);
                if (stopAfterGet)
                {
                    await show.StopAsync(ct);
                    Assert.True(show.Lifetime.ApplicationStopped.IsCancellationRequested);
                }
                using var response = await PostConsentAsync(send, form.Submit("member_activate", null));
                var code = ReadRenewalCode(response, form, verifier);
                Assert.Equal(new[] { (from, "GET"), (from, "POST"), (from, "GET"), (to, "POST") }, receipts.ToArray());
                receipts.Clear();
                var confirmed = approval with { Confirmation = "confirmed", AccessUntilRevoked = true };
                Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(member)).Sent, r => r.Id == approval.Id));
                Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(owner)).Received, r => r.Id == approval.Id));
                return (confirmed, await ReadWebIssueAsync(survivor, confirmed, assignment, ct, code));
            }

            var colleague = await ConfirmAsync(peer, fixture.PeerPublication, other, survivor, first);
            var original = await ConfirmAsync(employee, fixture.Publication, fixture.Assignment, first, survivor,
                stopAfterGet: true);
            AssertNoClusterCalls(first);
            await using var replacement = await start(beforeEntry: Observe, pilot: Configure);
            using var manager = owner with { Client = ConsentBrowser(replacement, owner) };
            using var reader = employee with { Client = ConsentBrowser(replacement, employee) };
            Assert.Equal(original.Request, Assert.Single((await ReadRequestsAsync(reader)).Sent));
            Assert.Equal(original.Request, Assert.Single((await ReadRequestsAsync(manager)).Received,
                r => r.EmployeeId == employee.Id));
            Assert.Equal(original.Issue, await ReadWebIssueAsync(replacement, original.Request, fixture.Assignment, ct));

            async Task CheckPeerAsync()
            {
                Assert.Equal(fixture.PeerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
                Assert.Equal(colleague.Request, Assert.Single((await ReadRequestsAsync(peer)).Sent));
                Assert.Equal(colleague.Issue, await ReadWebIssueAsync(replacement, colleague.Request, other, ct));
            }

            await CloseRegisteredAssignmentAsync(owner, fixture.Assignment);
            Assert.Empty((await ReadServicesAsync(reader)).Catalog);
            var overview = await reader.Client.GetFromJsonAsync<SharingOverview>(Sharing, ct);
            Assert.NotNull(overview);
            Assert.Equal(employee.Id, overview.AccountId);
            Assert.Equal(employee.PrivateSpaceId, Assert.Single(overview.OwnedSpaces).SpaceId);
            await AssertWebPendingAsync(replacement, original.Issue, fixture.Assignment, ct);
            var waiting = await ReadPilotRemovalAsync(manager, fixture);
            Assert.Equal(("pending", null), (waiting.Summary.Status, waiting.Summary.CompletedAt));
            Assert.Equal("pending", Assert.Single(waiting.Items).Status);
            await CheckPeerAsync();

            using var reviewer = await SignInAsync(replacement, "reviewer");
            var nextAssignment = await InviteAsync(owner, fixture.Space, employee);
            Assert.NotEqual(fixture.Assignment, nextAssignment);
            Assert.Empty((await ReadServicesAsync(reader)).Catalog);
            await WithdrawStaleAsync(owner, fixture.Publication);
            var nextPublication = await PublishForRenewalAsync(owner, reviewer, fixture.Review, nextAssignment, fixture.Server);
            Assert.NotEqual(fixture.Publication, nextPublication);
            var fresh = await ConfirmAsync(employee, nextPublication, nextAssignment, survivor, replacement);
            Assert.NotEqual(original.Request.Id, fresh.Request.Id);
            await AssertWebReplacedAsync(survivor, original.Issue, fresh.Issue, ct);
            await AssertWebPendingAsync(survivor, original.Issue, fixture.Assignment, ct);
            await CheckPeerAsync();

            // No recovery worker runs in this fixture. The old close is still awaiting completion.
            foreach (var view in new[] { owner, manager })
            {
                var history = await ReadPilotRemovalAsync(view, fixture);
                Assert.Equal(waiting.Summary, history.Summary);
                Assert.Equal(waiting.Items, history.Items);
            }
            AssertNoClusterCalls(survivor);
            AssertNoClusterCalls(replacement);
        }, dcr: false, useHttps: true);

    private sealed record WebIssue(Guid Activation, string Grant);

    private static async Task<WebIssue> ReadWebIssueAsync(WebApplication app, RequestRow request, Guid assignment,
        CancellationToken ct, RenewalCode? callback = null)
    {
        await using var db = Database(app);
        var stored = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == request.Id, ct);
        Assert.Equal((assignment, request.EmployeeId, request.PublicationId, request.Version),
            (stored.AssignmentId, stored.EmployeeId, stored.PublicationId, stored.Version));
        Assert.Equal("approved", stored.Status);

        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == request.Id, ct);
        Assert.NotEqual(Guid.Empty, activation.Id);
        Assert.Equal((assignment, request.EmployeeId, request.Version),
            (activation.AssignmentId, activation.AccountId, activation.ApprovedVersion));
        Assert.Null(activation.RevokedAt);

        if (callback is not null)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            var token = await tokens.FindByReferenceIdAsync(callback.Value, ct);
            Assert.NotNull(token);
            Assert.Equal(OpenIddictConstants.TokenTypeIdentifiers.Private.AuthorizationCode, await tokens.GetTypeAsync(token, ct));
            Assert.Equal(activation.AuthorizationId, await tokens.GetAuthorizationIdAsync(token, ct));
            Assert.Equal(request.EmployeeId.ToString("N"), await tokens.GetSubjectAsync(token, ct));
            Assert.Equal(stored.ApplicationId, await tokens.GetApplicationIdAsync(token, ct));
        }

        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.MemberActivationId == activation.Id, ct);
        Assert.Equal(activation.GrantId, grant.Id);
        Assert.Equal((stored.SpaceId, stored.ServerId), (grant.SpaceId, grant.McpServerId));
        Assert.Equal(GrantStatus.Active, grant.Status);
        Assert.Null(grant.RevokedAt);
        return new WebIssue(activation.Id, grant.Id);
    }

    private static async Task AssertWebPendingAsync(WebApplication app, WebIssue original, Guid assignment,
        CancellationToken ct)
    {
        await using var db = Database(app);
        Assert.NotNull(await ReadOwnerAssignmentCloseAsync(db, assignment));

        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Activation, ct);
        Assert.Equal(assignment, activation.AssignmentId);
        Assert.Equal(original.Grant, activation.GrantId);
        Assert.Null(activation.InvalidationCompletedAt);

        var organization = await db.Set<MemberServiceRequest>().AsNoTracking().Where(r => r.Id == activation.RequestId)
            .Select(r => r.OrganizationId).SingleAsync(ct);
        var queued = await db.Set<MemberInvalidationProgress>().AsNoTracking()
            .SingleAsync(p => p.ActivationId == original.Activation, ct);
        Assert.Equal(organization, queued.OrganizationId);
        Assert.Null(queued.ClaimId);
    }

    private static async Task AssertWebReplacedAsync(WebApplication app, WebIssue original, WebIssue fresh,
        CancellationToken ct)
    {
        Assert.NotEqual(original.Activation, fresh.Activation);
        Assert.NotEqual(original.Grant, fresh.Grant);

        await using var db = Database(app);
        var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == original.Activation, ct);
        Assert.NotNull(retired.RevokedAt);
        Assert.Equal("assignment_closed", retired.RevocationReason);

        var oldGrant = await db.Grants.AsNoTracking().SingleAsync(g => g.MemberActivationId == original.Activation, ct);
        Assert.Equal(retired.GrantId, oldGrant.Id);
        Assert.Equal(original.Grant, oldGrant.Id);
        Assert.Equal(GrantStatus.Revoked, oldGrant.Status);
        Assert.Equal(retired.RevokedAt, oldGrant.RevokedAt);

        var target = original.Activation.ToString("N");
        var revoked = await db.AuditEvents.AsNoTracking()
            .SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked && e.TargetId == target, ct);
        Assert.Equal("member_activation", revoked.TargetType);
    }
}
