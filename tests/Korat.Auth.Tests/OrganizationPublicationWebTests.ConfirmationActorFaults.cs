using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.EntityFrameworkCore.Models;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConfirmationActor_TimeoutAndMismatchedPlanCannotReachIssuerButFreshAttemptCan()
    {
        var plans = new List<MemberConfirmationPlan?>();
        return WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start(true);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);

            await using var before = Database(app);
            var request = await before.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await before.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            var proofs = await before.Set<MemberConsentProof>().CountAsync();
            var log = new ConsentLog();
            app.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);

            // Lose the first reply, deliver it on another attempt, then return
            // a plan for a different consent revision. Check outside the issuer,
            // which deliberately maps any exception in the command to conflict.
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var form = await ConfirmationFormAsync(browser, ConsentUrl());
                using var denied = await PostConsentAsync(browser, form.Submit("member_activate", null));
                Assert.Equal(Conflict, denied.StatusCode);
                Assert.Null(denied.Headers.Location);
                Assert.Equal(attempt, plans.Count);
                log.AssertOnlyIssuerWarning("confirmation", nameof(TimeoutException));
                Assert.False(log.Includes("Synthetic loss of confirmation decision."));
                var plan = Assert.IsType<MemberConfirmationPlan>(plans[^1]);
                Assert.Equal(request.Id, plan.RequestId);
                Assert.Equal(request.ConsentRevision, plan.RequestConsentRevision);
                if (attempt > 1) Assert.NotEqual(plans[0]!.AttemptId, plan.AttemptId);
                await using var read = Database(app);
                await AssertNoActivationAsync(read, request, head);
                Assert.Equal(proofs, await read.Set<MemberConsentProof>().CountAsync());
            }

            var fresh = await ConfirmationFormAsync(browser, ConsentUrl());
            using var issued = await PostConsentAsync(browser, fresh.Submit("member_activate", null));
            AssertConsentCallback(issued, fresh.Hidden["state"]);
            Assert.Equal(4, plans.Count);
            var code = QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["code"].ToString();
            await AssertConfirmationCommittedAsync(app.Services, approval, code);
            log.AssertOnlyIssuerWarning("confirmation", nameof(TimeoutException));
            AssertNoClusterCalls(app);
        }, configureServices: services => services.AddScoped<MemberConfirmationCommands>(sp =>
        {
            var factory = sp.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var decision = new MemberConfirmationDecision(factory, sp.GetRequiredService<TimeProvider>());
            return async (confirmation, ct) =>
            {
                var plan = await decision.PrepareAsync(confirmation, ct);
                plans.Add(plan);
                return plans.Count switch
                {
                    1 => throw new TimeoutException("Synthetic loss of confirmation decision."),
                    2 => plans[0],
                    3 when plan is not null => plan with { RequestConsentRevision = Guid.NewGuid() },
                    _ => plan
                };
            };
        }));
    }

    [Fact]
    public Task ConfirmationActor_ConsumedApprovalCannotProduceAnotherPlanAfterLostCommitAcknowledgement()
    {
        Func<Task<MemberConfirmationPlan?>>? readDecisionAgain = null;
        MemberConfirmationPlan? firstPlan = null;
        var observer = new IssuerCommitObserver("Unacknowledged");
        return WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start(true, observer: observer);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser);
            var first = await ConfirmationFormAsync(browser, ConsentUrl());
            var second = await ConfirmationFormAsync(browser, ConsentUrl());

            var fields = first.Submit("member_activate", null);
            using var denied = await PostConsentAsync(browser, fields);
            Assert.Equal(Conflict, denied.StatusCode);
            Assert.Null(denied.Headers.Location);
            Assert.Equal(1, observer.Commits);
            Assert.NotNull(firstPlan);
            Assert.NotNull(readDecisionAgain);
            Assert.Null(await readDecisionAgain());

            // Even a transport that returns the previous affirmative plan
            // cannot issue a second code, for either prepared browser form.
            foreach (var attempt in new[] { first, second })
            {
                using var replay = await PostConsentAsync(browser, attempt.Submit("member_activate", null));
                Assert.Equal(Conflict, replay.StatusCode);
                Assert.Null(replay.Headers.Location);
            }
            Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, ConsentUrl()));

            await using var db = Database(app);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            Assert.Equal(approval.Id, activation.RequestId);
            Assert.Equal(firstPlan.ActivationId, activation.Id);
            Assert.Equal(firstPlan.DecisionRevision, activation.ConsentRevision);
            Assert.Equal(2, await db.Set<MemberConsentDecision>().CountAsync());
            Assert.Equal(2, await db.Set<MemberConsentProof>().CountAsync());
            Assert.Single(await db.Grants.ToArrayAsync());
            Assert.Single(await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().ToArrayAsync());
            Assert.Single(await db.Set<OpenIddictEntityFrameworkCoreToken>().ToArrayAsync());
            Assert.Equal(1, observer.Commits);
            AssertNoClusterCalls(app);
        }, configureServices: services => services.AddScoped<MemberConfirmationCommands>(sp =>
        {
            var factory = sp.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var decision = new MemberConfirmationDecision(factory, sp.GetRequiredService<TimeProvider>());
            return async (confirmation, ct) =>
            {
                if (firstPlan is not null) return firstPlan;
                readDecisionAgain = () =>
                    decision.PrepareAsync(confirmation, CancellationToken.None);
                firstPlan = await decision.PrepareAsync(confirmation, ct);
                return firstPlan;
            };
        }));
    }
}
