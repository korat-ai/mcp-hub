using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConfirmationActor_PersistsPlanOnceAcrossReplayAndReactivation() =>
        WithConfirmationActorAsync(async (app, cluster, probe) =>
        {
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var form = await ConfirmationFormAsync(browser, ConsentUrl());
            var other = await ConfirmationFormAsync(browser, ConsentUrl());
            Assert.Empty(probe.Calls);
            var fields = form.Submit("member_activate", null);
            using var issued = await PostConsentAsync(browser, fields);
            AssertConsentCallback(issued, fields["state"]);
            var call = Assert.Single(probe.Calls);
            var code = ConfirmationActorCode(issued);
            await AssertConfirmationActorCommittedAsync(app, approval, code, call);

            using (var replay = await PostConsentAsync(browser, fields))
                AssertConfirmationActorDenied(replay);
            var grain = cluster.GetGrain<IMemberConfirmationGrain>(approval.Id);
            var priorActivation = probe.Calls.Last().SiloActivation;
            await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
            var callsBeforeReload = probe.Calls.Count;
            Assert.Null(await grain.PrepareAsync(call.Choice, CancellationToken.None));
            var reloaded = Assert.Single(probe.Calls.Skip(callsBeforeReload));
            Assert.Equal(approval.Id, reloaded.Key);
            Assert.Equal(call.Choice, reloaded.Choice);
            Assert.NotEqual(priorActivation, reloaded.SiloActivation);
            Assert.Null(reloaded.Plan);

            using var stale = await PostConsentAsync(browser, other.Submit("member_activate", null));
            AssertConfirmationActorDenied(stale);
            Assert.All(probe.Calls.Skip(1), observed => Assert.Null(observed.Plan));
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, ConsentUrl()));
            await AssertConfirmationActorCommittedAsync(app, approval, code, call);
        });

    [Fact]
    public Task ConfirmationActor_OnlyTheApprovedEmployeeAndApplicationCanPrepare() =>
        WithConfirmationActorAsync(async (app, cluster, probe) =>
        {
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            await using var db = Database(app);
            var row = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var choice = new MemberConfirmation(approval.Id, approval.Version, Guid.NewGuid(),
                row.EmployeeId, row.EmployeeLoginId, row.PublicationId, row.ApplicationId,
                row.ApplicationVersion, row.ClientId, row.Resource, row.RedirectDigest, row.OfflineAccess,
                now.AddMinutes(1));
            var grain = cluster.GetGrain<IMemberConfirmationGrain>(approval.Id);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Assert.NotNull(await grain.PrepareAsync(choice, budget.Token));
            MemberConfirmation[] changed =
            [
                choice with { ApprovedVersion = Guid.NewGuid() }, choice with { AccountId = row.OwnerId },
                choice with { LoginId = row.OwnerLoginId }, choice with { PublicationId = Guid.NewGuid() },
                choice with { ApplicationId = "other" }, choice with { ApplicationVersion = "other" },
                choice with { ClientId = "other" }, choice with { Resource = "https://other.example.test/mcp" },
                choice with { RedirectDigest = new string('0', 64) },
                choice with { OfflineAccess = !row.OfflineAccess }, choice with { ExpiresAt = now }
            ];
            foreach (var different in changed) Assert.Null(await grain.PrepareAsync(different, budget.Token));
            var other = cluster.GetGrain<IMemberConfirmationGrain>(Guid.NewGuid());
            Assert.Null(await other.PrepareAsync(choice, budget.Token));
            Assert.NotNull(await grain.PrepareAsync(choice, budget.Token));
            Assert.Single(probe.Calls.Where(c => c.Key == approval.Id).Select(c => c.SiloActivation).Distinct());
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 2);
        });

    [Fact]
    public Task ConfirmationActor_TwoFreshAttemptsIssueOnlyOneCode()
    {
        var gate = new ConfirmationPlanGate(2);
        return WithConfirmationActorAsync(async (app, _, probe) =>
        {
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var a = ConsentBrowser(app, employee);
            using var b = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, a);
            var one = await ConfirmationFormAsync(a, ConsentUrl());
            var two = await ConfirmationFormAsync(b, ConsentUrl());
            Assert.Empty(probe.Calls);
            Assert.NotEqual(one.Hidden["state"], two.Hidden["state"]);
            Assert.NotEqual(one.Hidden["code_challenge"], two.Hidden["code_challenge"]);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var left = PostConsentAsync(a, one.Submit("member_activate", null));
            var right = PostConsentAsync(b, two.Submit("member_activate", null));
            ConfirmationActorCall[] calls;
            try
            {
                await gate.Reached.WaitAsync(deadline.Token);
                Assert.Equal(2, gate.Arrivals);
                calls = probe.Calls.ToArray();
                Assert.Equal(2, calls.Length);
                Assert.All(calls, call => AssertConfirmationActorPlan(approval, call));
                Assert.Equal(calls[0].SiloActivation, calls[1].SiloActivation);
                Assert.NotEqual(calls[0].Choice.AttemptId, calls[1].Choice.AttemptId);
                Assert.NotEqual(calls[0].Plan!.DecisionRevision, calls[1].Plan!.DecisionRevision);
                Assert.NotEqual(calls[0].Plan!.ActivationId, calls[1].Plan!.ActivationId);
                await using var before = Database(app);
                await AssertReturnWritesAsync(before, decisions: 1, requestEvents: 2);
                Assert.False(await before.Set<MemberActivation>().AnyAsync());
            }
            finally { gate.Release(); }

            using var resultA = await left.WaitAsync(deadline.Token);
            using var resultB = await right.WaitAsync(deadline.Token);
            var results = new[] { resultA, resultB };
            var winner = Assert.Single(results, r => r.StatusCode == Redirect);
            AssertConfirmationActorDenied(Assert.Single(results, r => r != winner));
            var winningForm = winner == resultA ? one : two;
            AssertConsentCallback(winner, winningForm.Hidden["state"]);
            await using var db = Database(app);
            var activation = await db.Set<MemberActivation>().SingleAsync();
            var committed = Assert.Single(calls, c => c.Plan!.ActivationId == activation.Id);
            var rejected = Assert.Single(calls, c => c != committed);
            var proof = await db.Set<MemberConsentProof>().SingleAsync(p => p.AttemptId == committed.Choice.AttemptId);
            Assert.Equal(MemberConsentWorkflow.ChallengeDigest(approval.EmployeeId, committed.Choice.ApplicationId,
                winningForm.Hidden["code_challenge"]), proof.ChallengeDigest);
            Assert.False(await db.Set<MemberConsentDecision>().AnyAsync(d => d.AttemptId == rejected.Choice.AttemptId));
            Assert.False(await db.Set<MemberConsentProof>().AnyAsync(p => p.AttemptId == rejected.Choice.AttemptId));
            Assert.Equal(2, probe.Calls.Count);
            await AssertConfirmationActorCommittedAsync(app, approval, ConfirmationActorCode(winner), committed);
        }, gate);
    }

    [Fact]
    public Task ConfirmationActor_RevocationBetweenPlanAndWriteBlocksIssuance()
    {
        var gate = new ConfirmationPlanGate(1);
        return WithConfirmationActorAsync(async (app, _, probe) =>
        {
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var form = await ConfirmationFormAsync(browser, ConsentUrl());
            Assert.Empty(probe.Calls);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var confirmation = PostConsentAsync(browser, form.Submit("member_activate", null));
            try
            {
                await gate.Reached.WaitAsync(deadline.Token);
                var call = Assert.Single(probe.Calls);
                AssertConfirmationActorPlan(approval, call);
                Assert.False(confirmation.IsCompleted);
                await using var before = Database(app);
                Assert.False(await before.Set<MemberActivation>().AnyAsync());
                await AssertReturnWritesAsync(before, decisions: 1, requestEvents: 2);
                Assert.Equal(NoContent, await ActOnRequestAsync(owner, approval, "revoke").WaitAsync(deadline.Token));
                Assert.Equal("withdrawn", (await before.Set<MemberServiceRequest>().AsNoTracking().SingleAsync()).Status);
            }
            finally { gate.Release(); }

            using var denied = await confirmation.WaitAsync(deadline.Token);
            AssertConfirmationActorDenied(denied);
            Assert.Equal(1, gate.Arrivals);
            Assert.Single(probe.Calls);
            await using var db = Database(app);
            await AssertReturnWritesAsync(db, decisions: 1, requestEvents: 3);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.Equal(1, await db.Set<MemberConsentProof>().CountAsync());
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivation));
            Assert.Equal("withdrawn", (await db.Set<MemberServiceRequest>().SingleAsync()).Status);
        }, gate);
    }

    private static string ConfirmationActorCode(HttpResponseMessage response) =>
        QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].ToString();

    private static void AssertConfirmationActorDenied(HttpResponseMessage response)
    {
        Assert.Equal(Conflict, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    private static MemberConfirmationPlan AssertConfirmationActorPlan(RequestRow approval, ConfirmationActorCall call)
    {
        Assert.Equal(approval.Id, call.Key);
        Assert.Equal(approval.Id, call.Choice.RequestId);
        Assert.Equal(approval.Version, call.Choice.ApprovedVersion);
        Assert.Equal(approval.EmployeeId, call.Choice.AccountId);
        var plan = Assert.IsType<MemberConfirmationPlan>(call.Plan);
        Assert.Equal(approval.Id, plan.RequestId);
        Assert.Equal(approval.Version, plan.ApprovedVersion);
        Assert.Equal(call.Choice.AttemptId, plan.AttemptId);
        Assert.NotEqual(Guid.Empty, plan.AttemptId);
        Assert.NotEqual(Guid.Empty, plan.DecisionRevision);
        Assert.NotEqual(Guid.Empty, plan.ActivationId);
        return plan;
    }

    private static async Task AssertConfirmationActorCommittedAsync(WebApplication app, RequestRow approval,
        string code, ConfirmationActorCall call)
    {
        var plan = AssertConfirmationActorPlan(approval, call);
        await AssertConfirmationCommittedAsync(app.Services, approval, code);
        await using var db = Database(app);
        var request = await db.Set<MemberServiceRequest>().SingleAsync();
        var activation = await db.Set<MemberActivation>().SingleAsync();
        var receipt = await db.Set<MemberConsentDecision>().SingleAsync(d => d.AttemptId == plan.AttemptId);
        Assert.Equal(request.ConsentRevision, plan.RequestConsentRevision);
        Assert.Equal(plan.ActivationId, activation.Id);
        Assert.Equal(plan.DecisionRevision, activation.ConsentRevision);
        Assert.Equal(plan.DecisionRevision, receipt.Revision);
        var activationAudit = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberActivation);
        Assert.Equal(plan.ActivationId.ToString("N"), activationAudit.TargetId);
        var decisionAudit = await db.AuditEvents.SingleAsync(e => e.Action == AuditActions.MemberConsentDecision &&
            e.TargetId == plan.DecisionRevision.ToString("N"));
        Assert.Equal(approval.EmployeeId.ToString("N"), decisionAudit.ActorId);
    }
}
