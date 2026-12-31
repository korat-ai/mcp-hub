using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Mcp;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task OwnerRevocationKeepsOtherRunbookSessionsForTheSameEmployee()
    {
        // Use the existing multi-service fixture. The installed-app pilot selects one source.
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var otherOwner = await SignInAsync(writer, "other-owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var client = CreateRenewalClient(reader);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;

            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var primary = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, primary.Id.Value);
            var original = await ApproveAsync(owner, publication);

            var sibling = await AddSourceAsync(writer, space.SpaceId, name: "Release checklist");
            var siblingPublication = await PublishForRenewalAsync(owner, reviewer, review, assignment, sibling.Id.Value);
            var siblingApproval = await ApproveAsync(owner, siblingPublication);

            var otherSpace = await EnableAsync(otherOwner, "South");
            Assert.NotEqual(space.OrganizationId, otherSpace.OrganizationId);
            var otherReview = await InviteAsync(otherOwner, otherSpace, reviewer);
            var otherAssignment = await InviteAsync(otherOwner, otherSpace, employee);
            var namesake = await AddSourceAsync(writer, otherSpace.SpaceId, name: primary.DisplayName);
            var otherPublication = await PublishForRenewalAsync(otherOwner, reviewer, otherReview, otherAssignment, namesake.Id.Value);
            var namesakeApproval = await ApproveAsync(otherOwner, otherPublication);

            // Keep the same tool name and arguments on all routes. Distinguish the sources by
            // the whole document and each delivery by a fresh receipt on its original session.
            var documents = new Dictionary<McpServerId, JsonNode>
            {
                [primary.Id] = SyntheticRunbooks.Load()["result"]!,
                [sibling.Id] = ControlDocument(sibling.DisplayName, "SYNTHETIC-CHECKLIST-v1"),
                [namesake.Id] = ControlDocument(namesake.DisplayName, "SYNTHETIC-SOUTH-v1")
            };
            var sources = documents.ToDictionary(pair => pair.Key.Value, pair => new RunbookSource(pair.Key, pair.Value));
            var receipts = new HashSet<string>(StringComparer.Ordinal);
            var handles = new HashSet<string>(StringComparer.Ordinal);
            var nextId = 1;
            var forwarded = 0;

            Task<string?> ForwardAsync(string serverId, string session, string frame, CancellationToken token)
            {
                Interlocked.Increment(ref forwarded);
                return sources[serverId].ReceiveAsync(session, frame, token);
            }

            var (oldHandle, readPrimary) = await OpenAsync(original, primary);
            var (_, readSibling) = await OpenAsync(siblingApproval, sibling);
            var (_, readNamesake) = await OpenAsync(namesakeApproval, namesake);
            await readPrimary(1);
            await readSibling(1);
            await readNamesake(1);

            var approval = Assert.Single((await ReadRequestsAsync(owner)).Received, row => row.Id == original.RequestId);
            var otherApproval = Assert.Single((await ReadRequestsAsync(otherOwner)).Received, row => row.Id == namesakeApproval.RequestId);
            Assert.Equal(approval.Name, otherApproval.Name);
            Assert.NotEqual(approval.PublicationId, otherApproval.PublicationId);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, approval, "revoke"));
            await AssertOriginalClosedAsync();
            await readSibling(2);
            await readNamesake(2);

            var fresh = await ApproveAsync(owner, publication);
            Assert.NotEqual(original.RequestId, fresh.RequestId);
            Assert.NotEqual(original.Opening.Pin.GrantId, fresh.Opening.Pin.GrantId);
            await AssertOriginalClosedAsync();
            var (_, readFresh) = await OpenAsync(fresh, primary);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, approval, "revoke"));
            await AssertOriginalClosedAsync();
            await readFresh(1);
            await readSibling(3);
            await readNamesake(3);
            Assert.Equal(8, receipts.Count);
            Assert.Equal(receipts.Count, Reads().Length);
            Assert.All(sources.Values, source => Assert.Equal(source.AcceptedReads, source.IssuedReads));

            Task<RegisteredRunbookApproval> ApproveAsync(Account approver, Guid published) =>
                ApproveRegisteredRunbookAsync(writer, reader, client, approver, employee, published, clock,
                    () => throw new InvalidOperationException("Only the owner revokes a selected request."));

            SourceRead[] Reads() => sources.Values.SelectMany(source => source.AcceptedReads).ToArray();

            async Task AssertOriginalClosedAsync()
            {
                var before = Volatile.Read(ref forwarded);
                var list = JsonRpcMessage.Request(++nextId, "tools/list");
                foreach (var rpc in new[] { list, RunbookCall(++nextId, qualified: true) })
                {
                    var denied = await SendRegisteredRunbookAsync(client, "/mcp", original.Tokens.Access!, rpc, oldHandle, ct);
                    Assert.Equal((401, 0, 0), denied.Summary);
                }
                Assert.Equal(before, Volatile.Read(ref forwarded));
            }

            async Task<(string Handle, Func<int, Task> Read)> OpenAsync(RegisteredRunbookApproval access, McpServer server)
            {
                var opening = access.Opening;
                Assert.Equal((employee.Id, server.Id.Value), (opening.Pin.AccountId, opening.Pin.ServerId));
                var session = SessionId.New();
                var bearer = access.Tokens.Access!;
                var handle = await routes.OpenAsync(client, "/mcp", bearer, access.Principal, async key =>
                {
                    var registration = await StartRunbookReceiverAsync(opening, key, ct);
                    Assert.True(await opening.BackendAsync(key, session, ct));
                    var receiver = Receiver(opening, session);
                    var request = ReceiverRequest(opening, key, session);
                    await ReceiveAsync(receiver, request);
                    await AssertReceiverActiveAsync(opening, receiver, request);
                    return await MemberCatalogTests.RunbookFixtureAsync(access.Principal, opening.Target.Server,
                        session.Value, null, opening.Policy, ForwardAsync, registration);
                }, ct);
                Assert.True(handles.Add(handle));
                var beforeList = Reads();
                var listId = ++nextId;
                var list = JsonRpcMessage.Request(listId, "tools/list");
                var listing = await SendRegisteredRunbookAsync(client, "/mcp", bearer, list, handle, ct);
                Assert.Empty(listing.SessionHandles);
                AssertRunbookToolList(AssertSuccessfulRunbookRpc((listing.Status, listing.Content), listId), qualified: true);
                Assert.Equal(beforeList, Reads());
                return (handle, ReadAsync);

                async Task ReadAsync(int ordinal)
                {
                    var before = Reads();
                    var id = ++nextId;
                    var reply = await SendRegisteredRunbookAsync(client, "/mcp", bearer, RunbookCall(id, qualified: true), handle, ct);
                    Assert.Empty(reply.SessionHandles);
                    var result = AssertSuccessfulRunbookRpc((reply.Status, reply.Content), id);
                    Assert.NotEqual(true, result["isError"]?.GetValue<bool>());
                    Assert.True(JsonNode.DeepEquals(documents[server.Id], result["structuredContent"]));
                    var item = Assert.Single(result["content"]!.AsArray())!;
                    Assert.Equal("text", item["type"]!.GetValue<string>());
                    Assert.True(JsonNode.DeepEquals(documents[server.Id], JsonNode.Parse(item["text"]!.GetValue<string>())));
                    var after = Reads();
                    Assert.Equal(before.Length + 1, after.Length);
                    var seen = Assert.Single(after.Except(before));
                    Assert.Equal((server.Id, session.Value, ordinal), (seen.Server, seen.Session, seen.Ordinal));
                    Assert.True(receipts.Add(seen.Receipt));
                    Assert.Equal(seen.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
                }
            }
        }, readerCluster: routes.Cluster);
    }
}
