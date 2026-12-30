using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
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

    [Theory]
    [InlineData("during the pause")]
    [InlineData("before the ping")]
    public Task ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn(string withdrawn) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var gets = 0;
            using var transport = new NotificationsHttpTransport(getResponse: async (_, _) =>
            {
                // After the third failure the hub asks whether requests still work.
                if (++gets == 3 && withdrawn == "before the ping") await opening.Withdraw();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                async Task PassAsync(int seconds)
                {
                    var pause = TimeSpan.FromSeconds(seconds);
                    await clock.WaitForTimerAsync(pause, probe.Token);
                    // Nothing is open in a pause, so it takes no place from other sessions.
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                    opening.Clock.Now += pause;
                    clock.Advance(pause);
                }

                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                await PassAsync(1);
                await PassAsync(2);
                var sent = new List<string> { "initialize:10", "notifications/initialized", "GET", "GET", "GET" };
                if (withdrawn == "during the pause")
                {
                    await clock.WaitForTimerAsync(TimeSpan.FromSeconds(4), probe.Token);
                    probe.ListTools(employee, 11);
                    var answer = await probe.ReadFrame(employee);
                    Assert.Equal(11, answer["id"]!.GetValue<int>());
                    AssertRunbookToolList(answer["result"], qualified: false);
                    await opening.Withdraw();
                    await PassAsync(4);
                    sent.AddRange(["ping", "tools/list"]);
                }

                await probe.ExpectClosedAsync(opening, employee);
                Assert.Equal(sent, transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("tools/list")]
    [InlineData("ping")]
    public Task ServiceHttpSessionEndedByTheServerSendsNothingMore(string endedOn) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var transport = new NotificationsHttpTransport(endedOn: endedOn, getResponse: (_, _) =>
                Task.FromResult(new HttpResponseMessage(endedOn == "ping" ? HttpStatusCode.NotFound : HttpStatusCode.MethodNotAllowed)));

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                probe.Initialize(employee, 10);
                Assert.Equal(10, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                probe.Initialized(employee);
                if (endedOn == "tools/list")
                {
                    probe.ListTools(employee, 11);
                    Assert.Equal(11, (await probe.ReadFrame(employee))["id"]!.GetValue<int>());
                }
                // Two pauses lead to the third refused GET, and that one to the ping.
                foreach (var pause in endedOn == "ping" ? [1, 2] : Array.Empty<int>())
                {
                    await clock.WaitForTimerAsync(TimeSpan.FromSeconds(pause), probe.Token);
                    opening.Clock.Now += TimeSpan.FromSeconds(pause);
                    clock.Advance(TimeSpan.FromSeconds(pause));
                }

                await probe.ExpectClosedAsync(opening, employee, "upstream_session_ended");
                var sent = transport.Sent.ToArray();
                Assert.Equal(endedOn == "notifications/initialized"
                    ? ["initialize:10", "notifications/initialized"]
                    : ["initialize:10", "notifications/initialized", endedOn], sent.Where(s => s != "GET"));
                // The GET runs beside the queue, so nothing is certain about it during a request.
                if (endedOn != "tools/list") Assert.Equal(endedOn == "ping" ? 3 : 0, sent.Count(s => s == "GET"));

                // A late request is refused by the hub itself.
                probe.ListTools(employee, 12);
                var refusal = await probe.ReadFrame(employee);
                Assert.Equal(12, refusal["id"]!.GetValue<int>());
                Assert.Equal("MCP server is not available.", refusal["error"]!["message"]!.GetValue<string>());
                Assert.Equal(sent, transport.Sent);
                probe.AssertEmpty();
            });
        });

    [Fact]
    public Task ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var listening = NewStopSignal();
            var retried = NewStopSignal();
            var failGet = NewStopSignal();
            var writing = NewStopSignal();
            var release = NewStopSignal();
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list", getResponse: async (_, ct) =>
            {
                if (!listening.TrySetResult()) retried.TrySetResult();
                await failGet.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            async Task HoldReplyAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection != session.AgentConnectionId || message.Frame is not { } frame ||
                    JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() != 11) return;
                writing.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            await WithNotificationProxyAsync(opening, opening.Authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                await listening.Task.WaitAsync(ct);
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                try
                {
                    probe.ListTools(session, 11);
                    await writing.Task.WaitAsync(ct);
                    failGet.TrySetResult();
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var retry = clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), wait.Token);
                    var first = await Task.WhenAny(stopped, retry).WaitAsync(ct);
                    wait.Cancel();
                    if (first == retry)
                    {
                        opening.Clock.Now += TimeSpan.FromSeconds(1);
                        clock.Advance(TimeSpan.FromSeconds(1));
                    }
                    await Task.WhenAny(stopped, retried.Task).WaitAsync(ct);
                    Assert.False(retried.Task.IsCompleted, "Another GET was sent before the last reply returned.");
                    await stopped;
                    Assert.Equal(32, probe.AvailableNotificationSlots);
                }
                finally
                {
                    failGet.TrySetResult();
                    release.TrySetResult();
                }
                var last = await probe.ReadFrame(session);
                Assert.Equal(11, last["id"]!.GetValue<int>());
                Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            }, beforePublish: HoldReplyAsync);
        });

    [Fact]
    public Task ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var checking = NewStopSignal();
            var releaseCheck = NewStopSignal();
            var releaseReply = NewStopSignal();
            var authority = new AfterHttpDispatchLeaseRead(opening.Authority, async token =>
            {
                checking.TrySetResult();
                await releaseCheck.Task.WaitAsync(token);
            });
            using var transport = new NotificationsHttpTransport(endedOn: "tools/list");
            async Task HoldReplyAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
            {
                if (connection == session.AgentConnectionId && message.Frame is { } frame &&
                    JsonNode.Parse(frame.Ciphertext.ToByteArray())?["id"]?.GetValue<int>() == 11)
                    await releaseReply.Task.WaitAsync(ct);
            }

            await WithNotificationProxyAsync(opening, authority, transport, new IdleNotificationClock(opening.Clock.Now),
                async probe =>
                {
                    var ct = probe.Token;
                    probe.Initialize(session, 10);
                    Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                    probe.Initialized(session);
                    try
                    {
                        await checking.Task.WaitAsync(ct);
                        var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                        probe.ListTools(session, 11);
                        await stopped.WaitAsync(ct);
                        Assert.Equal(32, probe.AvailableNotificationSlots);
                    }
                    finally
                    {
                        releaseCheck.TrySetResult();
                        releaseReply.TrySetResult();
                    }
                    var last = await probe.ReadFrame(session);
                    Assert.Equal(11, last["id"]!.GetValue<int>());
                    Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.Equal(["initialize:10", "notifications/initialized", "tools/list"], transport.Sent.ToArray());
                    probe.AssertEmpty();
                }, beforePublish: HoldReplyAsync);
        });

    [Fact]
    public Task ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var stream = new IdleNotificationStream();
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/list");
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                await stream.WaitForReadAsync(ct);
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                clock.Advance(elapsed);
                authority.Hold = () => transport.Sent.Contains("tools/list");
                try
                {
                    probe.ListTools(session, 11);
                    await authority.Held.Task.WaitAsync(ct);
                    await stopped.WaitAsync(ct);
                    // Past the former stream's deadline, still inside the reply's own window.
                    clock.Advance(MemberDispatchProtocol.Lifetime - elapsed / 2);
                }
                finally { authority.Resume.TrySetResult(); }
                var last = await probe.ReadFrame(session);
                Assert.Equal(11, last["id"]!.GetValue<int>());
                Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                probe.AssertEmpty();
            });
        });

    private static async Task WithNotificationProxyAsync(ApprovedOpening opening, IMemberSessionAuthority authority,
        NotificationsHttpTransport transport, TimeProvider clock, Func<NotificationProbe, Task> run,
        Func<ConnectionId, GatewayToNodeMessage, CancellationToken, Task>? beforePublish = null,
        ConnectionId? localConnection = null, TimeSpan? scenarioTimeout = null)
    {
        var repository = new EfMetadataRepository(opening.ReceiverDatabases, authority);
        var captured = Channel.CreateUnbounded<(ConnectionId Connection, GatewayToNodeMessage Message)>();
        async Task<bool> PublishAsync(ConnectionId connection, GatewayToNodeMessage message, CancellationToken ct)
        {
            if (beforePublish is not null) await beforePublish(connection, message, ct);
            return captured.Writer.TryWrite((connection, message));
        }
        var backplane = InvalidationFake<IRelayBackplane>((method, args) =>
        {
            if (method.Name == nameof(IRelayBackplane.SubscribeConnectionAsync) && localConnection is { } local)
                return new NullRelayBackplane().SubscribeConnectionAsync(local,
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
        await using var routes = new SessionRoutingTable(backplane, null!, inspector,
            Session, _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance);
        var proxy = new HttpMcpProxyGrain(repository, null!, transport, routes, grainFactory,
            NullLogger<HttpMcpProxyGrain>.Instance) { NotificationClock = clock };
        SetReceiverContext(proxy, InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("http-proxy", opening.Target.Server.Id.Value)
            : throw new NotSupportedException(method.Name)));
        using var timeout = new CancellationTokenSource(scenarioTimeout ?? TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        if (localConnection is { } id)
            await routes.RegisterAgentStreamAsync(id, new NotificationWriter((message, token) =>
                PublishAsync(id, message, token)), ct);
        await proxy.OnActivateAsync(ct);

        try { await run(new NotificationProbe(proxy, captured.Reader, ct)); }
        finally { await proxy.OnDeactivateAsync(default, CancellationToken.None); }
    }

    private sealed class NotificationWriter(Func<GatewayToNodeMessage, CancellationToken, Task> write)
        : Grpc.Core.IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public Grpc.Core.WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => write(message, CancellationToken.None);
        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken ct) => write(message, ct);
    }

    private sealed class NotificationProbe(HttpMcpProxyGrain proxy,
        ChannelReader<(ConnectionId Connection, GatewayToNodeMessage Message)> captured, CancellationToken ct)
    {
        public HttpMcpProxyGrain Proxy => proxy;
        public CancellationToken Token => ct;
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

        public async Task ExpectClosedAsync(ApprovedOpening opening, RelaySession employee,
            string reason = "upstream_notifications_unavailable")
        {
            var (closedConnection, message) = await captured.ReadAsync(ct);
            Assert.Equal(employee.AgentConnectionId, closedConnection);
            var close = Assert.IsType<Korat.Relay.V1.CloseSession>(message.CloseSession);
            Assert.Equal(employee.Id.Value, close.SessionId);
            Assert.Equal(reason, close.Reason);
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
        string? endedOn = null)
        : HttpMessageHandler, IOutboundHttpClientFactory
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        private int _createdClients;
        public HttpClient CreateClient(string purposeLabel) => clientDisposed is null
            ? new HttpClient(this, disposeHandler: false)
            : new TrackedNotificationHttpClient(this, Interlocked.Increment(ref _createdClients), clientDisposed);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Sent.Enqueue("GET");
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
            var method = body["method"]!.GetValue<string>();
            // The hub's own ping has a text id, so that it cannot meet one of the app's.
            var id = method == "ping" ? null : body["id"]?.GetValue<int>();
            Sent.Enqueue(method == "initialize" ? $"initialize:{id}" : method);
            if ((getResponse is not null || endedOn is not null) && method != "initialize")
                Assert.Equal("upstream-10", request.Headers.GetValues("Mcp-Session-Id").Single());
            if (beforePostResponse is not null) await beforePostResponse(id, ct);
            if (method == endedOn) return new(HttpStatusCode.NotFound);
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = method switch
            {
                "initialize" when id == 10 || openStream is not null => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{}}""",
                "ping" => "{}",
                "tools/list" => SyntheticRunbooks.ToolList,
                "tools/call" when SyntheticRunbooks.Matches(body["params"]) => RunbookResult,
                _ => throw new NotSupportedException(method)
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{body["id"]!.ToJsonString()}},"result":{{result}}}""")
            };
            if (method == "initialize" && (openStream is not null || getResponse is not null || endedOn is not null))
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
