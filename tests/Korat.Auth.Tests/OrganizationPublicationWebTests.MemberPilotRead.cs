using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Web;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task MemberPilotResumesAfterApprovalAndReadsTheReviewedSource(bool fixedOwnerUrl, bool implicitCallback) =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            // Set up the service with entry off. Keep the owner's existing connection
            // and the same database through both pilot hosts and the replacement host.
            await using var setup = await start();
            using var originalOwner = await SignInAsync(setup, "owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var recipient = await SignInAsync(setup, "employee");
            var space = await EnableAsync(originalOwner);
            var review = await InviteAsync(originalOwner, space, reviewer);
            var assignment = await InviteAsync(originalOwner, space, recipient);
            var source = await AddSourceAsync(setup, space.SpaceId, name: "Runbooks");
            var publication = await PublishForRenewalAsync(originalOwner, reviewer, review, assignment, source.Id.Value);
            var ownerSpace = fixedOwnerUrl ? space.SpaceId : null;
            var ownerResource = fixedOwnerUrl ? AdmissionResource + "/" + ownerSpace : AdmissionResource;
            using var previous = CreateRenewalClient(setup);
            var ownerCode = await ConfirmRenewalOwnerAsync(setup, originalOwner, ownerResource, fixedOwnerUrl, implicitCallback);
            var ownerTokens = implicitCallback
                ? await SendRenewalTokenRequestAsync(previous, new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = ownerCode.Value, ["code_verifier"] = ownerCode.Verifier
                })
                : await ExchangeRenewalCodeAsync(previous, ownerCode);
            AssertRenewalSuccess(ownerTokens, offline: true);
            var ownerBinding = await ValidateRenewalOwnerAsync(setup, originalOwner, ownerResource, ownerTokens.Access!);

            await using var db = Database(setup);
            var selected = await db.Set<OrganizationPublication>().AsNoTracking().SingleAsync(p => p.Id == publication);
            void Configure(IConfiguration settings) => SetPilot(settings, space.OrganizationId!.Value,
                space.SpaceId, selected.ServerId, selected.SourceRevision);
            var routes = new RegisteredRunbookRoutes();
            await using var reader = await start(cluster: routes.Cluster, pilot: Configure);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SpaceWebEntry.CheckPilotAsync(reader.Services, persistentKeys: false, CancellationToken.None));
            using var employee = await SignInAsync(reader, "employee");
            Assert.Equal(recipient.Id, employee.Id);
            using var app = CreateRenewalClient(reader);
            var document = new RunbookSource(source.Id, SyntheticRunbooks.Load()["result"]!);
            RequestRow approval;
            await using (var writer = await start(pilot: Configure))
            {
                using var owner = await SignInAsync(writer, "owner");
                using var browser = ConsentBrowser(writer, employee);
                Assert.Equal(originalOwner.Id, owner.Id);
                Assert.Equal(publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
                approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
                Assert.Equal("returnToApp", approval.Confirmation);
                Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(owner)).Received));
                Assert.False(await db.Set<MemberActivation>().AnyAsync());
                Assert.Empty(document.AcceptedReads);
            }

            await using var replacement = await start(pilot: Configure);
            using var returning = ConsentBrowser(replacement, employee);
            using var manager = await SignInAsync(replacement, "owner");
            Assert.Equal(approval, Assert.Single((await ReadRequestsAsync(manager)).Received));
            var code = await ConfirmRenewalAsync(returning, approval);
            // This store already has an owner authorization. The confirmation must create
            // its own authorization and leave the owner's record unchanged.
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            Assert.Equal((approval.Id, approval.Version, employee.Id, assignment),
                (activation.RequestId, activation.ApprovedVersion, activation.AccountId, activation.AssignmentId));
            Assert.NotEqual(ownerBinding, activation.AuthorizationId);
            Assert.Equal(activation.GrantId, (await db.Grants.SingleAsync(g => g.MemberActivationId == activation.Id)).Id);
            var confirmed = approval with { Confirmation = "confirmed", AccessUntilRevoked = true };
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(employee)).Sent));
            Assert.Equal(confirmed, Assert.Single((await ReadRequestsAsync(manager)).Received));
            Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync());
            Assert.Empty(document.AcceptedReads);
            var tokens = await ExchangeRenewalCodeAsync(app, code);
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, approval, accessOffline: true);
            var principal = await AssertMemberEntryAsync(reader, tokens.Access!, binding, originalOwner.Id);
            var opening = await RegisteredOwnerRecoveryOpeningAsync(reader, principal, clock,
                () => CloseRegisteredAssignmentAsync(manager, assignment));

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var repository = Assert.IsType<EfMetadataRepository>(reader.Services.GetRequiredService<IMetadataRepository>());
            Task<string?> ReadSource(string server, string backend, string frame, CancellationToken token)
            {
                Assert.Equal(source.Id.Value, server);
                return document.ReceiveAsync(backend, frame, token);
            }

            async Task<string> OpenAsync(ApprovedOpening access, SpaceMcpPrincipal person, string reference, SessionId session)
            {
                var receiver = Receiver(repository, session);
                var handle = await routes.OpenAsync(app, "/mcp", reference, person, async id =>
                {
                    var registration = await StartRunbookReceiverAsync(access, id, ct);
                    Assert.True(await access.BackendAsync(id, session, ct));
                    var request = ReceiverRequest(access, id, session);
                    await ReceiveAsync(receiver, request);
                    await AssertReceiverActiveAsync(access, receiver, request);
                    return await MemberCatalogTests.RunbookFixtureAsync(person, access.Target.Server, session.Value,
                        null, access.Policy, ReadSource, registration);
                }, ct);
                Assert.Equal(0, (await db.Set<MemberSessionReceipt>().AsNoTracking()
                    .SingleAsync(r => r.SessionId == session.Value, ct)).HttpExecutionCount);
                return handle;
            }

            var receipts = new HashSet<string>(StringComparer.Ordinal);
            async Task ReadAsync(string path, string reference, string handle, SessionId session, int ordinal, int rpc)
            {
                var before = document.AcceptedReads;
                var read = await SendRegisteredRunbookAsync(app, path, reference, RunbookCall(rpc, true), handle, ct);
                var result = AssertSuccessfulRunbookRpc((read.Status, read.Content), rpc);
                AssertRunbookResult(result);
                var seen = Assert.Single(document.AcceptedReads.Except(before));
                Assert.Equal((source.Id, session.Value, ordinal), (seen.Server, seen.Session, seen.Ordinal));
                Assert.Contains(seen, document.IssuedReads);
                Assert.True(receipts.Add(seen.Receipt));
                Assert.Equal(seen.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
            }

            var memberSession = SessionId.New();
            var memberHandle = await OpenAsync(opening, principal, tokens.Access!, memberSession);
            var list = await SendRegisteredRunbookAsync(app, "/mcp", tokens.Access!, ListRunbooks, memberHandle, ct);
            AssertRunbookToolList(AssertSuccessfulRunbookRpc((list.Status, list.Content), 1), qualified: true);
            Assert.Empty(document.AcceptedReads);
            await ReadAsync("/mcp", tokens.Access!, memberHandle, memberSession, 1, 2);

            using var peer = await SignInAsync(reader, "peer");
            var peerAssignment = await InviteAsync(manager, space, peer);
            var peerPublication = await PublishForRenewalAsync(manager, reviewer, review, peerAssignment, source.Id.Value);
            var peerAccess = await ApproveRegisteredRunbookAsync(replacement, reader, app, manager, peer, peerPublication,
                clock, () => CloseRegisteredAssignmentAsync(manager, peerAssignment));
            var peerSession = SessionId.New();
            var peerHandle = await OpenAsync(peerAccess.Opening, peerAccess.Principal, peerAccess.Tokens.Access!, peerSession);
            var ownerSession = SessionId.New();
            var ownerPrincipal = await AssertAdmissionOwnerAsync(reader, manager, ownerTokens.Access!, ownerSpace);
            var ownerPath = ownerSpace == null ? "/mcp" : "/mcp/" + ownerSpace;
            var ownerHandle = await routes.OpenAsync(app, ownerPath, ownerTokens.Access!, ownerPrincipal,
                handle => OpenRunbookOwnerAsync(ownerPrincipal, source, handle, ownerSession,
                    Receiver(repository, ownerSession), repository, clock, ReadSource, ct), ct);
            await ReadAsync("/mcp", peerAccess.Tokens.Access!, peerHandle, peerSession, 1, 3);
            await ReadAsync(ownerPath, ownerTokens.Access!, ownerHandle, ownerSession, 1, 4);

            var hold = document.HoldRead(memberSession.Value, 2);
            var delayed = SendRegisteredRunbookAsync(app, "/mcp", tokens.Access!, RunbookCall(5, true), memberHandle, ct);
            SourceRead held;
            try
            {
                held = await hold.Accepted.Task.WaitAsync(ct);
                await opening.Withdraw();
                Assert.Empty((await ReadServicesAsync(employee)).Catalog);
                var before = document.AcceptedReads;
                Assert.Equal((404, 0, 0), (await SendRegisteredRunbookAsync(app, "/mcp", tokens.Access!,
                    ReadRunbook, memberHandle, ct)).Summary);
                Assert.Equal(before, document.AcceptedReads);
                await ReadAsync("/mcp", peerAccess.Tokens.Access!, peerHandle, peerSession, 2, 6);
                await ReadAsync(ownerPath, ownerTokens.Access!, ownerHandle, ownerSession, 2, 7);
                Assert.False(delayed.IsCompleted);
            }
            finally { hold.Release.TrySetResult(); }
            var reply = await delayed;
            AssertEmptyRunbookResponse(404, (reply.Status, reply.Content));
            Assert.Contains(held, document.IssuedReads);
            Assert.DoesNotContain(held.Receipt, receipts);
            var stale = Assert.Single((await ReadServicesAsync(manager)).Work, row => row.Id == publication);
            Assert.Equal(("stale", "Runbooks"), (stale.Status, stale.RetainedSourceName));
            var invitedAgain = await InviteAsync(manager, space, employee);
            Assert.NotEqual(assignment, invitedAgain);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            await WithdrawStaleAsync(manager, publication);
            var publishedAgain = await PublishForRenewalAsync(manager, reviewer, review, invitedAgain, source.Id.Value);
            Assert.NotEqual(publication, publishedAgain);
            var fresh = await ApproveRegisteredRunbookAsync(replacement, reader, app, manager, employee, publishedAgain,
                clock, () => CloseRegisteredAssignmentAsync(manager, invitedAgain));
            Assert.NotEqual(opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            var freshSession = SessionId.New();
            var freshHandle = await OpenAsync(fresh.Opening, fresh.Principal, fresh.Tokens.Access!, freshSession);
            Assert.NotEqual(memberHandle, freshHandle);
            await ReadAsync("/mcp", fresh.Tokens.Access!, freshHandle, freshSession, 1, 8);
            await ReadAsync("/mcp", peerAccess.Tokens.Access!, peerHandle, peerSession, 3, 9);
            await ReadAsync(ownerPath, ownerTokens.Access!, ownerHandle, ownerSession, 3, 10);
            Assert.False(await principal.CanDeliverAsync(ct));
            Assert.DoesNotContain(held.Receipt, receipts);
            Assert.Equal(2, document.AcceptedReads.Count(r => r.Session == memberSession.Value));
            Assert.Single(document.AcceptedReads, r => r.Session == freshSession.Value);
            await AssertEntryStatusAsync(reader, ownerTokens.Access, BadRequest, ownerSpace);
            var renewed = await RotateRenewalAsync(app, ownerTokens.Refresh!);
            AssertRenewalSuccess(renewed, offline: true);
            Assert.Equal(ownerBinding, await ValidateRenewalOwnerAsync(reader, originalOwner, ownerResource, renewed.Access!));
        });
}
