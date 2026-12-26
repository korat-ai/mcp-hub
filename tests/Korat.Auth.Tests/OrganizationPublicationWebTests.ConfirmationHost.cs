using System.Text.RegularExpressions;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<RequestRow> ApproveConfirmationAsync(WebApplication app, Account owner,
        Account employee, HttpClient browser, string? url = null, bool restricted = false)
    {
        using var reviewer = await SignInAsync(app, "reviewer");
        var publication = await ShareForConsentAsync(app, owner, reviewer, employee, "North");
        await SubmitServiceRequestAsync(browser, url: url);
        var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
        Assert.Equal(publication, pending.PublicationId);
        if (restricted) await ApproveEnrolledActionRequestAsync(app.Services, owner, pending);
        else Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
        var approval = Assert.Single((await ReadRequestsAsync(employee)).Sent);
        Assert.Equal("approved", approval.Status);
        Assert.Equal(pending.Id, approval.Id);
        return approval;
    }

    private static async Task<PageForm> ConfirmationFormAsync(HttpClient browser, string url) =>
        (await ConfirmationFormsAsync(browser, url)).Activate;

    // Parse a single GET. Reloading the URL produces a different protected attempt.
    private static async Task<(PageForm Activate, PageForm Cancel)> ConfirmationFormsAsync(HttpClient browser, string url) =>
        ParseConfirmationForms(await ReadReturnPageAsync(browser, url));

    private static (PageForm Activate, PageForm Cancel) ParseConfirmationForms(string page)
    {
        var forms = Regex.Matches(page, @"<form\b.*?</form>", RegexOptions.Singleline).Select(m => m.Value).ToArray();
        string FindAction(string action)
        {
            var found = forms.Where(f => f.Contains($"value=\"{action}\"", StringComparison.Ordinal)).ToArray();
            Assert.True(found.Length == 1, $"Expected exactly one form for {action}.");
            return found[0];
        }
        var activation = FindAction("member_activate");
        Assert.True(OffersConsentAction(activation, "member_activate"),
            "The approval needs an enabled confirmation button in the returned form.");
        Assert.DoesNotContain("name=\"korat_space\"", activation);
        Assert.DoesNotContain("name=\"korat_publication\"", activation);
        var activate = ParseConsentForm(activation);
        var cancel = ParseConsentForm(FindAction("member_deny"));
        Assert.True(activate.Hidden.ContainsKey("korat_activation"));
        Assert.True(activate.Hidden.ContainsKey("korat_member_attempt"));
        Assert.False(cancel.Hidden.ContainsKey("korat_activation"));
        return (activate, cancel);
    }

    // Read through a new scope and a new database connection, including the actual
    // redirect code's store entry. The signing request's change tracker is not evidence.
    private static async Task AssertConfirmationCommittedAsync(IServiceProvider services, RequestRow approval, string code)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        var request = await db.Set<MemberServiceRequest>().SingleAsync();
        Assert.Equal(approval.Id, request.Id);
        Assert.Equal(approval.Version, request.Version);
        Assert.Equal("approved", request.Status);
        var activation = await db.Set<MemberActivation>().SingleAsync();
        Assert.Equal(approval.Id, activation.RequestId);
        Assert.Equal(approval.Version, activation.ApprovedVersion);
        Assert.Equal(approval.EmployeeId, activation.AccountId);
        Assert.Equal(request.AssignmentId, activation.AssignmentId);
        var receipts = await db.Set<MemberConsentDecision>().ToArrayAsync();
        Assert.Equal(2, receipts.Length);
        var original = Assert.Single(receipts, d => d.Revision == request.ConsentRevision);
        var fresh = Assert.Single(receipts, d => d.Revision == activation.ConsentRevision);
        Assert.True(fresh.Approved && fresh.RequestDigest != original.RequestDigest);
        var proofs = await db.Set<MemberConsentProof>().ToDictionaryAsync(p => p.AttemptId);
        Assert.Equal(2, proofs.Count);
        Assert.True(proofs[fresh.AttemptId].StateDigest != proofs[original.AttemptId].StateDigest);
        Assert.True(proofs[fresh.AttemptId].ChallengeDigest != proofs[original.AttemptId].ChallengeDigest);
        Assert.Equal(approval.PublicationId, fresh.PublicationId);
        Assert.Equal(approval.EmployeeId, fresh.AccountId);
        var grant = await db.Grants.SingleAsync();
        Assert.Equal(activation.GrantId, grant.Id);
        Assert.Equal(activation.Id, grant.MemberActivationId);
        Assert.Equal(request.ServerId, grant.McpServerId);
        Assert.Equal(request.SpaceId, grant.SpaceId);
        Assert.Equal(GrantStatus.Active, grant.Status);
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().SingleAsync();
        Assert.Equal(activation.AuthorizationId, authorization.Id);
        Assert.Equal(approval.EmployeeId.ToString("N"), authorization.Subject);
        Assert.Equal(Statuses.Valid, authorization.Status);
        var stored = await db.Set<OpenIddictEntityFrameworkCoreToken>().SingleAsync();
        Assert.Equal(authorization.Subject, stored.Subject);
        Assert.Equal(TokenTypeIdentifiers.Private.AuthorizationCode, stored.Type);
        Assert.Equal(Statuses.Valid, stored.Status);
        Assert.True(!string.IsNullOrEmpty(stored.Payload) && !string.IsNullOrEmpty(stored.ReferenceId));
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var token = await manager.FindByReferenceIdAsync(code);
        Assert.NotNull(token);
        Assert.Equal(stored.Id, await manager.GetIdAsync(token));
        Assert.Equal(authorization.Id, await manager.GetAuthorizationIdAsync(token));
        Assert.Equal(authorization.Subject, await manager.GetSubjectAsync(token));
        Assert.Equal(request.ApplicationId, await manager.GetApplicationIdAsync(token));
        Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberConsentDecision));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberActivation));
        Assert.False(await db.Sessions.AnyAsync());
        Assert.False(await db.AgentClients.AnyAsync());
    }
}
