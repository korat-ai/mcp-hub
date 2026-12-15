using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Korat.Relay.V1;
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
            var (deniedCheck, employeeHttp) = stage switch
            {
                "notifications/initialized" => (2, new[] { "initialize:10" }),
                "GET" => (3, new[] { "initialize:10", "notifications/initialized" }),
                "reconnect" => (4, new[] { "initialize:10", "notifications/initialized", "GET" }),
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            };
            using var transport = new NotificationsHttpTransport();
            var authority = new NotificationsDispatchFault(opening.Authority, employee.Id, deniedCheck, transport);
            var repository = new EfMetadataRepository(opening.ReceiverDatabases, authority);
            var captured = Channel.CreateUnbounded<(ConnectionId Connection, GatewayToNodeMessage Message)>();
            var backplane = InvalidationFake<IRelayBackplane>((method, args) =>
            {
                if (method.Name != nameof(IRelayBackplane.PublishToConnectionAsync))
                    throw new NotSupportedException(method.Name);
                return Task.FromResult(captured.Writer.TryWrite(((ConnectionId)args![0]!, (GatewayToNodeMessage)args[1]!)));
            });

            ISessionGrain Session(string key) => Receiver(opening, new SessionId(key));
            var grainFactory = InvalidationFake<IGrainFactory>((method, args) =>
                method.Name == nameof(IGrainFactory.GetGrain) && args?[0] is string key
                    ? Session(key)
                    : throw new NotSupportedException(method.Name));
            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var routes = new SessionRoutingTable(backplane, null!, inspector,
                Session, _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance);
            var proxy = new HttpMcpProxyGrain(repository, null!, transport, routes, grainFactory,
                NullLogger<HttpMcpProxyGrain>.Instance);
            SetReceiverContext(proxy, InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
                ? GrainId.Create("http-proxy", employee.McpServerId.Value)
                : throw new NotSupportedException(method.Name)));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            await proxy.OnActivateAsync(ct);

            void Enqueue(RelaySession session, string json) =>
                proxy.EnqueueFrame(Encoding.UTF8.GetBytes(json), session.AgentConnectionId, session.Id);

            void Initialize(RelaySession session, int id) => Enqueue(session, $$"""
                {"jsonrpc":"2.0","id":{{id}},"method":"initialize","params":{
                    "protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}
                }
                }
                """);

            void Initialized(RelaySession session) =>
                Enqueue(session, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

            void ListTools(RelaySession session, int id) =>
                Enqueue(session, $$"""{"jsonrpc":"2.0","id":{{id}},"method":"tools/list"}""");

            async Task<JsonNode> ReadFrame(RelaySession session)
            {
                var (connection, message) = await captured.Reader.ReadAsync(ct);
                Assert.Equal(session.AgentConnectionId, connection);
                var frame = Assert.IsType<RelayFrame>(message.Frame);
                Assert.Equal(session.Id.Value, frame.SessionId);
                return JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
            }

            try
            {
                Initialize(owner, 20);
                Assert.Equal(20, (await ReadFrame(owner))["id"]!.GetValue<int>());
                Initialized(owner);
                ListTools(owner, 21);
                Assert.IsType<JsonArray>((await ReadFrame(owner))["result"]!["tools"]);
                var throughFailure = new[] { "initialize:20", "notifications/initialized", "tools/list" }
                    .Concat(employeeHttp).ToArray();

                Initialize(employee, 10);
                var init = await ReadFrame(employee);
                Assert.Equal(10, init["id"]!.GetValue<int>());
                Assert.True(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
                Initialized(employee);
                Assert.Equal(throughFailure, await authority.SentBeforeFault.Task.WaitAsync(ct));
                if (stage == "reconnect")
                    Assert.Equal("notifications/tools/list_changed", (await ReadFrame(employee))["method"]!.GetValue<string>());

                var (closedConnection, message) = await captured.Reader.ReadAsync(ct);
                Assert.Equal(employee.AgentConnectionId, closedConnection);
                var close = Assert.IsType<Korat.Relay.V1.CloseSession>(message.CloseSession);
                Assert.Equal(employee.Id.Value, close.SessionId);
                Assert.Equal("upstream_notifications_unavailable", close.Reason);
                Assert.Equal(throughFailure, transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);

                var (closed, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
                Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(closed).Status);
                Assert.Equal(SessionCloseReason.ServerUnavailable, closed!.CloseReason);
                Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);

                ListTools(owner, 22);
                var result = await ReadFrame(owner);
                Assert.Equal(22, result["id"]!.GetValue<int>());
                Assert.IsType<JsonArray>(result["result"]!["tools"]);
                var (stillActive, _) = await ReadAdmissionReceiverAsync(opening, owner.Id);
                Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(stillActive).Status);
                Assert.False(captured.Reader.TryRead(out _));
                Assert.Equal(throughFailure.Append("tools/list"), transport.Sent.ToArray());
                Assert.Equal(deniedCheck, authority.Calls);
            }
            finally
            {
                await proxy.OnDeactivateAsync(default, CancellationToken.None);
            }
        });

    private sealed class NotificationsDispatchFault(IMemberSessionAuthority inner, SessionId denied, int deniedCheck,
        NotificationsHttpTransport transport) : IMemberSessionAuthority
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource<string[]> SentBeforeFault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct)
        {
            if (session.Id != denied || opening || Interlocked.Increment(ref _calls) < deniedCheck)
                return inner.CheckAsync(db, session, opening, ct);

            SentBeforeFault.TrySetResult(transport.Sent.ToArray());
            if (deniedCheck == 2) return Task.FromResult<Func<bool>?>(null);
            return Task.FromException<Func<bool>?>(new NpgsqlException("Synthetic notification authority read failure."));
        }
    }

    private sealed class NotificationsHttpTransport : HttpMessageHandler, IOutboundHttpClientFactory
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public HttpClient CreateClient(string purposeLabel) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Sent.Enqueue("GET");
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JsonNode.Parse(await request.Content!.ReadAsByteArrayAsync(ct))!;
            var method = body["method"]!.GetValue<string>();
            var id = body["id"]?.GetValue<int>();
            Sent.Enqueue(method == "initialize" ? $"initialize:{id}" : method);
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = method switch
            {
                "initialize" when id == 10 => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{}}""",
                "tools/list" => """{"tools":[]}""",
                _ => throw new NotSupportedException(method)
            };
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""")
            };
        }
    }

    private sealed class NotificationsNoopSink : IMcpToolCallSink
    {
        public void Record(in ToolCallEvent toolCall) { }
    }
}
