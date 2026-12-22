using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Mcp;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    private const string PersonalRead = "runbooks__get_runbook";
    private const string OtherPersonalRead = "guides__get_runbook";
    private const string PersonalAnswer = "Synthetic release rollback runbook";

    // The public grain entry points and the in-memory callback writer remain real. Only
    // storage, admission and the two read-only publisher implementations are synthetic.
    private sealed class PersonalOwnerSource : IAsyncDisposable
    {
        private readonly MemberServiceTarget _runbooks = Target("personal-runbooks", "Runbooks");
        private readonly MemberServiceTarget _guides = Target("personal-guides", "Guides");
        private readonly ConcurrentDictionary<McpServerId, Grant> _grants = new();
        private readonly ConcurrentDictionary<string, McpServerId> _sessions = new();
        private readonly ConcurrentQueue<(string Session, string? Method)> _received = new();
        private readonly ConcurrentQueue<(McpServerId Server, GrantId Grant, GrantId? Expected, string Session)> _admissions = new();
        private readonly NodeId _publisher = new("synthetic-personal-source");
        private readonly SessionRoutingTable _routing;
        private int _sequence;
        private TaskCompletionSource<(RelayFrame Frame, JsonRpcMessage Request)>? _pendingRead;

        public PersonalOwnerSource()
        {
            _grants[_runbooks.Server.Id] = _runbooks.Grant;
            _grants[_guides.Server.Id] = _guides.Grant;
            var servers = new[] { _runbooks.Server, _guides.Server };
            var space = OpeningStub<ISpaceGrain>((method, _) => method.Name == nameof(ISpaceGrain.ListMcpServersAsync)
                ? Task.FromResult<IReadOnlyList<McpServer>>(servers) : throw new NotSupportedException(method.Name));
            var cluster = OpeningStub<IClusterClient>((method, args) =>
            {
                Assert.Equal(nameof(IGrainFactory.GetGrain), method.Name);
                Assert.Equal(SpaceId.Value, args![0]);
                return space;
            });
            var repository = OpeningStub<IMetadataRepository>((method, args) => method.Name switch
            {
                nameof(IMetadataRepository.GetMcpServerAsync) => Task.FromResult<McpServer?>(
                    servers.Single(s => s.Id == Assert.IsType<McpServerId>(args![0]))),
                nameof(IMetadataRepository.GetActiveGrantAsync) => ReadGrant(args!),
                nameof(IMetadataRepository.GetSessionAsync) => Task.FromResult<RelaySession?>(null),
                _ => throw new NotSupportedException(method.Name),
            });
            var inspector = new McpToolCallInspector(OpeningStub<IMcpToolCallSink>((_, _) => null),
                NullLogger<McpToolCallInspector>.Instance);
            var accounting = OpeningStub<ISessionGrain>((method, _) => method.Name == nameof(ISessionGrain.RecordBytesAsync)
                ? Task.CompletedTask : throw new NotSupportedException(method.Name));
            _routing = new SessionRoutingTable(new NullRelayBackplane(), null!, inspector,
                _ => accounting, null!, NullLogger<SessionRoutingTable>.Instance);
            var admission = OpeningStub<ISessionAdmission>((method, args) =>
            {
                Assert.Equal(nameof(ISessionAdmission.AdmitAsync), method.Name);
                var server = Assert.IsType<McpServerId>(args![0]);
                var principal = Assert.IsType<ConsumerPrincipal>(args[1]);
                Assert.Null(principal.Member);
                Assert.Equal(ConsumerId, principal.ConsumerId);
                Assert.Equal(SpaceId, principal.ConsumerSpaceId);
                Assert.Equal(SpaceMcpConsumerIdentity.SyntheticConnectionId(OpeningHandle), principal.AgentConnectionId);
                if (server == _runbooks.Server.Id && HeldReadmission is { } held) return held;
                if (server == _runbooks.Server.Id && !RunbooksAvailable)
                    return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic source unavailable"));
                if (!_grants.TryGetValue(server, out var grant) || principal.ExpectedGrantId is { } expected && expected != grant.Id)
                    return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic approval unavailable"));
                var session = new SessionId("synthetic-personal-" + Interlocked.Increment(ref _sequence));
                _sessions[session.Value] = server;
                _admissions.Enqueue((server, grant.Id, principal.ExpectedGrantId, session.Value));
                _routing.OpenSession(session, principal.RequestingNodeId, _publisher, server, SpaceId, principal.AgentConnectionId);
                return Task.FromResult<AdmissionResult>(new AdmissionResult.Opened(session, new("gateway"), false)
                { AdmittedGrantId = grant.Id });
            });
            var terminator = new SessionTerminator(_routing, repository, _ => accounting, NullLogger<SessionTerminator>.Instance);
            Grain = OpeningFixture(null, OpeningHandle, _routing, _ => Task.CompletedTask, admission,
                terminator: terminator, cluster: cluster, repository: repository);
        }

        public bool RunbooksAvailable { get; set; } = true;
        public Task<AdmissionResult>? HeldReadmission { get; set; }
        public TaskCompletionSource<string>? DelayRunbookInitialization { get; set; }
        public Grant ActiveRunbookGrant => _grants[_runbooks.Server.Id];
        public Func<RelayFrame, Task>? BeforeReceive { get; set; }
        public Func<Task<Grant?>>? RunbookApprovalRead { get; set; }
        public SpaceMcpAggregatorGrain Grain { get; }
        public GrantId Approval => _grants[_runbooks.Server.Id].Id;
        public int RunbookCalls => CountCalls(_runbooks.Server.Id);
        public int GuideCalls => CountCalls(_guides.Server.Id);
        public int GuideAdmissions => _admissions.Count(a => a.Server == _guides.Server.Id);
        public string RunbookSession => _admissions.Last(a => a.Server == _runbooks.Server.Id).Session;
        public (GrantId Grant, GrantId? Expected)[] RunbookAdmissions => _admissions
            .Where(a => a.Server == _runbooks.Server.Id).Select(a => (a.Grant, a.Expected)).ToArray();

        public async Task InitializeAsync()
        {
            await _routing.RegisterStreamAsync(_publisher, new PersonalPublisher(ReceiveAsync), default);
            await Grain.InitializeAsync(OpeningContext, "{}").WaitAsync(TestTimeout);
        }

        public async Task<string[]> ListAsync()
        {
            var envelope = JsonNode.Parse((await Grain.DispatchAsync(Request("tools/list")).WaitAsync(TestTimeout))!)!;
            Assert.Null(envelope["error"]);
            return envelope["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
        }

        public async Task<SpaceMcpToolCallResult> CallAsync(bool observed, string tool = PersonalRead)
        {
            var json = JsonRpcMessage.Request(41, "tools/call", new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" },
            });
            return observed ? await Grain.DispatchToolCallAsync(json) : new(await Grain.DispatchAsync(json), default);
        }

        public void ReapproveRunbooks()
        {
            var old = _grants[_runbooks.Server.Id];
            old.Status = GrantStatus.Revoked;
            old.RevokedAt = DateTimeOffset.UtcNow;
            var replacement = new Grant
            {
                Id = new("replacement-personal-approval"),
                SpaceId = old.SpaceId, ConsumerId = old.ConsumerId, McpServerId = old.McpServerId,
                ApprovedDefinitionDigest = old.ApprovedDefinitionDigest,
            };
            _grants[_runbooks.Server.Id] = replacement;
        }

        public async Task IdleCloseAsync()
        {
            var session = RunbookSession;
            _routing.CloseSession(new SessionId(session));
            await Grain.OnDeliveryAsync(session, [], 0, "Completed").WaitAsync(TestTimeout);
        }

        public Task<(RelayFrame Frame, JsonRpcMessage Request)> HoldNextRunbookReply()
        {
            _pendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pendingRead.Task;
        }

        public async Task ReplyAsync(RelayFrame frame, JsonRpcMessage request, string result)
        {
            var message = new RelayFrame
            {
                SessionId = frame.SessionId, Direction = "server_to_client",
                Ciphertext = ByteString.CopyFromUtf8(JsonRpcMessage.Result(request.Id, result) + "\n"),
            };
            await _routing.ForwardFrameAsync(_publisher, message, default).WaitAsync(TestTimeout);
        }

        private Task<Grant?> ReadGrant(object?[] args)
        {
            Assert.Equal(SpaceId, Assert.IsType<SpaceId>(args[0]));
            Assert.Equal(ConsumerId, Assert.IsType<ConsumerId>(args[1]));
            var server = Assert.IsType<McpServerId>(args[2]);
            if (server == _runbooks.Server.Id && RunbookApprovalRead is { } read) return read();
            return Task.FromResult(_grants.TryGetValue(server, out var active) && active.Status == GrantStatus.Active ? active : null);
        }

        private int CountCalls(McpServerId id) => _received.Count(frame => _sessions[frame.Session] == id && frame.Method == "tools/call");

        private async Task ReceiveAsync(RelayFrame frame)
        {
            if (BeforeReceive is { } before) await before(frame);
            var request = JsonRpcMessage.Parse(frame.Ciphertext.ToStringUtf8().Trim());
            _received.Enqueue((frame.SessionId, request.Method));
            if (request.IsNotification) return;
            if (request.Method == "initialize" && _sessions[frame.SessionId] == _runbooks.Server.Id
                && DelayRunbookInitialization is { } waiting)
            {
                DelayRunbookInitialization = null;
                waiting.SetResult(frame.SessionId);
                return;
            }
            if (request.Method == "tools/call")
            {
                Assert.True(SyntheticRunbooks.Matches(request.Params));
                if (_sessions[frame.SessionId] == _runbooks.Server.Id && _pendingRead is { } pending)
                {
                    _pendingRead = null;
                    pending.SetResult((frame, request));
                    return;
                }
            }
            var result = request.Method switch
            {
                "initialize" => """{"capabilities":{"tools":{}}}""",
                "tools/list" => SyntheticRunbooks.ToolList,
                "tools/call" => PersonalAnswerJson,
                _ => throw new InvalidOperationException("Unexpected synthetic source operation."),
            };
            await ReplyAsync(frame, request, result);
        }

        public async ValueTask DisposeAsync()
        {
            await Grain.TerminateAsync().WaitAsync(TestTimeout);
            await _routing.DisposeAsync();
        }

        private sealed class PersonalPublisher(Func<RelayFrame, Task> receive) : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>
        {
            public Grpc.Core.WriteOptions? WriteOptions { get; set; }
            public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);
            public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) =>
                message.Frame is { } frame ? receive(frame) : Task.CompletedTask;
        }
    }

    private static string PersonalAnswerJson => new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = PersonalAnswer }),
    }.ToJsonString();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReconcileAsync")]
    private static extern Task ReconcilePersonalCatalog(SpaceMcpAggregatorGrain grain, CancellationToken ct);

    private static void AssertPersonalSuccess(SpaceMcpToolCallResult result, bool observed)
    {
        var envelope = JsonNode.Parse(result.Response!)!;
        Assert.Equal(41, envelope["id"]!.GetValue<int>());
        Assert.Null(envelope["error"]);
        Assert.Equal(PersonalAnswer, envelope["result"]!["content"]![0]!["text"]!.GetValue<string>());
        if (observed) Assert.Equal(SpaceMcpToolCallReason.Completed, result.Reason);
    }

    private static void AssertPersonalRejected(SpaceMcpToolCallResult result, bool observed)
    {
        var envelope = JsonNode.Parse(result.Response!)!;
        Assert.Equal(41, envelope["id"]!.GetValue<int>());
        Assert.Null(envelope["result"]);
        Assert.Contains(envelope["error"]!["code"]!.GetValue<int>(), new[] { -32000, -32601 });
        Assert.DoesNotContain(PersonalAnswer, result.Response!);
        if (observed) Assert.Contains(result.Reason, new[]
        {
            SpaceMcpToolCallReason.GrantUnavailable,
            SpaceMcpToolCallReason.BackendUnavailable,
            SpaceMcpToolCallReason.UnresolvedTool,
        });
    }
}
