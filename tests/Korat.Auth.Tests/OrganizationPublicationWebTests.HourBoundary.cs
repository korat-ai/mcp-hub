using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Microsoft.AspNetCore.Http.StatusCodes;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ConnectionWithoutRenewalNeedsANewDecisionAfterAnHourWhileAccessRemains() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            var routes = new RegisteredRunbookRoutes();
            await using var app = await start(cluster: routes.Cluster, pilot: ConfigureLiveTeams);
            using var client = CreateRenewalClient(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var anna = await SignInAsync(app, "employee");
            using var boris = await SignInAsync(app, "peer");
            using var annaBrowser = ConsentBrowser(app, anna);
            using var borisBrowser = ConsentBrowser(app, boris);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;

            var space = await EnableAsync(owner, "North");
            var server = await AddSourceAsync(app, space.SpaceId, name: "Runbooks");
            var source = new RunbookSource(server.Id, SyntheticRunbooks.Load()["result"]!);
            var repository = Assert.IsType<EfMetadataRepository>(app.Services.GetRequiredService<IMetadataRepository>());
            var review = await InviteAsync(owner, space, reviewer);
            var nextRpc = 100;

            // The work profile requests only korat:mcp. Boris explicitly agreed to renewal.
            var annaAssignment = await InviteAsync(owner, space, anna);
            var ordinary = await ConnectAsync(anna, annaBrowser, annaAssignment, offline: false);
            var renewable = await ConnectAsync(boris, borisBrowser, await InviteAsync(owner, space, boris), offline: true);
            Assert.False(ordinary.Tokens.HasRefresh);
            var started = clock.Now;
            await ReadAsync(ordinary, ordinary.Tokens.Access!);
            await ReadAsync(renewable, renewable.Tokens.Access!);

            clock.Now = started.AddHours(1).AddSeconds(-1);
            await ReadAsync(ordinary, ordinary.Tokens.Access!);
            await ReadAsync(renewable, renewable.Tokens.Access!);

            // Both credentials end at the hour, without another source read.
            clock.Now = started.AddHours(1);
            await RefuseAsync(ordinary, ordinary.Tokens.Access!);
            await RefuseAsync(renewable, renewable.Tokens.Access!);
            var renewed = await RotateRenewalAsync(client, renewable.Tokens.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            await ReadAsync(renewable, renewed.Access!);

            // Nobody removed Anna's access, but her one confirmation is spent.
            using var ownerLater = await SignInAsync(app, "owner");
            using var annaLater = await SignInAsync(app, "employee");
            using var annaReturns = ConsentBrowser(app, annaLater);
            await AssertEmployeeGrantInventoryAsync(ownerLater, clock, ordinary.Binding, renewable.Binding);
            var spent = await AssertUnchangedAsync();
            var same = await ReadReturnPageAsync(annaReturns, BeginRenewalAuthorization(AdmissionResource, offline: false).Url);
            AssertReturnRow(same, spent with { Status = "consumed" }, "This approval has already been used.");
            Assert.DoesNotContain("value=\"member_request\"", same);

            // Renewal is a different permission with its own request and decision. Neither
            // replaces the confirmation she already has. Only Anna can give that one up.
            var wider = await RequestRenewalApprovalAsync(annaReturns, ownerLater, annaLater, spent.PublicationId, offline: true);
            Assert.NotEqual(spent.Id, wider.Id);
            Assert.Equal("otherConfirmed", wider.Confirmation);
            Assert.DoesNotContain("value=\"member_activate\"", await ReadReturnPageAsync(annaReturns,
                BeginRenewalAuthorization(AdmissionResource, offline: true).Url));
            await AssertUnchangedAsync();
            Assert.Equal(NoContent, await ActOnRequestAsync(annaLater, spent, "withdraw"));
            var replacement = await OpenAsync(annaReturns, annaAssignment, wider);
            await ReadAsync(replacement, replacement.Tokens.Access!);
            await RefuseAsync(ordinary, ordinary.Tokens.Access!);
            await ReadAsync(renewable, renewed.Access!);

            // The next hour passes without another decision for either renewable connection.
            clock.Now = clock.Now.AddHours(1);
            var later = await RotateRenewalAsync(client, replacement.Tokens.Refresh!);
            AssertRenewalSuccess(later, offline: true);
            await ReadAsync(replacement, later.Access!);
            renewed = await RotateRenewalAsync(client, renewed.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);

            // Revoking Anna's new access stops its renewal at once. Boris keeps working.
            using var ownerRevokes = await SignInAsync(app, "owner");
            var latest = Assert.Single((await ReadRequestsAsync(ownerRevokes)).Received, row => row.Id == wider.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(ownerRevokes, latest, "revoke"));
            await RefuseAsync(replacement, later.Access!);
            AssertRenewalDenied(await RotateRenewalAsync(client, later.Refresh!));
            await ReadAsync(renewable, renewed.Access!);

            async Task<RequestRow> AssertUnchangedAsync()
            {
                var row = Assert.Single((await ReadRequestsAsync(annaLater)).Sent, r => r.Id == ordinary.Approval.Id);
                Assert.Equal(ordinary.Approval.Version, row.Version);
                Assert.Equal(("approved", "confirmed", false, true),
                    (row.Status, row.Confirmation, row.OfflineAccess, row.AccessUntilRevoked));
                await AssertRenewalGrantStatusAsync(app, ordinary.Binding.Key.ActivationId, GrantStatus.Active);
                return row;
            }

            async Task<Connection> ConnectAsync(Account employee, HttpClient browser, Guid assignment, bool offline)
            {
                var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, server.Id.Value);
                return await OpenAsync(browser, assignment,
                    await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline));
            }

            async Task<Connection> OpenAsync(HttpClient browser, Guid assignment, RequestRow approval)
            {
                var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
                AssertRenewalSuccess(tokens, approval.OfflineAccess);
                var binding = await ValidateRenewalMemberAsync(app, tokens.Access!, approval, approval.OfflineAccess);
                var principal = await AssertMemberEntryAsync(app, tokens.Access!, binding, owner.Id);
                var opening = await RegisteredOwnerRecoveryOpeningAsync(app, principal, clock,
                    () => CloseRegisteredAssignmentAsync(owner, assignment));
                var session = SessionId.New();
                var handle = await routes.OpenAsync(client, "/mcp", tokens.Access!, principal, async id =>
                {
                    var registration = await StartRunbookReceiverAsync(opening, id, ct);
                    Assert.True(await opening.BackendAsync(id, session, ct));
                    var receiver = Receiver(repository, session);
                    var request = ReceiverRequest(opening, id, session);
                    await ReceiveAsync(receiver, request);
                    return await MemberCatalogTests.RunbookFixtureAsync(principal, opening.Target.Server,
                        session.Value, null, opening.Policy, (_, sessionId, frame, token) => source.ReceiveAsync(sessionId, frame, token), registration);
                }, ct);
                return new(approval, tokens, binding, handle);
            }

            async Task ReadAsync(Connection connection, string access)
            {
                var before = source.AcceptedReads.ToArray();
                var rpc = ++nextRpc;
                var response = await SendRegisteredRunbookAsync(client, "/mcp", access, RunbookCall(rpc, qualified: true),
                    connection.Handle, ct);
                var result = AssertSuccessfulRunbookRpc((response.Status, response.Content), rpc);
                AssertRunbookResult(result);
                var read = Assert.Single(source.AcceptedReads.Except(before));
                Assert.Equal(read.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
            }

            async Task RefuseAsync(Connection connection, string access)
            {
                var before = source.AcceptedReads.ToArray();
                var response = await SendRegisteredRunbookAsync(client, "/mcp", access, RunbookCall(++nextRpc, qualified: true),
                    connection.Handle, ct);
                Assert.Equal((401, 0, 0), response.Summary);
                Assert.Equal(before, source.AcceptedReads);
            }
        });

    [Fact]
    public Task SecondWindowRenewingWithAUsedTokenEndsTheConnectionWhileAccessRemains() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var app = await start(pilot: ConfigureLiveTeams);
            using var client = CreateRenewalClient(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser,
                BeginRenewalAuthorization(AdmissionResource, offline: true).Url);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, approval));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(app, tokens.Access!, approval, accessOffline: true);

            // Two windows of one app start with the same tokens. Each keeps its own copy.
            clock.Now = clock.Now.AddHours(1);
            var first = await RotateRenewalAsync(client, tokens.Refresh!);
            AssertRenewalSuccess(first, offline: true);
            Assert.Equal(binding, await ValidateRenewalMemberAsync(app, first.Access!, approval, accessOffline: true));
            AssertRenewalDenied(await RotateRenewalAsync(client, tokens.Refresh!));

            // A used token can be a stolen copy, so the first window loses its connection too.
            Assert.Equal(Status401Unauthorized, (await CheckAdmissionAsync(app, first.Access!)).Status);
            AssertRenewalDenied(await RotateRenewalAsync(client, first.Refresh!));

            // The owner's permission is still in force, but its one confirmation is spent.
            using var later = await SignInAsync(app, "employee");
            using var returns = ConsentBrowser(app, later);
            var row = Assert.Single((await ReadRequestsAsync(later)).Sent);
            Assert.Equal((approval.Version, "approved", "confirmed", true),
                (row.Version, row.Status, row.Confirmation, row.AccessUntilRevoked));
            await AssertRenewalGrantStatusAsync(app, binding.Key.ActivationId, GrantStatus.Active);
            AssertReturnRow(await ReadReturnPageAsync(returns, BeginRenewalAuthorization(AdmissionResource, offline: true).Url),
                row with { Status = "consumed" }, "This approval has already been used.");
        });

    private sealed record Connection(RequestRow Approval, RenewalResponse Tokens, LiveMemberBinding Binding, string Handle);
}
