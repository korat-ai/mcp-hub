using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    [Theory]
    [InlineData("complete-empty")]
    [InlineData("duplicate")]
    [InlineData("unavailable")]
    public async Task FirstMemberListingDistinguishesConfirmedEmptyFromUnavailable(string listing)
    {
        var target = Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        await using var routing = OpeningRoutingTable();
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        var admission = OpeningStub<ISessionAdmission>((_, _) =>
            Task.FromResult<AdmissionResult>(new AdmissionResult.Opened(new(OpeningBackendSession), new("gateway"), false)));
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission);
        var sent = new List<string?>();
        policy.Read = () =>
        {
            if (Backends(grain).TryGetValue(OpeningBackendSession, out var backend))
                Forward(backend) = ReplyAsync;
            return Task.FromResult<MemberServiceTarget?>(target);
        };
        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        try
        {
            var response = JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
            Assert.Equal(["initialize", "notifications/initialized", "tools/list"], sent);
            if (listing == "complete-empty")
            {
                Assert.Null(response["error"]);
                Assert.Empty(response["result"]!["tools"]!.AsArray());
            }
            else
            {
                Assert.Null(response["result"]);
                Assert.Equal(-32000, response["error"]!["code"]!.GetValue<int>());
                Assert.DoesNotContain("get_runbook", response.ToJsonString());
            }
        }
        finally { await grain.TerminateAsync().WaitAsync(TestTimeout); }

        async Task<FrameForwardOutcome> ReplyAsync(NodeId _, RelayFrame frame, CancellationToken ct)
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8());
            sent.Add(request.Method);
            if (request.Method == "notifications/initialized") return FrameForwardOutcome.Delivered;
            if (request.Method == "tools/list" && listing == "unavailable") return FrameForwardOutcome.Rejected;
            var result = request.Method == "initialize" ? """{"capabilities":{"tools":{}}}"""
                : listing == "complete-empty" ? """{"tools":[]}"""
                : """{"tools":[{"name":"get_runbook"},{"name":"get_runbook"}]}""";
            var reply = OpeningReplyFrame();
            reply.Frame.Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n");
            return await routing.SendToConnectionAsync(connection, reply, ct)
                ? FrameForwardOutcome.Delivered : FrameForwardOutcome.Rejected;
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task QueuedMemberCallRequiresSameToolDefinitionAfterReopen(bool observed, bool retry, bool changed) =>
        ExerciseMemberReopenAsync(observed, retry, changed, revisionChanged: false, http: false);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public Task MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(bool observed, bool retry, bool revisionChanged) =>
        ExerciseMemberReopenAsync(observed, retry, changed: false, revisionChanged, http: true);

    [Theory]
    [InlineData(false, "unchanged")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "definition")]
    [InlineData(true, "definition")]
    [InlineData(false, "revision")]
    [InlineData(true, "revision")]
    [InlineData(false, "lost-stamp")]
    [InlineData(true, "lost-stamp")]
    [InlineData(false, "ready-during-check")]
    [InlineData(true, "ready-during-check")]
    [InlineData(false, "changed-during-check")]
    [InlineData(true, "changed-during-check")]
    public Task MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(bool observed, string transition) =>
        ExerciseMemberReopenAsync(observed, retry: false, changed: transition is "definition" or "changed-during-check",
            revisionChanged: transition == "revision", http: true, freshObservation: true, loseStamp: transition == "lost-stamp",
            readyDuringCheck: transition is "ready-during-check" or "changed-during-check");

    private async Task ExerciseMemberReopenAsync(bool observed, bool retry, bool changed, bool revisionChanged, bool http,
        bool freshObservation = false, bool loseStamp = false, bool readyDuringCheck = false)
    {
        const string firstSession = "synthetic-tool-first";
        const string secondSession = "synthetic-tool-reopened";
        const string syntheticTitle = "Synthetic release rollback runbook";
        var startup = new[] { "initialize", "notifications/initialized", "tools/list" };
        var target = http ? ActionHttpTarget("service") : Target("service", "Runbooks");
        var pin = Pin(target);
        var policy = new Policy(pin, target) { Reserve = (_, _, _, _) => Task.FromResult(true) };
        if (freshObservation)
            policy.Receiver = policy.Receiver with { TransferTarget = new(OpeningHandle, Guid.NewGuid()) };
        var connection = SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle);
        await using var routing = OpeningRoutingTable();
        var admissions = new List<(McpServerId Server, ConsumerPrincipal Principal)>();
        var reopenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reopen = new TaskCompletionSource<AdmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = OpeningStub<ISessionAdmission>((method, args) =>
        {
            Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
            admissions.Add((Assert.IsType<McpServerId>(args![0]), Assert.IsType<ConsumerPrincipal>(args[1])));
            if (admissions.Count == 1)
                return Task.FromResult<AdmissionResult>(Opened(firstSession));
            Assert.Equal(2, admissions.Count);
            reopenStarted.SetResult();
            return reopen.Task.WaitAsync(TestTimeout);
        });
        var repository = OpeningStub<IMetadataRepository>((method, _) => method.Name == nameof(IMetadataRepository.GetSessionAsync)
            ? Task.FromResult<RelaySession?>(null) : throw new NotSupportedException(method.Name));
        var terminator = new SessionTerminator(routing, repository, _ => throw new InvalidOperationException("Unexpected synthetic session grain."),
            NullLogger<SessionTerminator>.Instance);
        var grain = OpeningFixture(policy, OpeningHandle, routing, _ => Task.CompletedTask, admission, terminator: terminator);
        var received = new List<(string Session, string? Method)>();
        var offered = new List<(string Session, string? Method)>();
        var authorityStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthority = new TaskCompletionSource<MemberServiceTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdAuthority = false;
        var firstList = ToolList("Original synthetic output schema");
        var secondList = firstList;
        var worker = DispatchWorker();
        var liveWorker = true;
        var witnessedOffers = new List<MemberToolDispatchStamp>();
        var ordinaryToolOffers = 0;

        // Only the publisher transport and authority storage are in-memory doubles.
        // The grain still performs real admission, catalog discovery and lazy reopening.
        policy.Read = () =>
        {
            foreach (var backend in Backends(grain).Values)
                Forward(backend) = SendAsync;
            if (!holdAuthority) return Task.FromResult<MemberServiceTarget?>(target);
            holdAuthority = false;
            authorityStarted.SetResult();
            return releaseAuthority.Task.WaitAsync(TestTimeout);
        };

        await grain.InitializeMemberAsync(OpeningContext, pin, "{}").WaitAsync(TestTimeout);
        var firstCatalog = await PublicCatalogAsync();
        Assert.Equal("runbooks__get_runbook", Assert.Single(firstCatalog["tools"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Null(firstCatalog["tools"]![0]!["outputSchema"]);
        Assert.Equal(startup, Methods(received, firstSession));
        var registration = DispatchRegistration(grain);
        var delivery = Delivery(grain);

        try
        {
            if (freshObservation)
            {
                // Another request starts the normal open while this activation is idle. Wrap
                // its shared completion task so that the first waiter sees the installed new
                // observation. Only the observer store is synthetic, the open and listing are real.
                await grain.OnDeliveryAsync(firstSession, [], 0, "Completed").WaitAsync(TestTimeout);
                Assert.Empty(Backends(grain));
                Assert.Null(DispatchWitness(grain));
                Assert.NotNull(registration?.TransferTarget);
                Assert.True(Catalog(grain).TryResolve("runbooks__get_runbook", out _));
                var descriptor = new BackendServer(target.Server.Id, target.Server.DisplayName, target.Server.IsAsserted, Granted: true);
                var opening = OpenReopen(grain, descriptor, OpeningContext with { Member = pin }, CancellationToken.None);
                ReopenTasks(grain).Add((pin.ServerId, null), InstallObservationAsync(opening));
            }

            // In the ordinary idle-close case, the caller has entered dispatch and is waiting
            // at its first authority read. The retry case lets the first offer fail undelivered.
            holdAuthority = !retry && (!freshObservation || readyDuringCheck);
            var queued = CallAsync(41);
            if (freshObservation)
            {
                if (readyDuringCheck)
                {
                    await authorityStarted.Task.WaitAsync(TestTimeout);
                    Assert.Empty(policy.ActionReopens);
                }
                else Assert.Null(Assert.Single(policy.ActionReopens).SessionId);
                Assert.Empty(policy.ActionSelections);
                Assert.Same(registration, DispatchRegistration(grain));
                Assert.Same(delivery, Delivery(grain));
            }
            if (!retry && !freshObservation)
            {
                await authorityStarted.Task.WaitAsync(TestTimeout);
                Assert.False(queued.IsCompleted);
                Assert.Equal(startup, Methods(received, firstSession));
                await grain.OnDeliveryAsync(firstSession, [], 0, "Completed").WaitAsync(TestTimeout);
                Assert.Empty(Backends(grain));
                if (http)
                {
                    Assert.True(JsonNode.DeepEquals(firstCatalog, await PublicCatalogAsync()));
                    Assert.Single(admissions);
                    Assert.Null(policy.ActionLists.Last().SessionId);
                    policy.ActionsAvailable = false;
                    var unavailable = JsonNode.Parse((await grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
                    Assert.Null(unavailable["result"]);
                    Assert.NotNull(unavailable["error"]);
                    Assert.Single(admissions);
                    policy.ActionsAvailable = true;
                }
                releaseAuthority.SetResult(target);
            }
            await reopenStarted.Task.WaitAsync(TestTimeout);
            Assert.False(queued.IsCompleted);
            Assert.Equal(startup, Methods(received, firstSession));
            Assert.Empty(Methods(received, secondSession));
            Assert.Equal(retry ? [.. startup, "tools/call"] : startup, Methods(offered, firstSession));

            if (changed) secondList = ToolList("Updated synthetic output schema");
            if (revisionChanged) policy.ActionRevision = Guid.NewGuid();
            reopen.SetResult(Opened(secondSession));
            if (readyDuringCheck)
            {
                // Complete the other request's shared open before our first
                // service check returns. No action has yet been selected.
                var openings = ReopenTasks(grain);
                var completed = await openings[(pin.ServerId, null)].WaitAsync(TestTimeout);
                Assert.Equal(SpaceMcpToolCallReason.Completed, completed);
                Assert.True(openings.Remove((pin.ServerId, null)));
                Assert.False(queued.IsCompleted);
                Assert.Empty(policy.ActionSelections);
                Assert.Empty(witnessedOffers);
                releaseAuthority.SetResult(target);
            }
            var result = await queued.WaitAsync(TestTimeout);
            if (readyDuringCheck && !changed) Assert.Null(Assert.Single(policy.ActionReopens).SessionId);
            var envelope = JsonNode.Parse(result.Response!)!;
            Assert.Equal(41, envelope["id"]!.GetValue<int>());
            Assert.Equal(changed || revisionChanged ? startup : [.. startup, "tools/call"], Methods(received, secondSession));
            Assert.Equal(Methods(received, secondSession), Methods(offered, secondSession));
            if (changed || revisionChanged || loseStamp)
            {
                Assert.NotNull(envelope["error"]);
                Assert.Null(envelope["result"]);
                Assert.DoesNotContain("synthetic output schema", result.Response!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(syntheticTitle, result.Response!);
                if (observed) Assert.NotEqual(SpaceMcpToolCallReason.Completed, result.Reason);
            }
            else
            {
                Assert.Equal(syntheticTitle, envelope["result"]!["content"]![0]!["text"]!.GetValue<string>());
                if (observed) Assert.Equal(SpaceMcpToolCallReason.Completed, result.Reason);
            }

            if (freshObservation)
            {
                Assert.Equal(0, ordinaryToolOffers);
                Assert.Equal(changed || revisionChanged ? 0 : 1, witnessedOffers.Count);
                Assert.All(witnessedOffers, stamp => Assert.Equal(ExpectedStamp(), stamp));
                Assert.Equal(secondSession, Assert.Single(Backends(grain)).Key);
                Assert.Same(registration, DispatchRegistration(grain));
                Assert.Same(delivery, Delivery(grain));
                liveWorker = true;
            }

            // Output schema is not exposed by the public catalog formatter. Nevertheless a
            // fresh request can use the newly cataloged operation under the original grant.
            Assert.True(JsonNode.DeepEquals(firstCatalog, await PublicCatalogAsync()));
            var fresh = await CallAsync(42).WaitAsync(TestTimeout);
            var freshEnvelope = JsonNode.Parse(fresh.Response!)!;
            Assert.Equal(42, freshEnvelope["id"]!.GetValue<int>());
            Assert.Equal(syntheticTitle, freshEnvelope["result"]!["content"]![0]!["text"]!.GetValue<string>());
            if (observed) Assert.Equal(SpaceMcpToolCallReason.Completed, fresh.Reason);
            Assert.Equal(changed || revisionChanged ? [.. startup, "tools/call"] : [.. startup, "tools/call", "tools/call"],
                Methods(received, secondSession));
            Assert.Equal(Methods(received, secondSession), Methods(offered, secondSession));
            Assert.Equal(2, admissions.Count);
            if (freshObservation)
            {
                Assert.Equal(0, ordinaryToolOffers);
                Assert.Equal(changed || revisionChanged ? 1 : 2, witnessedOffers.Count);
                Assert.All(witnessedOffers, stamp => Assert.Equal(ExpectedStamp(), stamp));
                var freshTicket = policy.ActionSelections.Last();
                Assert.Equal(secondSession, freshTicket.Admission.SessionId);
                Assert.Equal("get_runbook", freshTicket.Name);
                Assert.Equal(policy.ActionRevision, freshTicket.Revision);
                Assert.Equal(pin, freshTicket.Scope.Pin);
                Assert.Equal(ConsumerId, freshTicket.Scope.Consumer);
                Assert.Same(registration, DispatchRegistration(grain));
                Assert.Same(delivery, Delivery(grain));
            }
            Assert.All(admissions, call =>
            {
                Assert.Equal(target.Server.Id, call.Server);
                Assert.Equal(pin, call.Principal.Member);
                Assert.Equal(OpeningHandle, call.Principal.MemberHandle);
            });
            Assert.Equal(pin, (await grain.GetBindingAsync())!.Member);
            Assert.All(policy.Calls, call => Assert.Equal((pin, ConsumerId, SpaceId, target.Server.Id), call));
            Assert.Equal((pin, ConsumerId, OpeningHandle), Assert.Single(policy.Reservations));
        }
        finally
        {
            releaseAuthority.TrySetResult(target);
            reopen.TrySetResult(Opened(secondSession));
            await grain.TerminateAsync().WaitAsync(TestTimeout);
        }

        static AdmissionResult Opened(string session) => new AdmissionResult.Opened(new(session), new("gateway"), false);

        static string ToolList(string description)
        {
            var catalog = JsonNode.Parse(SyntheticRunbooks.ToolList)!;
            catalog["tools"]![0]!["outputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = description,
                ["properties"] = new JsonObject { ["title"] = new JsonObject { ["type"] = "string" } },
            };
            return catalog.ToJsonString();
        }

        static string?[] Methods(List<(string Session, string? Method)> frames, string session) =>
            frames.Where(frame => frame.Session == session).Select(frame => frame.Method).ToArray();

        async Task<JsonNode> PublicCatalogAsync()
        {
            var response = await grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout);
            return JsonNode.Parse(response!)!["result"]!;
        }

        async Task<SpaceMcpToolCallResult> CallAsync(int id)
        {
            var json = JsonRpcMessage.Request(id, "tools/call", new JsonObject
            {
                ["name"] = "runbooks__get_runbook",
                ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" },
            });
            return observed ? await grain.DispatchToolCallAsync(json) : new(await grain.DispatchAsync(json), default);
        }

        MemberToolDispatchStamp ExpectedStamp() => new(pin.ServerId, secondSession, connection.Value, ConsumerId.Value,
            pin.ActivationId, pin.GrantId, "get_runbook", worker);

        async Task<SpaceMcpToolCallReason> InstallObservationAsync(Task<SpaceMcpToolCallReason> opening)
        {
            var result = await opening;
            Assert.Equal(SpaceMcpToolCallReason.Completed, result);
            var backend = Backends(grain)[secondSession];
            Assert.Same(registration, DispatchRegistration(grain));
            Assert.Same(delivery, Delivery(grain));
            var witness = InstallSyntheticDispatchObservation(grain, backend, connection, worker,
                _ => Task.FromResult<MemberToolWorkerStamp?>(liveWorker ? worker : null), preserveRegistration: true);
            var key = Assert.IsType<MemberToolWitnessKey>(witness.InstalledKey());
            Assert.Equal(worker, await grain.ReadMemberToolWitnessAsync(key, default));
            ForwardWitnessed(backend) = async (_, frame, stamp, token) =>
            {
                witnessedOffers.Add(stamp);
                if (loseStamp && witnessedOffers.Count == 1) liveWorker = false;
                return await ReplyAsync(frame, token);
            };
            return result;
        }

        Task<FrameForwardOutcome> SendAsync(NodeId _, RelayFrame frame, CancellationToken token)
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            if (freshObservation && request.Method == "tools/call") ordinaryToolOffers++;
            return ReplyAsync(frame, token);
        }

        async Task<FrameForwardOutcome> ReplyAsync(RelayFrame frame, CancellationToken token)
        {
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            offered.Add((frame.SessionId, request.Method));
            if (retry && frame.SessionId == firstSession && request.Method == "tools/call")
                return FrameForwardOutcome.PeerUnavailable;
            received.Add((frame.SessionId, request.Method));
            if (request.Method == "notifications/initialized") return FrameForwardOutcome.Delivered;
            var result = request.Method switch
            {
                "initialize" => """{"capabilities":{"tools":{}}}""",
                "tools/list" => frame.SessionId == firstSession ? firstList : secondList,
                "tools/call" when SyntheticRunbooks.Matches(request.Params) =>
                    """{"content":[{"type":"text","text":"Synthetic release rollback runbook"}]}""",
                _ => throw new InvalidOperationException("Unexpected synthetic runbook operation."),
            };
            var response = new GatewayToNodeMessage
            {
                Frame = new RelayFrame
                {
                    SessionId = frame.SessionId,
                    Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n"),
                },
            };
            return await routing.SendToConnectionAsync(connection, response, token)
                ? FrameForwardOutcome.Delivered : FrameForwardOutcome.Rejected;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OpenBackendAsync")]
    private static extern Task<SpaceMcpToolCallReason> OpenReopen(SpaceMcpAggregatorGrain grain, BackendServer descriptor,
        SpaceMcpSessionContext context, CancellationToken ct);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_backendOpenTasks")]
    private static extern ref Dictionary<(string ServerId, PersonalApproval? Approval), Task<SpaceMcpToolCallReason>>
        ReopenTasks(SpaceMcpAggregatorGrain grain);
}
