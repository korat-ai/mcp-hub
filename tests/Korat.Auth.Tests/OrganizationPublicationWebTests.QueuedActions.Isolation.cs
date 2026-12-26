using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task QueuedActionAnotherEmployeeAppAndOrganizationProgressWhileAnnaWaits() =>
        WithQueuedEmployeesAsync(async (first, colleague, otherApp, otherOrg) =>
        {
            await WithQueuedConnectionAsync(first, async (source, queue) =>
            {
                var ticket = await QueuedTicketAsync(source);
                var second = QueuedOffer(ticket, 102);
                await queue.WhileHeldAsync(source, QueuedOffer(ticket, 101), second, async () =>
                {
                    var card = source.Card;
                    var current = await ReviewActionPolicyAsync(card, card.WriterServices, ct: source.Token);
                    await SaveActionPolicyAsync(card, card.WriterServices,
                        new(current.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []), ct: source.Token);
                    AssertReaderWithheld(await source.SelectAsync());

                    foreach (var peer in new[] { colleague, otherApp, otherOrg })
                    {
                        await WithQueuedConnectionAsync(peer, async (independent, reads) =>
                        {
                            var selected = await QueuedTicketAsync(independent);
                            Assert.Equal(ticket.Name, selected.Name);
                            Assert.NotEqual(ticket.Admission.Pin.GrantId, selected.Admission.Pin.GrantId);
                            Assert.Equal(peer == otherOrg, ticket.Scope.Organization != selected.Scope.Organization);
                            // The same numeric ID on every connection must remain independent too.
                            await ReadFreshAsync(independent, reads, 102);
                            reads.AssertReceived(independent, 102);
                        });
                    }
                });
                await queue.ReplyAsync(101, allowed: false);
                await queue.ReplyAsync(102, allowed: false);
                queue.AssertReceived(source, 101);
                await AssertNeverStartedAsync(source, second);
            });
        });

    private static Task WithQueuedEmployeesAsync(
        Func<EmployeeListCard, EmployeeListCard, EmployeeListCard, EmployeeListCard, Task> run,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? workerObserver = null) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var issuer = await start(true);
            await using var worker = await start(true, observer: workerObserver);
            await using var db = Database(issuer);
            const string app = "synthetic-other-editor";
            await RegisterConsentClientAsync(issuer, app);
            using var reviewer = await SignInAsync(issuer, "reviewer");
            using var anna = await SignInAsync(issuer, "employee");
            using var boris = await SignInAsync(issuer, "second-employee");
            var known = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var north = await SignInAsync(issuer, "owner");
            var northSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));
            known.Add(northSession);
            using var south = await SignInAsync(issuer, "other-owner");
            var southSession = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(known));

            async Task<EmployeeListCard> Activate(Account employee, Account owner, Guid session, Guid service,
                string client = ConsentClientId)
            {
                var seed = await ActivateActionPolicyAsync(issuer, db, clock, employee, owner, session, service, client,
                    approve: request => ApproveEnrolledActionRequestAsync(issuer.Services, owner, request));
                return seed with { ReaderServices = worker.Services };
            }

            var space = await EnableAsync(north, "North");
            var review = await InviteAsync(north, space, reviewer);
            var a = await InviteAsync(north, space, anna);
            var b = await InviteAsync(north, space, boris);
            var server = await AddSourceAsync(issuer, space.SpaceId);
            var publication = await PublishForRenewalAsync(north, reviewer, review, a, server.Id.Value);
            var first = await Activate(anna, north, northSession, publication);
            var colleague = await Activate(boris, north, northSession,
                await PublishForRenewalAsync(north, reviewer, review, b, server.Id.Value));
            var otherApp = await Activate(anna, north, northSession, publication, app);
            var otherOrg = await Activate(anna, south, southSession, await PrepareEmployeeGrantPublicationAsync(
                issuer, south, reviewer, anna, await EnableAsync(south, "South")));
            Assert.Equal(first.Scope.Pin.ServerId, colleague.Scope.Pin.ServerId);
            Assert.Equal(first.Scope.Pin.ClientId, colleague.Scope.Pin.ClientId);
            Assert.NotEqual(first.Scope.Pin.AccountId, colleague.Scope.Pin.AccountId);
            Assert.Equal(first.Scope.Pin.ServerId, otherApp.Scope.Pin.ServerId);
            Assert.Equal(first.Scope.Pin.AccountId, otherApp.Scope.Pin.AccountId);
            Assert.NotEqual(first.Scope.Pin.ApplicationId, otherApp.Scope.Pin.ApplicationId);
            Assert.Equal(first.Scope.Pin.AccountId, otherOrg.Scope.Pin.AccountId);
            Assert.Equal(first.Scope.Pin.ClientId, otherOrg.Scope.Pin.ClientId);

            await run(first, colleague, otherApp, otherOrg);
            AssertNoClusterCalls(issuer);
            AssertNoClusterCalls(worker);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);

    [Fact]
    public Task QueuedActionAReplacementGrantCannotInheritTheWithdrawnQueue() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var issuer = await start(true);
            await using var worker = await start(true);
            await using var db = Database(issuer);
            var existing = await db.AuthSessions.Select(s => s.Id).ToListAsync();
            using var owner = await SignInAsync(issuer, "owner");
            var session = Assert.Single((await db.AuthSessions.Select(s => s.Id).ToListAsync()).Except(existing));
            using var reviewer = await SignInAsync(issuer, "reviewer");
            using var anna = await SignInAsync(issuer, "employee");
            var publication = await PrepareEmployeeGrantPublicationAsync(issuer, owner, reviewer, anna,
                await EnableAsync(owner));
            async Task<EmployeeListCard> Approve()
            {
                var seed = await ActivateActionPolicyAsync(issuer, db, clock, anna, owner, session, publication,
                    approve: request => ApproveEnrolledActionRequestAsync(issuer.Services, owner, request));
                return seed with { ReaderServices = worker.Services };
            }

            var first = await Approve();
            await WithQueuedConnectionAsync(first, async (source, queue) =>
            {
                var ticket = await QueuedTicketAsync(source);
                var second = QueuedOffer(ticket, 102);
                await queue.WhileHeldAsync(source, QueuedOffer(ticket, 101), second, async () =>
                {
                    await first.Withdraw().WaitAsync(source.Token);
                    await source.ExpectWorkerClosedAsync();
                }, stop: true);
                await AssertNeverStartedAsync(source, second);
                var replacement = await Approve();
                Assert.Equal(first.Scope.Consumer, replacement.Scope.Consumer);
                Assert.NotEqual(first.Scope.Pin.ActivationId, replacement.Scope.Pin.ActivationId);
                Assert.NotEqual(first.Scope.Pin.GrantId, replacement.Scope.Pin.GrantId);
                await WithQueuedConnectionAsync(replacement, async (fresh, reopened) =>
                {
                    AssertReaderWithheld(await fresh.RecheckAsync(ticket));
                    Assert.Equal(FrameForwardOutcome.GrantUnavailable, await reopened.ForwardAsync(second));
                    await ReadFreshAsync(fresh, reopened, 102);
                    reopened.AssertReceived(fresh, 102);
                });
                queue.AssertReceived(source, 101);
            });
            AssertNoClusterCalls(issuer);
            AssertNoClusterCalls(worker);
        }, dcr: false, memberHttpCoverage: true, configureStartup: EnrolledActionSettings);
}
