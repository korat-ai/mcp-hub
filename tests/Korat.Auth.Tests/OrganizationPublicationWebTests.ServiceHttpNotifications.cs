using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Orleans;
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("GET")]
    [InlineData("reconnect")]
    public Task ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch(string stage) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            // Count POSTs, GETs and response handoffs. Lease checks use CheckPublisherAsync separately.
            var (deniedCheck, employeeHttp) = stage switch
            {
                "notifications/initialized" => (3, new[] { "initialize:10" }),
                "GET" => (4, new[] { "initialize:10", "notifications/initialized" }),
                "reconnect" => (6, new[] { "initialize:10", "notifications/initialized", "GET" }),
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            };
            using var transport = new NotificationsHttpTransport();
            var authority = new NotificationsDispatchFault(opening.Authority, employee.Id, deniedCheck, transport,
                denyWithoutException: stage == "notifications/initialized");
            await WithNotificationProxyAsync(opening, authority, transport, TimeProvider.System, async probe =>
            {
                probe.Initialize(owner, 20);
                Assert.Equal(20, (await probe.ReadFrame(owner))["id"]!.GetValue<int>());
                probe.Initialized(owner);
                probe.ListTools(owner, 21);
                Assert.IsType<JsonArray>((await probe.ReadFrame(owner))["result"]!["tools"]);
                var throughFailure = new[] { "initialize:20", "notifications/initialized", "tools/list" }
                    .Concat(employeeHttp).ToArray();

                probe.Initialize(employee, 10);
                var init = await probe.ReadFrame(employee);
                Assert.Equal(10, init["id"]!.GetValue<int>());
                Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
                probe.Initialized(employee);
                Assert.Equal(throughFailure, await authority.SentBeforeFault.Task.WaitAsync(probe.Token));
                if (stage == "reconnect")
                    Assert.Equal("notifications/tools/list_changed", (await probe.ReadFrame(employee))["method"]!.GetValue<string>());

                await probe.ExpectClosedAsync(opening, employee);
                Assert.Equal(throughFailure, transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);

                probe.ListTools(owner, 22);
                var result = await probe.ReadFrame(owner);
                Assert.Equal(22, result["id"]!.GetValue<int>());
                Assert.Null(result["error"]);
                AssertRunbookToolList(result["result"], qualified: false);
                var (stillActive, _) = await ReadAdmissionReceiverAsync(opening, owner.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(stillActive).Status);
                probe.AssertEmpty();
                Assert.Equal(throughFailure.Append("tools/list"), transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);
            });
        });

    private static async Task WithNotificationProxyAsync(ApprovedOpening opening, IMemberSessionAuthority authority,
        IOutboundHttpClientFactory transport, TimeProvider clock, Func<NotificationProbe, Task> run,
        Func<ConnectionId, GatewayToNodeMessage, CancellationToken, Task>? beforePublish = null,
        ConnectionId? localConnection = null, TimeSpan? scenarioTimeout = null,
        MemberToolStreams? toolStreams = null, Func<GatewayToNodeMessage, bool>? dropPublish = null,
        ILogger<HttpMcpProxyGrain>? logger = null, IServiceScopeFactory? actionScopes = null,
        ActionTransferNetwork? network = null)
    {
        var repository = new EfMetadataRepository(opening.ReceiverDatabases, authority);
        var captured = Channel.CreateUnbounded<(ConnectionId Connection, GatewayToNodeMessage Message)>();
        async Task<bool> PublishAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
        {
            if (beforePublish is not null) await beforePublish(connection, message, ct);
            if (dropPublish?.Invoke(message) == true) return false;
            return captured.Writer.TryWrite((connection, message));
        }
        var backplane = InvalidationFake<IRelayBackplane>((method, args) =>
        {
            if (method.Name == nameof(IRelayBackplane.SubscribeConnectionAsync))
                return new NullRelayBackplane().SubscribeConnectionAsync((ConnectionId)args![0]!,
                    (Func<GatewayToNodeMessage, CancellationToken, Task>)args![1]!, (CancellationToken)args[2]!);
            if (method.Name != nameof(IRelayBackplane.PublishToConnectionAsync))
                throw new NotSupportedException(method.Name);
            var connection = (ConnectionId)args![0]!;
            if (localConnection == connection)
                throw new InvalidOperationException("Expected the registered local writer.");
            return PublishAsync(connection, (GatewayToNodeMessage)args[1]!, (CancellationToken)args[2]!);
        });

        ISessionGrain Session(string key) => Receiver(opening, new SessionId(key));
        var grainFactory = InvalidationFake<IGrainFactory>((method, args) =>
            method.Name == nameof(IGrainFactory.GetGrain) && args?[0] is string key
                ? Session(key)
                : throw new NotSupportedException(method.Name));
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        await using var routes = new SessionRoutingTable(network?.Publisher ?? backplane, null!, inspector,
            Session, _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance, network?.SourceStore);
        if (network is not null) network.Sender = routes;
        var proxy = new HttpMcpProxyGrain(repository, null!, transport, routes, grainFactory,
            logger ?? NullLogger<HttpMcpProxyGrain>.Instance, toolStreams, actionScopes) { NotificationClock = clock };
        SetReceiverContext(proxy, InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("http-proxy", opening.Target.Server.Id.Value)
            : throw new NotSupportedException(method.Name)));
        using var timeout = new CancellationTokenSource(scenarioTimeout ?? TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        if (localConnection is { } id)
            await routes.RegisterAgentStreamAsync(id, new NotificationWriter((message, token) =>
                PublishAsync(id, message, token)), ct);
        await proxy.OnActivateAsync(ct);

        try { await run(new NotificationProbe(proxy, routes, captured.Reader, PublishAsync, ct, network)); }
        finally { await proxy.OnDeactivateAsync(default, CancellationToken.None); }
    }

    private sealed class NotificationWriter(Func<GatewayToNodeMessage, CancellationToken, Task> write)
        : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => write(message, CancellationToken.None);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) => write(message, ct);
    }

    private sealed class SyntheticActionReplyWriter(
        Func<GatewayToNodeMessage, CancellationToken, Task> write, QueuedReads queue)
        : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>, IMemberActionReplyWriter
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => write(message, CancellationToken.None);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) => write(message, ct);
        public Task<bool> WriteReplyAsync(MemberActionReply reply) => queue.RecordReplyAsync(reply);
    }

    private sealed class NotificationProbe(HttpMcpProxyGrain proxy, SessionRoutingTable routes,
        ChannelReader<(ConnectionId Connection, GatewayToNodeMessage Message)> captured,
        Func<ConnectionId, GatewayToNodeMessage, CancellationToken, Task<bool>> publish, CancellationToken ct,
        ActionTransferNetwork? network = null)
    {
        public HttpMcpProxyGrain Proxy => proxy;
        internal SessionRoutingTable WorkerRoutes => routes;
        internal QueuedCallBoundary Restricted { get; } = new(proxy);
        public CancellationToken Token => ct;

        internal void SetOutputBudget(RelaySession session, long bytes) =>
            routes.OpenSession(session.Id, session.ClientNodeId, session.PublisherNodeId, session.McpServerId,
                session.SpaceId, session.AgentConnectionId, new() { SessionHardLimitBytes = bytes }, isHttpCloud: true);

        internal async Task ExpectOutputLimitAsync(RelaySession session, long bytes)
        {
            var (connection, message) = await captured.ReadAsync(ct);
            Assert.Equal(session.AgentConnectionId, connection);
            Assert.Equal(session.Id.Value, message.PayloadLimitExceeded.SessionId);
            Assert.Equal("session_hard_limit", message.PayloadLimitExceeded.LimitName);
            Assert.Equal((ulong)bytes, message.PayloadLimitExceeded.LimitBytes);
            var (closed, signal) = await captured.ReadAsync(ct);
            Assert.Equal(connection, closed);
            Assert.Equal(session.Id.Value, signal.CloseSession.SessionId);
            Assert.Equal("session_hard_limit", signal.CloseSession.Reason);
            AssertEmpty();
        }

        internal async Task<SessionRoutingTable.AgentStreamRegistration> RegisterReplyReceiverAsync(
            RelaySession session, MemberReceiverReservation receiver, QueuedReads queue, bool typed = true)
        {
            var originalAdmission = receiver.AdmitFrameAsync;
            Task WriteOrdinaryAsync(GatewayToNodeMessage message, CancellationToken token) =>
                publish(session.AgentConnectionId, message, token);
            Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage> writer = typed
                ? new SyntheticActionReplyWriter(WriteOrdinaryAsync, queue)
                : new NotificationWriter(WriteOrdinaryAsync);
            var registration = (network?.Recipient ?? routes).BeginMemberStreamRegistration(session.AgentConnectionId, writer,
                ct, receiver with
                {
                    AdmitFrameAsync = async (id, token) =>
                    {
                        if (queue.BeforeReplyAdmission is { } before) await before(token);
                        return await originalAdmission(id, token);
                    }
                });
            await registration.Registered.WaitAsync(ct);
            Assert.True(registration.TryBindBackend(session.Id.Value));
            if (network is not null) await network.ListenAsync(receiver.TransferTarget!.ReceiverId, ct);
            return registration;
        }

        public void AssertEmpty() => Assert.False(captured.TryRead(out _));
        public Task? NotificationCompletion(RelaySession session) => proxy.NotificationCompletion(session.Id);
        public int AvailableNotificationSlots => proxy.AvailableNotificationSlots;

        private void Enqueue(RelaySession session, string json) =>
            proxy.EnqueueFrame(Encoding.UTF8.GetBytes(json), session.AgentConnectionId, session.Id);

        public void Initialize(RelaySession session, int id) => Enqueue(session, $$"""
            {"jsonrpc":"2.0","id":{{id}},"method":"initialize","params":{
                "protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}
            }
            }
            """);

        public void Initialized(RelaySession session) =>
            Enqueue(session, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        public void ListTools(RelaySession session, int id) =>
            Enqueue(session, $$"""{"jsonrpc":"2.0","id":{{id}},"method":"tools/list"}""");

        public void ReadRunbook(RelaySession session, int id) =>
            Enqueue(session, RunbookCall(id, qualified: false));

        public async Task<JsonNode> ReadFrame(RelaySession session)
        {
            var (connection, message) = await captured.ReadAsync(ct);
            Assert.Equal(session.AgentConnectionId, connection);
            var frame = Assert.IsType<RelayFrame>(message.Frame);
            Assert.Equal(session.Id.Value, frame.SessionId);
            return JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
        }

        public async Task ExpectClosedAsync(ApprovedOpening opening, RelaySession employee)
        {
            var (closedConnection, message) = await captured.ReadAsync(ct);
            Assert.Equal(employee.AgentConnectionId, closedConnection);
            var close = Assert.IsType<Korat.Relay.V1.CloseSession>(message.CloseSession);
            Assert.Equal(employee.Id.Value, close.SessionId);
            Assert.Equal("upstream_notifications_unavailable", close.Reason);
            var (closed, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
            Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(closed).Status);
            Assert.Equal(SessionCloseReason.ServerUnavailable, closed!.CloseReason);
            Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
        }
    }

    private sealed class NotificationsDispatchFault(IMemberSessionAuthority inner, SessionId denied, int deniedCheck,
        NotificationsHttpTransport transport, bool denyWithoutException) : IMemberSessionAuthority
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource<string[]> SentBeforeFault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
            inner.CheckPublisherAsync(db, session, ct);

        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct)
        {
            if (session.Id != denied || opening || Interlocked.Increment(ref _calls) < deniedCheck)
                return inner.CheckAsync(db, session, opening, ct);

            SentBeforeFault.TrySetResult(transport.Sent.ToArray());
            if (denyWithoutException) return Task.FromResult<Func<bool>?>(null);
            return Task.FromException<Func<bool>?>(new NpgsqlException("Synthetic notification authority read failure."));
        }
    }

    private sealed class NotificationsHttpTransport(Func<string, Stream>? openStream = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? getResponse = null,
        Func<int?, CancellationToken, Task>? beforePostResponse = null, Action<int>? clientDisposed = null,
        Func<CancellationToken, Task>? beforeGet = null, Func<JsonNode, string>? listTools = null,
        Action<HttpRequestMessage, JsonNode?>? inspect = null)
        : HttpMessageHandler, IOutboundHttpClientFactory
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public ConcurrentQueue<string> Sent { get; } = new();
        public bool ChangeOnCall { get; set; }
        public int? OverrideCallResponseId { get; set; }
        public string? OverrideCallResult { get; set; }
        public Func<int?, JsonNode>? OverrideCallError { get; set; }
        private int _createdClients;
        public HttpClient CreateClient(string purposeLabel) => clientDisposed is null
            ? new HttpClient(this, disposeHandler: false)
            : new TrackedNotificationHttpClient(this, Interlocked.Increment(ref _createdClients), clientDisposed);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (request.Method == HttpMethod.Get)
            {
                inspect?.Invoke(request, null);
                Sent.Enqueue("GET");
                if (beforeGet is not null) await beforeGet(ct);
                if (getResponse is not null) return await getResponse(request, ct);
                if (openStream is not null)
                {
                    var stream = openStream(request.Headers.GetValues("Mcp-Session-Id").Single());
                    var content = new StreamContent(stream);
                    content.Headers.ContentType = new("text/event-stream");
                    return new(HttpStatusCode.OK) { Content = content };
                }
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JsonNode.Parse(await request.Content!.ReadAsByteArrayAsync(ct))!;
            inspect?.Invoke(request, body);
            var method = body["method"]!.GetValue<string>();
            var id = body["id"]?.GetValue<int>();
            Sent.Enqueue(method == "initialize" ? $"initialize:{id}" : method);
            if (getResponse is not null && method != "initialize")
                Assert.Equal("upstream-10", request.Headers.GetValues("Mcp-Session-Id").Single());
            if (beforePostResponse is not null) await beforePostResponse(id, ct);
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = method switch
            {
                "initialize" when id == 10 || openStream is not null => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{}}""",
                "tools/list" => listTools?.Invoke(body) ?? SyntheticRunbooks.ToolList,
                "tools/call" when SyntheticRunbooks.Matches(body["params"]) => OverrideCallResult ?? RunbookResult,
                _ => throw new NotSupportedException(method)
            };

            if (ChangeOnCall && method == "tools/call")
            {
                var sse = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n" +
                    "data: " + $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""" + "\n\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            if (method == "tools/call" && OverrideCallResponseId is { } replacement) id = replacement;
            if (method == "tools/call" && OverrideCallError is { } error)
            {
                var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error(id) };
                return new(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) };
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""")
            };
            if (method == "initialize" && (openStream is not null || getResponse is not null))
                response.Headers.Add("Mcp-Session-Id", $"upstream-{id}");
            return response;
        }
    }

    private sealed class TrackedNotificationHttpClient(HttpMessageHandler handler, int client, Action<int> disposed)
        : HttpClient(handler, disposeHandler: false)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) disposed(client);
        }
    }

    private sealed class NotificationsNoopSink : IMcpToolCallSink
    {
        public void Record(in ToolCallEvent toolCall) { }
    }
}
