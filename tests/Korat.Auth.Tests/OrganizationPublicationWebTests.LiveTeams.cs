using System.Net.Http.Json;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string LiveTeamsAlternateCallback = "https://client.example.test/other/callback";

    private static void ConfigureLiveTeams(IConfiguration settings)
    {
        settings["Organizations:MemberEntry:Enabled"] = "true";
        settings["Organizations:MemberEntry:ClientId"] = ConsentClientId;
        settings["Organizations:MemberEntry:RedirectUri"] = ConsentCallback;
        settings["Korat:Cloud:SpaceMcpOAuth:RedirectUris:1"] = LiveTeamsAlternateCallback;
        settings["Organizations:MemberExpiryEnabled"] = "true";
        settings["Organizations:MemberRecoveryEnabled"] = "true";
        settings["Organizations:MemberCompletionEnabled"] = "true";
        settings["Organizations:MemberHttpCoverageEnabled"] = "true";
        settings["Organizations:MemberToolObservationsEnabled"] = "true";
    }

    [Fact]
    public Task SharedMemberEntryOffersCodexConfigurationForEachReviewedPublication() =>
        WithRegisteredDeploymentAsync(async (start, _) =>
        {
            await using var app = await start(pilot: settings =>
            {
                ConfigureLiveTeams(settings);
                settings["Organizations:MemberEntry:RedirectUri"] = CodexProfileCallback;
                settings[CodexProfileRegistrationCallbackKey] = CodexProfileCallback;
                settings["Organizations:MemberEntry:CodexCliVersion"] = CodexProfileVersion;
            });
            using var owner = await SignInAsync(app, "owner");
            using var otherOwner = await SignInAsync(app, "other-owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var north = await PublishAsync(owner, "North");
            AssertCodexProfile(await ReadCodexListingAsync(employee, north));
            await SubmitServiceRequestAsync(browser, url: CodexConsentUrl());
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal(north, pending.PublicationId);
            AssertNoCodexProfile(await ReadCodexListingAsync(employee, north));
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            var south = await PublishAsync(otherOwner, "South");
            Assert.NotEqual(north, south);
            AssertCodexProfile(await ReadCodexListingAsync(employee, north), approved);
            AssertCodexProfile(await ReadCodexListingAsync(employee, south));
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, approved, "revoke"));
            AssertNoCodexProfile(await ReadCodexListingAsync(employee, north));
            AssertCodexProfile(await ReadCodexListingAsync(employee, south));
            await using var db = Database(app);
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            await NoCredentialsAsync(db);

            async Task<Guid> PublishAsync(Account publisher, string name)
            {
                var space = await EnableAsync(publisher, name);
                var review = await InviteAsync(publisher, space, reviewer);
                var assignment = await InviteAsync(publisher, space, employee);
                var source = await AddSourceAsync(app, space.SpaceId, name: "Runbooks");
                return await PublishForRenewalAsync(publisher, reviewer, review, assignment, source.Id.Value);
            }
        }, dcr: false, configureStartup: settings => settings[CodexProfileRegistrationCallbackKey] = CodexProfileCallback);

    [Fact]
    public Task MemberEntryOnboardsTwoOrganizationsOnOneRunningHostAndPreservesExistingSessions()
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredSourcesAsync(async (app, clock, _, _) =>
        {
            using var client = CreateRenewalClient(app);
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var employee = await SignInAsync(app, "employee");
            using var peer = await SignInAsync(app, "peer");
            using var otherOwner = await SignInAsync(app, "other-owner");
            using var outsider = await SignInAsync(app, "outsider");
            await using var db = Database(app);
            Assert.Empty((await owner.Client.GetFromJsonAsync<SharingOverview>(Sharing))!.Organizations);
            Assert.Empty((await otherOwner.Client.GetFromJsonAsync<SharingOverview>(Sharing))!.Organizations);
            Assert.False(await db.Set<OrganizationPublication>().AnyAsync());
            Assert.False(await db.Set<MemberActivation>().AnyAsync());

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var repository = Assert.IsType<EfMetadataRepository>(app.Services.GetRequiredService<IMetadataRepository>());
            var sources = new Dictionary<string, RunbookSource>();
            var receipts = new HashSet<string>(StringComparer.Ordinal);
            var nextRpc = 100;
            Task<string?> Forward(string serverId, string sessionId, string frame, CancellationToken token) =>
                sources[serverId].ReceiveAsync(sessionId, frame, token);

            // A personal connection already has an open MCP session when the first organization appears.
            var northServer = await RegisterRunbookAsync(owner, "north");
            sources.Add(northServer.Id.Value, new RunbookSource(northServer.Id, SyntheticRunbooks.Load()["result"]!));
            var (ownerPath, ownerTokens, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                app, app, client, owner, fixedUrl: false);
            var ownerSession = SessionId.New();
            var ownerHandle = await routes.OpenAsync(client, ownerPath, ownerTokens.Access!, ownerPrincipal,
                handle => OpenRunbookOwnerAsync(ownerPrincipal, northServer, handle, ownerSession,
                    Receiver(repository, ownerSession), repository, clock, Forward, ct), ct);
            var existing = (Path: ownerPath, Access: ownerTokens.Access!, Handle: ownerHandle,
                Session: ownerSession, Server: northServer.Id);
            await ReadAsync(existing, 1);

            var north = await EnableAsync(owner, "North");
            Assert.Equal(owner.PrivateSpaceId, north.SpaceId);
            var northReview = await InviteAsync(owner, north, reviewer);
            var northAssignment = await InviteAsync(owner, north, employee);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            var northPublication = await PublishForRenewalAsync(owner, reviewer, northReview, northAssignment, northServer.Id.Value);
            Assert.Equal(northPublication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            await AssertListingDeniedAsync(outsider.Client, northPublication);

            using var browser = ConsentBrowser(app, employee);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            await SubmitServiceRequestAsync(browser, url: initial.Url);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            Assert.Equal(northPublication, pending.PublicationId);
            var awaiting = BeginRenewalAuthorization(AdmissionResource, offline: true).Url;
            AssertReturnRow(await ReadReturnPageAsync(browser, awaiting), pending, "Waiting for the owner");
            Assert.False(await db.Set<MemberActivation>().AnyAsync());
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal("returnToApp", approved.Confirmation);

            var wrongScope = BeginRenewalAuthorization(AdmissionResource, offline: false).Url;
            var wrongCallback = BeginRenewalAuthorization(AdmissionResource, offline: true).Url.Replace(
                Uri.EscapeDataString(ConsentCallback), Uri.EscapeDataString(LiveTeamsAlternateCallback), StringComparison.Ordinal);
            const string otherClient = "live-teams-other-editor";
            await RegisterConsentClientAsync(app, otherClient);
            var wrongClient = BeginRenewalAuthorization(AdmissionResource, offline: true, clientId: otherClient).Url;
            foreach (var url in new[] { wrongScope, wrongCallback, wrongClient })
                Assert.DoesNotContain("member_activate", await ReadReturnPageAsync(browser, url));
            Assert.False(await db.Set<MemberActivation>().AnyAsync());

            var code = await ConfirmRenewalAsync(browser, approved);
            // The owner already has an independent grant. Only inspect this employee's approval.
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == approved.Id);
            Assert.Equal(approved.Version, activation.ApprovedVersion);
            Assert.Equal(approved.EmployeeId, activation.AccountId);
            var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.Id == activation.GrantId);
            Assert.Equal(activation.Id, grant.MemberActivationId);
            Assert.Equal(GrantStatus.Active, grant.Status);
            var northTokens = await ExchangeRenewalCodeAsync(client, code);
            AssertRenewalSuccess(northTokens, offline: true);
            var northBinding = await ValidateRenewalMemberAsync(app, northTokens.Access!, approved, accessOffline: true);
            var northPrincipal = await AssertMemberEntryAsync(app, northTokens.Access!, northBinding, owner.Id);
            var northOpening = await RegisteredOwnerRecoveryOpeningAsync(app, northPrincipal, clock,
                () => CloseRegisteredAssignmentAsync(owner, northAssignment));
            var northApproval = new RegisteredRunbookApproval(northTokens, northPrincipal, northOpening, approved.Id, northPublication);
            var northConnection = await OpenEmployeeAsync(northApproval);
            Assert.Equal(northServer.Id, northConnection.Server);
            await AssertEmployeeGrantInventoryAsync(owner, clock, northBinding);
            await AssertEmployeeGrantInventoryAsync(otherOwner, clock);
            await ListAsync(northConnection);
            await ReadAsync(northConnection, 1);
            await ReadAsync(existing, 2);

            var peerAssignment = await InviteAsync(owner, north, peer);
            var peerPublication = await PublishForRenewalAsync(owner, reviewer, northReview, peerAssignment, northServer.Id.Value);
            var peerApproval = await ApproveRegisteredRunbookAsync(app, app, client, owner, peer, peerPublication,
                clock, () => CloseRegisteredAssignmentAsync(owner, peerAssignment));
            var peerConnection = await OpenEmployeeAsync(peerApproval);
            await ReadAsync(peerConnection, 1);

            // The same account joins another organization while all existing handles stay open.
            var south = await EnableAsync(otherOwner, "South");
            Assert.NotEqual(north.OrganizationId, south.OrganizationId);
            var southReview = await InviteAsync(otherOwner, south, reviewer);
            var southAssignment = await InviteAsync(otherOwner, south, employee);
            var southServer = await RegisterRunbookAsync(otherOwner, "south");
            sources.Add(southServer.Id.Value, new RunbookSource(southServer.Id, SyntheticRunbooks.Load()["result"]!));
            var southPublication = await PublishForRenewalAsync(otherOwner, reviewer, southReview, southAssignment, southServer.Id.Value);
            Assert.Equal(new[] { northPublication, southPublication }.Order(),
                (await ReadServicesAsync(employee)).Catalog.Select(p => p.Id).Order());
            await AssertListingDeniedAsync(peer.Client, southPublication);
            await AssertListingDeniedAsync(outsider.Client, southPublication);
            var southApproval = await ApproveRegisteredRunbookAsync(app, app, client, otherOwner, employee, southPublication,
                clock, () => CloseRegisteredAssignmentAsync(otherOwner, southAssignment));
            var southConnection = await OpenEmployeeAsync(southApproval);
            Assert.Equal(southServer.Id, southConnection.Server);
            Assert.Equal(northApproval.Opening.Pin.AccountId, southApproval.Opening.Pin.AccountId);
            Assert.NotEqual(northApproval.Opening.Pin.ActivationId, southApproval.Opening.Pin.ActivationId);
            Assert.NotEqual(northApproval.Opening.Pin.SpaceId, southApproval.Opening.Pin.SpaceId);
            Assert.NotEqual(northApproval.Principal.ConsumerIdentity, southApproval.Principal.ConsumerIdentity);
            Assert.Equal(4, new[] { existing.Handle, northConnection.Handle, peerConnection.Handle, southConnection.Handle }
                .Distinct().Count());
            await ListAsync(southConnection);
            await ReadAsync(southConnection, 1);
            await ReadAsync(northConnection, 2);
            await ReadAsync(peerConnection, 2);
            await ReadAsync(existing, 3);

            // A handle from a different approval must never dispatch at the source.
            var before = Observations();
            var crossed = await SendRegisteredRunbookAsync(client, "/mcp", southConnection.Access,
                ReadRunbook, northConnection.Handle, ct);
            Assert.Equal((404, 0, 0), crossed.Summary);
            Assert.Equal(before, Observations());

            // Revoke only this approval before removing any assignment. Membership
            // and every other existing connection must survive this operation.
            var original = Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == approved.Id);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, original, "revoke"));
            Assert.Equal("withdrawn", Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == original.Id).Status);
            Assert.Contains((await ReadServicesAsync(employee)).Catalog, item => item.Id == northPublication);
            var afterRevocation = await SendRegisteredRunbookAsync(client, "/mcp", northConnection.Access,
                ReadRunbook, northConnection.Handle, ct);
            Assert.Equal((401, 0, 0), afterRevocation.Summary);
            Assert.Equal(before, Observations());
            await ReadAsync(peerConnection, 3);
            await ReadAsync(southConnection, 2);
            await ReadAsync(existing, 4);
            before = Observations();
            await northApproval.Opening.Withdraw();
            Assert.Equal(southPublication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.Equal(peerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            var revoked = await SendRegisteredRunbookAsync(client, "/mcp", northConnection.Access,
                ReadRunbook, northConnection.Handle, ct);
            Assert.Equal((401, 0, 0), revoked.Summary);
            Assert.Equal(before, Observations());
            await ReadAsync(southConnection, 3);
            await ReadAsync(peerConnection, 4);
            await ReadAsync(existing, 5);

            // A new version needs a fresh review and a new request. The
            // established connection cannot follow the service to a new URL.
            var prior = await AssignmentAsync(otherOwner, southReview, southAssignment, serverId: southServer.Id.Value);
            using var edit = await otherOwner.Client.PatchAsJsonAsync($"/api/mcp-servers/{southServer.Id.Value}",
                new { remoteUrl = SourceUrl + "/revised" }, ct);
            Assert.Equal(OK, edit.StatusCode);
            Assert.Equal(SourceUrl + "/revised", (await repository.GetMcpServerAsync(southServer.Id, ct))?.RemoteUrl);
            var revised = await AssignmentAsync(otherOwner, southReview, southAssignment, serverId: southServer.Id.Value);
            Assert.NotEqual(prior.SourceRevision, revised.SourceRevision);
            await AssertListingDeniedAsync(employee.Client, southPublication);
            await RejectOldVersionAsync(NotFound);
            await WithdrawStaleAsync(otherOwner, southPublication);
            var replacement = await SubmitAsync(otherOwner, otherOwner, revised);
            Assert.NotEqual(southPublication, replacement);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            Assert.Equal(NoContent, await ActAsync(reviewer, replacement, "approve"));
            Assert.Equal(replacement, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            await RejectOldVersionAsync(NotFound);
            var fresh = await ApproveRegisteredRunbookAsync(app, app, client, otherOwner, employee, replacement,
                clock, () => CloseRegisteredAssignmentAsync(otherOwner, southAssignment));
            Assert.NotEqual(southApproval.RequestId, fresh.RequestId);
            Assert.NotEqual(southApproval.Opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            // The synthetic transport uses the server ID, which is unchanged by the edit.
            // Check the actual destination selected for the next opening before dispatch.
            Assert.Equal((southServer.Id, SourceUrl + "/revised"),
                (fresh.Opening.Target.Server.Id, fresh.Opening.Target.Server.RemoteUrl));
            var connected = await OpenEmployeeAsync(fresh);
            await ReadAsync(connected, 1);
            // Confirmation retires the original grant in addition to hiding its stale route.
            Assert.Equal(GrantStatus.Revoked, (await db.Grants.AsNoTracking()
                .SingleAsync(g => g.Id == southApproval.Opening.Pin.GrantId)).Status);
            await RejectOldVersionAsync(Unauthorized);
            await ReadAsync(peerConnection, 5);
            await ReadAsync(existing, 6);
            Assert.All(sources.Values, source => Assert.Equal(source.AcceptedReads, source.IssuedReads));

            async Task<McpServer> RegisterRunbookAsync(Account publisher, string path)
            {
                var id = await RegisterSourceAsync(publisher, path, "Runbooks");
                var source = await repository.GetMcpServerAsync(new McpServerId(id), ct);
                Assert.NotNull(source);
                Assert.Equal((publisher.PrivateSpaceId, $"{SourceUrl}/{path}"), (source.SpaceId.Value, source.RemoteUrl));
                return source;
            }

            async Task RejectOldVersionAsync(System.Net.HttpStatusCode expected)
            {
                var seen = Observations();
                var stale = await SendRegisteredRunbookAsync(client, "/mcp", southConnection.Access,
                    ReadRunbook, southConnection.Handle, ct);
                Assert.Equal(((int)expected, 0, 0), stale.Summary);
                Assert.Equal(seen, Observations());
            }

            async Task<(string Path, string Access, string Handle, SessionId Session, McpServerId Server)> OpenEmployeeAsync(
                RegisteredRunbookApproval approval)
            {
                var opening = approval.Opening;
                var session = SessionId.New();
                var handle = await routes.OpenAsync(client, "/mcp", approval.Tokens.Access!, approval.Principal, async id =>
                {
                    var registration = await StartRunbookReceiverAsync(opening, id, ct);
                    Assert.True(await opening.BackendAsync(id, session, ct));
                    var receiver = Receiver(repository, session);
                    var request = ReceiverRequest(opening, id, session);
                    await ReceiveAsync(receiver, request);
                    await AssertReceiverActiveAsync(opening, receiver, request);
                    return await MemberCatalogTests.RunbookFixtureAsync(approval.Principal, opening.Target.Server,
                        session.Value, null, opening.Policy, Forward, registration);
                }, ct);
                return ("/mcp", approval.Tokens.Access!, handle, session, opening.Target.Server.Id);
            }

            async Task ListAsync((string Path, string Access, string Handle, SessionId Session, McpServerId Server) connection)
            {
                var beforeList = Observations();
                var response = await SendRegisteredRunbookAsync(client, connection.Path, connection.Access,
                    ListRunbooks, connection.Handle, ct);
                AssertRunbookToolList(AssertSuccessfulRunbookRpc((response.Status, response.Content), 1), qualified: true);
                Assert.Equal(beforeList, Observations());
            }

            SourceRead[] Observations() => sources.Values.SelectMany(source => source.AcceptedReads).ToArray();

            async Task ReadAsync((string Path, string Access, string Handle, SessionId Session, McpServerId Server) connection,
                int ordinal)
            {
                var rpc = ++nextRpc;
                var beforeRead = Observations();
                var response = await SendRegisteredRunbookAsync(client, connection.Path, connection.Access,
                    RunbookCall(rpc, qualified: true), connection.Handle, ct);
                var result = AssertSuccessfulRunbookRpc((response.Status, response.Content), rpc);
                AssertRunbookResult(result);
                var afterRead = Observations();
                Assert.Equal(beforeRead.Length + 1, afterRead.Length);
                var seen = Assert.Single(afterRead.Except(beforeRead));
                Assert.Equal((connection.Server, connection.Session.Value, ordinal), (seen.Server, seen.Session, seen.Ordinal));
                Assert.Contains(seen, sources[connection.Server.Value].IssuedReads);
                Assert.Equal(seen.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
                Assert.True(receipts.Add(seen.Receipt));
            }
        }, routes);
    }
}
