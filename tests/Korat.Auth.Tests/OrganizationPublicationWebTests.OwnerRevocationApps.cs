using Korat.Auth.Tests.SpaceMcp;
using Korat.Domain;
using Korat.Mcp;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task OwnerRevocationKeepsSecondAppReadingTheSamePublication()
    {
        const string secondClientId = "synthetic-second-runbooks-editor";
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            await RegisterConsentClientAsync(writer, secondClientId);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var firstClient = CreateRenewalClient(reader);
            using var secondClient = CreateRenewalClient(reader);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;

            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var server = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, server.Id.Value);
            var first = await ApproveRegisteredRunbookAsync(writer, reader, firstClient, owner, employee,
                publication, clock, CloseAssignmentAsync);
            var second = await ApproveRegisteredRunbookAsync(writer, reader, secondClient, owner, employee,
                publication, clock, CloseAssignmentAsync, clientId: secondClientId);

            Assert.NotEqual(first.RequestId, second.RequestId);
            Assert.Equal(publication, first.PublicationId);
            Assert.Equal(publication, second.PublicationId);
            var firstPin = first.Opening.Pin;
            var secondPin = second.Opening.Pin;
            Assert.Equal((owner.Id, employee.Id, space.SpaceId, server.Id.Value),
                (firstPin.OwnerId, firstPin.AccountId, firstPin.SpaceId, firstPin.ServerId));
            Assert.Equal((firstPin.OwnerId, firstPin.AccountId, firstPin.SpaceId, firstPin.ServerId),
                (secondPin.OwnerId, secondPin.AccountId, secondPin.SpaceId, secondPin.ServerId));
            Assert.Equal((ConsentClientId, secondClientId), (firstPin.ClientId, secondPin.ClientId));
            Assert.NotEqual(firstPin.ApplicationId, secondPin.ApplicationId);
            Assert.NotEqual(firstPin.AuthorizationId, secondPin.AuthorizationId);
            Assert.NotEqual(firstPin.ActivationId, secondPin.ActivationId);
            Assert.NotEqual(firstPin.GrantId, secondPin.GrantId);
            Assert.NotEqual(first.Principal.ConsumerIdentity, second.Principal.ConsumerIdentity);

            var source = new RunbookSource(server.Id, SyntheticRunbooks.Load()["result"]!);
            var receipts = new HashSet<string>(StringComparer.Ordinal);
            var nextId = 1;
            var forwarded = 0;

            var firstSession = SessionId.New();
            var secondSession = SessionId.New();
            var firstHandle = await OpenAsync(firstClient, first, firstSession);
            var secondHandle = await OpenAsync(secondClient, second, secondSession);
            Assert.NotEqual(firstSession, secondSession);
            Assert.NotEqual(firstHandle, secondHandle);
            await AssertListAsync(firstClient, first, firstHandle);
            await AssertListAsync(secondClient, second, secondHandle);
            await AssertReadAsync(firstClient, first, firstHandle, firstSession, 1);
            await AssertReadAsync(secondClient, second, secondHandle, secondSession, 1);

            var original = await AssertApprovalsAsync("approved", "approved");
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, original, "revoke"));
            await AssertApprovalsAsync("withdrawn", "approved");
            await AssertOriginalClosedAsync();
            await AssertListAsync(secondClient, second, secondHandle);
            await AssertReadAsync(secondClient, second, secondHandle, secondSession, 2);

            // Replaying the original owner's decision cannot interrupt the still-approved app.
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, original, "revoke"));
            await AssertOriginalClosedAsync();
            await AssertReadAsync(secondClient, second, secondHandle, secondSession, 3);
            await AssertApprovalsAsync("withdrawn", "approved");
            Assert.Equal(4, receipts.Count);
            Assert.Equal(receipts.Count, source.AcceptedReads.Length);
            Assert.Equal(source.AcceptedReads, source.IssuedReads);

            Task CloseAssignmentAsync() => throw new InvalidOperationException("Only the selected approval is revoked.");

            Task<string?> ForwardAsync(string serverId, string session, string frame, CancellationToken token)
            {
                Assert.Equal(server.Id.Value, serverId);
                Interlocked.Increment(ref forwarded);
                return source.ReceiveAsync(session, frame, token);
            }

            Task<string> OpenAsync(HttpClient client, RegisteredRunbookApproval access, SessionId session) =>
                routes.OpenAsync(client, "/mcp", access.Tokens.Access!, access.Principal, async handle =>
                {
                    var opening = access.Opening;
                    var registration = await StartRunbookReceiverAsync(opening, handle, ct);
                    Assert.True(await opening.BackendAsync(handle, session, ct));
                    var receiver = Receiver(opening, session);
                    var request = ReceiverRequest(opening, handle, session);
                    await ReceiveAsync(receiver, request);
                    await AssertReceiverActiveAsync(opening, receiver, request);
                    return await MemberCatalogTests.RunbookFixtureAsync(access.Principal, opening.Target.Server,
                        session.Value, null, opening.Policy, ForwardAsync, registration);
                }, ct);

            async Task AssertListAsync(HttpClient client, RegisteredRunbookApproval access, string handle)
            {
                var before = source.AcceptedReads;
                var id = ++nextId;
                var reply = await SendRegisteredRunbookAsync(client, "/mcp", access.Tokens.Access!,
                    JsonRpcMessage.Request(id, "tools/list"), handle, ct);
                Assert.Empty(reply.SessionHandles);
                AssertRunbookToolList(AssertSuccessfulRunbookRpc((reply.Status, reply.Content), id), qualified: true);
                Assert.Equal(before, source.AcceptedReads);
            }

            async Task AssertReadAsync(HttpClient client, RegisteredRunbookApproval access, string handle,
                SessionId session, int ordinal)
            {
                var before = source.AcceptedReads;
                var id = ++nextId;
                var reply = await SendRegisteredRunbookAsync(client, "/mcp", access.Tokens.Access!,
                    RunbookCall(id, qualified: true), handle, ct);
                Assert.Empty(reply.SessionHandles);
                var result = AssertSuccessfulRunbookRpc((reply.Status, reply.Content), id);
                AssertRunbookResult(result);
                var after = source.AcceptedReads;
                Assert.Equal(before.Length + 1, after.Length);
                var observed = Assert.Single(after.Except(before));
                Assert.Equal((server.Id, session.Value, ordinal), (observed.Server, observed.Session, observed.Ordinal));
                Assert.True(receipts.Add(observed.Receipt));
                Assert.Equal(observed.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
            }

            async Task AssertOriginalClosedAsync()
            {
                var before = Volatile.Read(ref forwarded);
                foreach (var rpc in new[] { JsonRpcMessage.Request(++nextId, "tools/list"), RunbookCall(++nextId, qualified: true) })
                {
                    var denied = await SendRegisteredRunbookAsync(firstClient, "/mcp", first.Tokens.Access!, rpc, firstHandle, ct);
                    Assert.Equal((401, 0, 0), denied.Summary);
                }
                Assert.Equal(before, Volatile.Read(ref forwarded));
            }

            async Task<RequestRow> AssertApprovalsAsync(string firstStatus, string secondStatus)
            {
                var rows = (await ReadRequestsAsync(owner)).Received;
                var firstRow = Assert.Single(rows, row => row.Id == first.RequestId);
                var secondRow = Assert.Single(rows, row => row.Id == second.RequestId);
                Assert.Equal((employee.Id, publication, ConsentClientId, firstStatus),
                    (firstRow.EmployeeId, firstRow.PublicationId, firstRow.ClientId, firstRow.Status));
                Assert.Equal((employee.Id, publication, secondClientId, secondStatus),
                    (secondRow.EmployeeId, secondRow.PublicationId, secondRow.ClientId, secondRow.Status));
                return firstRow;
            }
        }, readerCluster: routes.Cluster);
    }
}
