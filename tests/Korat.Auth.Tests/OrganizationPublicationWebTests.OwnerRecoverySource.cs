using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Grains;
using Korat.Mcp;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredEntryOwnerClosureDropsOnlyTheDelayedEmployeeSourceRead(bool fixedUrl)
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, closed, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var peer = await SignInAsync(writer, "peer");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var peerAssignment = await InviteAsync(owner, space, peer);
            var colleagueAssignment = await InviteAsync(owner, space, colleague);
            const string colleagueTitle = "Synthetic release status checklist";
            const string personalTitle = "Synthetic personal recovery notes";
            var sharedServer = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            var colleagueServer = await AddSourceAsync(writer, space.SpaceId, name: colleagueTitle);
            var personalServer = await AddSourceAsync(writer, employee.PrivateSpaceId, name: personalTitle);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, sharedServer.Id.Value);
            var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, sharedServer.Id.Value);
            var independentPublication = await PublishForRenewalAsync(owner, reviewer, review, colleagueAssignment, colleagueServer.Id.Value);
            Assert.Equal(publication, Assert.Single((await ReadServicesAsync(employee)).Catalog).Id);
            Assert.Equal(peerPublication, Assert.Single((await ReadServicesAsync(peer)).Catalog).Id);
            Assert.Equal(independentPublication, Assert.Single((await ReadServicesAsync(colleague)).Catalog).Id);

            Task CloseAssignmentAsync() => CloseRegisteredAssignmentAsync(owner, assignment);
            var old = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee, publication, clock, CloseAssignmentAsync);
            var peerApproval = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, peer, peerPublication, clock,
                () => CloseRegisteredAssignmentAsync(owner, peerAssignment));
            var independent = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, colleague, independentPublication, clock, CloseAssignmentAsync);
            Assert.Equal((employee.Id, space.SpaceId, sharedServer.Id.Value, ConsentClientId),
                (old.Opening.Pin.AccountId, old.Opening.Pin.SpaceId, old.Opening.Pin.ServerId, old.Opening.Pin.ClientId));
            Assert.Equal((peer.Id, space.SpaceId, sharedServer.Id.Value, ConsentClientId),
                (peerApproval.Opening.Pin.AccountId, peerApproval.Opening.Pin.SpaceId, peerApproval.Opening.Pin.ServerId, peerApproval.Opening.Pin.ClientId));
            Assert.Equal((colleague.Id, space.SpaceId, colleagueServer.Id.Value, ConsentClientId),
                (independent.Opening.Pin.AccountId, independent.Opening.Pin.SpaceId, independent.Opening.Pin.ServerId, independent.Opening.Pin.ClientId));
            Assert.NotEqual(old.Opening.Pin.ActivationId, peerApproval.Opening.Pin.ActivationId);
            Assert.NotEqual(old.Principal.ConsumerIdentity, peerApproval.Principal.ConsumerIdentity);
            Assert.NotEqual(old.Opening.Pin.ActivationId, independent.Opening.Pin.ActivationId);
            var ownerSpace = fixedUrl ? owner.PrivateSpaceId : null;
            var ownerPath = ownerSpace is null ? "/mcp" : "/mcp/" + ownerSpace;
            var personalPath = "/mcp/" + employee.PrivateSpaceId;
            var ownerTokens = await ExchangeRenewalCodeAsync(client,
                await ConfirmRenewalOwnerAsync(writer, owner, ConsentOrigin + ownerPath, fixedUrl));
            var personalTokens = await ExchangeRenewalCodeAsync(client,
                await ConfirmRenewalOwnerAsync(writer, employee, ConsentOrigin + personalPath, fixedUrl: true));
            AssertRenewalSuccess(ownerTokens, offline: true);
            AssertRenewalSuccess(personalTokens, offline: true);
            var ownerPrincipal = await AssertAdmissionOwnerAsync(reader, owner, ownerTokens.Access!, ownerSpace);
            var personalPrincipal = await AssertAdmissionOwnerAsync(reader, employee, personalTokens.Access!, employee.PrivateSpaceId);
            await AssertEntryStatusAsync(closed, old.Tokens.Access, NotFound);
            await AssertEntryStatusAsync(closed, ownerTokens.Access, BadRequest, ownerSpace);

            var publicDocument = SyntheticRunbooks.Load()["result"]!;
            var colleagueDocument = ControlDocument(colleagueTitle, "SYNTHETIC-ALTERNATE-v1");
            var personalDocument = ControlDocument(personalTitle, "SYNTHETIC-PERSONAL-v1");
            var sharedSource = new RunbookSource(sharedServer.Id, publicDocument);
            var sources = new Dictionary<string, RunbookSource>
            {
                [sharedServer.Id.Value] = sharedSource,
                [colleagueServer.Id.Value] = new(colleagueServer.Id, colleagueDocument),
                [personalServer.Id.Value] = new(personalServer.Id, personalDocument)
            };
            var sourceFrames = 0;
            Task<string?> ForwardToSourceAsync(string serverId, string sessionId, string frame, CancellationToken ct)
            {
                Interlocked.Increment(ref sourceFrames);
                return sources[serverId].ReceiveAsync(sessionId, frame, ct);
            }

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var memberId = SessionId.New();
            var peerId = SessionId.New();
            var colleagueId = SessionId.New();
            var ownerId = SessionId.New();
            var personalId = SessionId.New();
            var memberReceiver = Receiver(old.Opening, memberId);
            var peerReceiver = Receiver(peerApproval.Opening, peerId);
            var colleagueReceiver = Receiver(independent.Opening, colleagueId);
            var repository = new EfMetadataRepository(old.Opening.Databases);
            var ownerReceiver = Receiver(repository, ownerId);
            var personalReceiver = Receiver(repository, personalId);

            async Task<SpaceMcpAggregatorGrain> OpenMemberAsync(ApprovedOpening opening, SpaceMcpPrincipal principal,
                string handle, SessionId backendId, SessionGrain receiver)
            {
                var registration = await StartRunbookReceiverAsync(opening, handle, ct);
                Assert.True(await opening.BackendAsync(handle, backendId, ct));
                var request = ReceiverRequest(opening, handle, backendId);
                await ReceiveAsync(receiver, request);
                await AssertReceiverActiveAsync(opening, receiver, request);
                return await MemberCatalogTests.RunbookFixtureAsync(principal, opening.Target.Server, backendId.Value,
                    null, opening.Policy, ForwardToSourceAsync, registration);
            }

            var memberHandle = await routes.OpenAsync(client, "/mcp", old.Tokens.Access!, old.Principal, async handle =>
            {
                var grain = await OpenMemberAsync(old.Opening, old.Principal, handle, memberId, memberReceiver);
                MemberCatalogTests.SeedUnrelatedRunbookCatalog(grain, colleagueServer);
                return grain;
            }, ct);
            var (unopenedHandle, unopenedId) = await ReserveSessionOrderAsync(old.Opening, ct);
            var peerHandle = await routes.OpenAsync(client, "/mcp", peerApproval.Tokens.Access!, peerApproval.Principal,
                async handle => await OpenMemberAsync(peerApproval.Opening, peerApproval.Principal, handle, peerId, peerReceiver), ct);
            var colleagueHandle = await routes.OpenAsync(client, "/mcp", independent.Tokens.Access!, independent.Principal,
                async handle => await OpenMemberAsync(independent.Opening, independent.Principal, handle, colleagueId, colleagueReceiver), ct);
            var ownerHandle = await routes.OpenAsync(client, ownerPath, ownerTokens.Access!, ownerPrincipal,
                handle => OpenRunbookOwnerAsync(ownerPrincipal, sharedServer, handle, ownerId, ownerReceiver,
                    repository, clock, ForwardToSourceAsync, ct), ct);
            var personalHandle = await routes.OpenAsync(client, personalPath, personalTokens.Access!, personalPrincipal,
                handle => OpenRunbookOwnerAsync(personalPrincipal, personalServer, handle, personalId, personalReceiver,
                    repository, clock, ForwardToSourceAsync, ct), ct);
            Assert.Equal(5, new[] { memberHandle, peerHandle, colleagueHandle, ownerHandle, personalHandle }.Distinct().Count());

            async Task<(int Status, byte[] Body)> SendAsync(string path, string access, string body, string? handle = null)
            {
                using var request = RegisteredRunbookRequest(path, access, body, handle);
                using var response = await client.SendAsync(request, ct);
                Assert.False(response.Headers.Contains("Mcp-Session-Id"));
                return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct));
            }

            async Task AssertMemberDeniedAsync(int status)
            {
                var before = Volatile.Read(ref sourceFrames);
                AssertEmptyRunbookResponse(status, await SendAsync("/mcp", old.Tokens.Access!, ListRunbooks, memberHandle));
                AssertEmptyRunbookResponse(status, await SendAsync("/mcp", old.Tokens.Access!, ReadRunbook, memberHandle));
                AssertEmptyRunbookResponse(status, await SendAsync("/mcp", old.Tokens.Access!, InitializeRegisteredRunbooks));
                Assert.Equal(before, Volatile.Read(ref sourceFrames));
            }

            SourceRead[] Observations() => sources.Values.SelectMany(source => source.AcceptedReads).ToArray();
            var receipts = new HashSet<string>(StringComparer.Ordinal);
            async Task AssertReadAsync(string path, string access, string handle, McpServerId serverId,
                SessionId backendId, int ordinal, int rpcId, JsonNode? controlDocument = null)
            {
                var before = Observations();
                var result = AssertSuccessfulRunbookRpc(await SendAsync(path, access, RunbookCall(rpcId, qualified: true), handle), rpcId);
                Assert.NotEqual(true, result["isError"]?.GetValue<bool>());
                if (controlDocument is null)
                    AssertRunbookResult(result);
                else
                {
                    Assert.True(JsonNode.DeepEquals(controlDocument, result["structuredContent"]));
                    var content = Assert.Single(result["content"]!.AsArray())!;
                    Assert.Equal("text", content["type"]!.GetValue<string>());
                    Assert.True(JsonNode.DeepEquals(controlDocument, JsonNode.Parse(content["text"]!.GetValue<string>())));
                }

                // The exact static payload must pass the document assertions, then fail here.
                var after = Observations();
                var seen = Assert.Single(after.Except(before));
                Assert.Equal(before.Length + 1, after.Length);
                Assert.Equal((serverId, backendId.Value, ordinal), (seen.Server, seen.Session, seen.Ordinal));
                Assert.Contains(seen, sources[serverId.Value].IssuedReads);
                Assert.Equal(seen.Receipt, result["_meta"]?["sourceReceipt"]?.GetValue<string>());
                Assert.True(receipts.Add(seen.Receipt));
            }

            AssertRunbookToolList(AssertSuccessfulRunbookRpc(
                await SendAsync("/mcp", old.Tokens.Access!, ListRunbooks, memberHandle), id: 1), qualified: true);
            Assert.Empty(Observations());
            await AssertReadAsync("/mcp", old.Tokens.Access!, memberHandle, sharedServer.Id, memberId, 1, 101);
            await AssertReadAsync("/mcp", peerApproval.Tokens.Access!, peerHandle, sharedServer.Id, peerId, 1, 109);
            await AssertReadAsync("/mcp", independent.Tokens.Access!, colleagueHandle, colleagueServer.Id, colleagueId, 1, 102, colleagueDocument);
            await AssertReadAsync(ownerPath, ownerTokens.Access!, ownerHandle, sharedServer.Id, ownerId, 1, 103);
            await AssertReadAsync(personalPath, personalTokens.Access!, personalHandle, personalServer.Id, personalId, 1, 104, personalDocument);
            var beforeClosure = Observations();
            AssertEmptyRunbookResponse(404, await SendAsync("/mcp", independent.Tokens.Access!, ReadRunbook, memberHandle));
            Assert.Equal(beforeClosure, Observations());

            var hold = sharedSource.HoldRead(memberId.Value, ordinal: 2);
            var pending = SendAsync("/mcp", old.Tokens.Access!, RunbookCall(105, qualified: true), memberHandle);
            SourceRead delayed;
            RenewalInput oldAccess;
            try
            {
                delayed = await hold.Accepted.Task.WaitAsync(ct);
                Assert.Equal((sharedServer.Id, memberId.Value, 2), (delayed.Server, delayed.Session, delayed.Ordinal));
                Assert.Equal(delayed, Assert.Single(Observations().Except(beforeClosure)));
                Assert.False(pending.IsCompleted);
                await CloseAssignmentAsync();
                await AssertMemberDeniedAsync(404);
                oldAccess = await ReadLiveRenewalInputAsync(reader, old.Tokens.Access!, TokenTypeIdentifiers.AccessToken, employee.Id);
                await AssertRegisteredOwnerRecoveryPassAsync(old.Opening, space.OrganizationId!.Value, memberHandle, memberId,
                    memberReceiver, unopenedHandle, unopenedId, ct);
                Assert.False(pending.IsCompleted);
                Assert.DoesNotContain(delayed, sharedSource.IssuedReads);
            }
            finally { hold.Release.TrySetResult(); }

            AssertEmptyRunbookResponse(404, await pending);
            Assert.Contains(delayed, sharedSource.IssuedReads);
            Assert.True(receipts.Add(delayed.Receipt));
            var afterClosure = Observations();
            await AssertMemberDeniedAsync(401);
            Assert.Empty((await ReadServicesAsync(employee)).Catalog);
            await AssertRenewalFamilyRetiredAsync(reader, oldAccess);
            AssertRenewalDenied(await RotateRenewalAsync(client, old.Tokens.Refresh!));
            Assert.Equal(afterClosure, Observations());

            await AssertReadAsync(ownerPath, ownerTokens.Access!, ownerHandle, sharedServer.Id, ownerId, 2, 106);
            await AssertReadAsync("/mcp", peerApproval.Tokens.Access!, peerHandle, sharedServer.Id, peerId, 2, 110);
            await AssertReadAsync("/mcp", independent.Tokens.Access!, colleagueHandle, colleagueServer.Id, colleagueId, 2, 107, colleagueDocument);
            await AssertReadAsync(personalPath, personalTokens.Access!, personalHandle, personalServer.Id, personalId, 2, 108, personalDocument);
            Assert.Equal(new[] { 1, 2 }, sharedSource.AcceptedReads.Where(read => read.Session == memberId.Value).Select(read => read.Ordinal));
            foreach (var receiver in new[] { ownerReceiver, peerReceiver, colleagueReceiver, personalReceiver })
                Assert.Equal(SessionStatus.Active, (await receiver.GetAsync()).Status);
            Assert.True(await peerApproval.Principal.CanDeliverAsync(ct));
            Assert.True(await independent.Principal.CanDeliverAsync(ct));
            var personal = await employee.Client.GetFromJsonAsync<SharingOverview>(Sharing, ct);
            Assert.NotNull(personal);
            Assert.Equal(employee.Id, personal.AccountId);
            Assert.Equal(employee.PrivateSpaceId, Assert.Single(personal.OwnedSpaces).SpaceId);
            await using var committed = Database(reader);
            Assert.Equal(old.Opening.Pin.ActivationId, await committed.Set<MemberInvalidationProgress>()
                .AsNoTracking().Select(i => i.ActivationId).SingleAsync(ct));
            Assert.Null(await committed.Set<MemberActivation>().AsNoTracking()
                .Where(a => a.Id == old.Opening.Pin.ActivationId).Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        }, readerCluster: routes.Cluster);
    }

    private static async Task<ISpaceMcpAggregatorGrain> OpenRunbookOwnerAsync(SpaceMcpPrincipal principal, McpServer server,
        string handle, SessionId backendId, SessionGrain receiver, EfMetadataRepository repository, ReviewClock clock,
        Func<string, string, string, CancellationToken, Task<string?>> forward, CancellationToken ct)
    {
        Assert.Equal(principal.SpaceId, server.SpaceId);
        // Seed the same pre-existing owner grant used in the admission tests.
        var grant = new Grant
        {
            Id = GrantId.New(), SpaceId = principal.SpaceId, ConsumerId = principal.ConsumerIdentity,
            McpServerId = server.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(server),
            ApprovedByUserId = principal.Owner, ApprovedAt = clock.Now
        };
        await repository.UpsertGrantAsync(grant, ct);
        await ReceiveAsync(receiver, new RelaySession
        {
            Id = backendId, SpaceId = principal.SpaceId, ConsumerId = principal.ConsumerIdentity,
            GrantId = grant.Id, McpServerId = server.Id, ClientNodeId = SessionAdmission.AggregatorSentinelNodeId,
            PublisherNodeId = server.PublisherNodeId, HomeGatewayId = GatewayId.New(),
            AgentConnectionId = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle)
        });
        return await MemberCatalogTests.RunbookFixtureAsync(principal, server, backendId.Value,
            repository, null, forward);
    }

    private static JsonObject ControlDocument(string title, string marker) => new()
    {
        ["title"] = title,
        ["marker"] = marker,
        ["document"] = $"# {title}\n\nFixture: {marker}\n\nThis document is read-only."
    };

    private static JsonNode AssertSuccessfulRunbookRpc((int Status, byte[] Body) response, int id)
    {
        Assert.Equal(200, response.Status);
        var envelope = JsonNode.Parse(response.Body)!;
        Assert.Equal("2.0", envelope["jsonrpc"]!.GetValue<string>());
        Assert.Equal(id, envelope["id"]!.GetValue<int>());
        Assert.Null(envelope["error"]);
        return Assert.IsType<JsonObject>(envelope["result"]);
    }

    private static void AssertEmptyRunbookResponse(int expectedStatus, (int Status, byte[] Body) response)
    {
        Assert.Equal(expectedStatus, response.Status);
        Assert.Empty(response.Body);
    }

    private sealed record SourceRead(McpServerId Server, string Session, int Ordinal, string Receipt);

    private sealed class HeldSourceRead(string session, int ordinal)
    {
        internal TaskCompletionSource<SourceRead> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Matches(SourceRead read) => read.Session == session && read.Ordinal == ordinal;
    }

    // A publisher double with its own read observations. Only the wire response leaves it.
    private sealed class RunbookSource(McpServerId server, JsonNode document)
    {
        private readonly string _runMarker = Guid.NewGuid().ToString("N");
        private readonly ConcurrentDictionary<string, int> _ordinals = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<SourceRead> _accepted = new();
        private readonly ConcurrentQueue<SourceRead> _issued = new();
        private HeldSourceRead? _hold;

        internal SourceRead[] AcceptedReads => _accepted.ToArray();
        internal SourceRead[] IssuedReads => _issued.ToArray();

        internal HeldSourceRead HoldRead(string session, int ordinal) => _hold = new(session, ordinal);

        internal async Task<string?> ReceiveAsync(string sessionId, string frame, CancellationToken ct)
        {
            var request = JsonRpcMessage.Parse(frame.Trim());
            switch (request.Method)
            {
                case "initialize":
                    return JsonRpcMessage.Result(request.Id, """{"capabilities":{"tools":{}}}""") + "\n";
                case "notifications/initialized":
                    Assert.True(request.IsNotification);
                    return null;
                case "tools/list":
                    return JsonRpcMessage.Result(request.Id, SyntheticRunbooks.ToolList) + "\n";
                case "tools/call" when request.Id is not null && SyntheticRunbooks.Matches(request.Params):
                    break;
                default:
                    throw new InvalidOperationException("The synthetic source accepts only the rollback runbook read.");
            }

            var ordinal = _ordinals.AddOrUpdate(sessionId, 1, (_, current) => current + 1);
            var read = new SourceRead(server, sessionId, ordinal, $"{_runMarker}:{Guid.NewGuid():N}");
            _accepted.Enqueue(read);
            if (_hold is { } hold && hold.Matches(read))
            {
                hold.Accepted.SetResult(read);
                await hold.Release.Task.WaitAsync(ct);
            }

            var result = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = document.ToJsonString() }),
                ["structuredContent"] = document.DeepClone(),
                ["_meta"] = new JsonObject { ["sourceReceipt"] = read.Receipt }
            };
            var reply = JsonRpcMessage.Result(request.Id, result.ToJsonString()) + "\n";
            _issued.Enqueue(read);
            return reply;
        }
    }
}
