using System.Collections.Concurrent;
using System.Net;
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
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("initialize")]
    [InlineData("tools/call")]
    public Task ServiceHttpQueueRechecksAfterWithdrawalAndPreservesSeparateConnections(string hold) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var employee = await OpenHttpDispatchSessionAsync(opening);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            using var transport = new HttpQueueTransport(hold);
            var captured = Channel.CreateUnbounded<(ConnectionId Connection, GatewayToNodeMessage Reply)>();
            var responses = InvalidationFake<IRelayBackplane>((method, args) =>
            {
                if (method.Name != nameof(IRelayBackplane.PublishToConnectionAsync))
                    throw new NotSupportedException(method.Name);
                return Task.FromResult(captured.Writer.TryWrite(((ConnectionId)args![0]!, (GatewayToNodeMessage)args[1]!)));
            });
            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var routes = new SessionRoutingTable(responses, null!, inspector,
                _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
                NullLogger<SessionRoutingTable>.Instance);
            var factory = InvalidationFake<IGrainFactory>((method, args) =>
                method.Name == nameof(IGrainFactory.GetGrain) && args?[0] is string key
                    ? Receiver(opening, new SessionId(key))
                    : throw new NotSupportedException(method.Name));
            var proxy = new HttpMcpProxyGrain(new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority),
                null!, transport, routes, factory, NullLogger<HttpMcpProxyGrain>.Instance);
            SetReceiverContext(proxy, InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
                ? GrainId.Create("http-proxy", employee.McpServerId.Value)
                : throw new NotSupportedException(method.Name)));
            await proxy.OnActivateAsync(ct);

            void Read(RelaySession session, int id, ConnectionId? connection = null) =>
                proxy.EnqueueFrame(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    jsonrpc = "2.0", id, method = "tools/call",
                    @params = new { name = "get_runbook", arguments = new { slug = "release-rollback" } }
                }), connection ?? session.AgentConnectionId, session.Id);

            async Task Expect(RelaySession session, int id, bool allowed)
            {
                var (connection, message) = await captured.Reader.ReadAsync(ct);
                Assert.Equal(session.AgentConnectionId, connection);
                Assert.Equal(session.Id.Value, message.Frame.SessionId);
                var reply = JsonNode.Parse(message.Frame.Ciphertext.ToByteArray())!;
                Assert.Equal(id, reply["id"]!.GetValue<int>());
                if (allowed)
                {
                    Assert.Null(reply["error"]);
                    Assert.Equal(AdmissionSourceName, reply["result"]!["content"]![0]!["text"]!.GetValue<string>());
                }
                else
                {
                    Assert.Null(reply["result"]);
                    Assert.Equal(-32000, reply["error"]!["code"]!.GetValue<int>());
                }
            }

            try
            {
                Read(employee, 10);
                await transport.Entered.Task.WaitAsync(ct);
                Read(employee, 11);
                await opening.Withdraw();
                transport.Resume.TrySetResult();
                // A call already sent cannot be retracted. Its pending reply and
                // the second queued call both lose permission before handoff.
                var (connection, terminal) = await captured.Reader.ReadAsync(ct);
                Assert.Equal(employee.AgentConnectionId, connection);
                var close = Assert.IsType<CloseSession>(terminal.CloseSession);
                Assert.Equal(employee.Id.Value, close.SessionId);
                Assert.Equal("upstream_notifications_unavailable", close.Reason);
                var (closed, receipt) = await ReadAdmissionReceiverAsync(opening, employee.Id);
                Assert.Equal(SessionStatus.Closed, Assert.IsType<SessionRecord>(closed).Status);
                Assert.True(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                string[] before = hold == "initialize" ? ["initialize"] : ["initialize", "notifications/initialized", "tools/call"];
                Assert.Equal(before, transport.Sent.ToArray());

                Read(owner, 20);
                await Expect(owner, 20, true);
                // A foreign connection must not borrow an authorized worker.
                // A subsequent legitimate frame is a FIFO barrier for this check.
                Read(owner, 21, employee.AgentConnectionId);
                Read(owner, 22);
                await Expect(owner, 22, true);
                var replacement = await OpenHttpDispatchSessionAsync(await opening.Reapprove());
                Read(employee, 12);
                await Expect(employee, 12, false);
                Read(replacement, 30);
                await Expect(replacement, 30, true);
                Assert.Equal(before.Concat(["initialize", "notifications/initialized", "tools/call", "tools/call",
                    "initialize", "notifications/initialized", "tools/call"]), transport.Sent.ToArray());
            }
            finally
            {
                transport.Resume.TrySetResult();
                await proxy.OnDeactivateAsync(default, CancellationToken.None);
            }
        });

    private sealed class HttpQueueTransport(string hold) : HttpMessageHandler, IOutboundHttpClientFactory
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Sent { get; } = new();
        public HttpClient CreateClient(string purposeLabel) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsByteArrayAsync(ct))!;
            var method = body["method"]!.GetValue<string>();
            Sent.Enqueue(method);
            if (method == hold && Entered.TrySetResult()) await Resume.Task.WaitAsync(ct);
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var result = method == "initialize"
                ? """{"protocolVersion":"2025-06-18","capabilities":{}}"""
                : RunbookResult;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{body["id"]}},"result":{{result}}}""")
            };
        }
    }
}
