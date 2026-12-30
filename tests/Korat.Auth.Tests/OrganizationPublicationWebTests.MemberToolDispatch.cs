using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Domain.Entities;
using Korat.Persistence;
using Korat.Cloud.Gateways;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Korat.Cloud.Mcp.Space;
using Korat.GrainInterfaces;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberToolChoiceSurvivesOnlyAnUnchangedQueue(bool change) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            using var stream = new EndableNotificationStream();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport = new NotificationsHttpTransport(_ => stream, beforePostResponse: async (id, token) =>
            {
                if (id != 12) return;
                started.TrySetResult();
                await resume.Task.WaitAsync(token);
            });
            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                var ct = probe.Token;
                probe.Initialize(session, 10);
                Assert.Equal(10, (await probe.ReadFrame(session))["id"]!.GetValue<int>());
                probe.Initialized(session);
                Assert.True(await stream.WaitForReadAsync(ct));
                async Task<MemberToolWorkerStamp> ReadWorker() =>
                    Assert.IsType<MemberToolWorkerStamp>(await probe.Proxy.ReadMemberToolStampAsync(
                        session.Id.Value, session.AgentConnectionId.Value, opening.Pin.ActivationId, opening.Pin.GrantId, ct));
                var before = await ReadWorker();
                probe.ListTools(session, 11);
                var listing = await probe.ReadFrame(session);
                Assert.Equal("get_runbook", listing["result"]!["tools"]![0]!["name"]!.GetValue<string>());
                Assert.Equal(before, await ReadWorker());

                // Use the production route and receiver, with only the HTTP endpoint and return
                // backplane faked. A recorded observation is bound to this exact live session.
                await using var table = ObservedRoute(opening, session, probe);
                try
                {
                    await SendObservedRunbookAsync(opening, session, table, before, 12, ct);
                    await started.Task.WaitAsync(ct);
                    await SendObservedRunbookAsync(opening, session, table, before, 13, ct);
                    Assert.Single(transport.Sent, x => x == "tools/call");
                    if (change)
                    {
                        Assert.True(stream.SendChange());
                        var notice = await probe.ReadFrame(session);
                        Assert.Equal("notifications/tools/list_changed", notice["method"]!.GetValue<string>());
                        Assert.NotEqual(before.ChangeVersion, (await ReadWorker()).ChangeVersion);
                    }
                    else Assert.Equal(before, await ReadWorker());
                }
                finally { resume.TrySetResult(); }

                foreach (var id in new[] { 12, 13 })
                {
                    var reply = await probe.ReadFrame(session);
                    Assert.Equal(id, reply["id"]!.GetValue<int>());
                    if (change)
                    {
                        Assert.Null(reply["result"]);
                        Assert.Equal(-32000, reply["error"]!["code"]!.GetValue<int>());
                    }
                    else AssertRunbookResult(reply["result"]);
                }
                if (change)
                {
                    Assert.Single(transport.Sent, x => x == "tools/call");
                    var fresh = await ReadWorker();
                    probe.ListTools(session, 14);
                    AssertRunbookToolList((await probe.ReadFrame(session))["result"], qualified: false);
                    Assert.Equal(fresh, await ReadWorker());
                    await SendObservedRunbookAsync(opening, session, table, fresh, 15, ct);
                    var reply = await probe.ReadFrame(session);
                    Assert.Equal(15, reply["id"]!.GetValue<int>());
                    AssertRunbookResult(reply["result"]);
                }
                Assert.Equal(2, transport.Sent.Count(x => x == "tools/call"));
                probe.AssertEmpty();
            }, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });

    [Fact]
    public Task MemberToolPublishedObservationReachesWorkerBeforeNotificationDelivery() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var receiver = await ReserveReceiverAsync(opening, handle, default);
            Assert.True(await receiver.StartAsync(default));
            var id = SessionId.New();
            Assert.True(await opening.BackendAsync(handle, id));
            var repository = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority,
                new MemberHttpCoverage(Enabled: true));
            var session = await ReceiveAsync(Receiver(repository, id), ReceiverRequest(opening, handle, id));
            using var stream = new EndableNotificationStream();
            using var transport = new NotificationsHttpTransport(_ => stream);
            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                var ct = probe.Token;
                await using var table = ObservedRoute(opening, session, probe);
                var (grain, backend) = MemberCatalogTests.ObservedDispatchSource(opening.Pin, opening.Consumer,
                    opening.Policy, receiver, id, session.AgentConnectionId, table,
                    new MemberToolObserver(opening.ReaderScopes), token => probe.Proxy.ReadMemberToolStampAsync(
                        id.Value, session.AgentConnectionId.Value, opening.Pin.ActivationId, opening.Pin.GrantId, token));
                async Task ReturnFrameAsync()
                {
                    var response = await probe.ReadFrame(session);
                    await backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"), 0, ct);
                }
                ToolObservationForward(backend) = async (_, frame, _) =>
                {
                    var bytes = frame.Ciphertext.ToByteArray();
                    var request = JsonNode.Parse(bytes)!;
                    Assert.NotEqual("tools/call", request["method"]?.GetValue<string>());
                    probe.Proxy.EnqueueFrame(bytes, session.AgentConnectionId, session.Id);
                    if (request["id"] is not null) await ReturnFrameAsync();
                    return FrameForwardOutcome.Delivered;
                };
                await backend.InitializeAsync(ct);
                Assert.True(await stream.WaitForReadAsync(ct));
                await MemberCatalogTests.PublishObservedDispatchAsync(grain, backend, ct);
                var call = grain.DispatchToolCallAsync(ReadRunbook);
                await ReturnFrameAsync();
                var first = JsonNode.Parse((await call.WaitAsync(ct)).Response!)!;
                Assert.Equal(2, first["id"]!.GetValue<int>());
                AssertRunbookResult(first["result"]);

                // Hold the notification on the return leg. The catalog has not heard of
                // this change yet. The worker must still refuse the old selection.
                Assert.True(stream.SendChange());
                var held = await probe.ReadFrame(session);
                Assert.Equal("notifications/tools/list_changed", held["method"]!.GetValue<string>());
                var pending = grain.DispatchAsync(RunbookCall(3, qualified: true));
                await ReturnFrameAsync();
                var declined = JsonNode.Parse((await pending.WaitAsync(ct))!)!;
                Assert.Equal(3, declined["id"]!.GetValue<int>());
                Assert.Equal(-32000, declined["error"]!["code"]!.GetValue<int>());
                Assert.Null(declined["result"]);
                Assert.Single(transport.Sent, x => x == "tools/call");

                // The mismatch requests ordinary discovery even if the notification
                // never arrives. Listing can report unavailable while the read runs.
                const string list = """{"jsonrpc":"2.0","id":31,"method":"tools/list"}""";
                var catalog = JsonNode.Parse((await grain.DispatchAsync(list).WaitAsync(ct))!)!;
                while (catalog["error"] is not null)
                {
                    Assert.Equal(-32000, catalog["error"]!["code"]!.GetValue<int>());
                    await backend.ToolWatch!.Settled.WaitAsync(ct);
                    catalog = JsonNode.Parse((await grain.DispatchAsync(list).WaitAsync(ct))!)!;
                }
                AssertRunbookToolList(catalog["result"], qualified: true);
                Assert.Equal(2, transport.Sent.Count(x => x == "tools/list"));
                var fresh = grain.DispatchAsync(RunbookCall(32, qualified: true));
                await ReturnFrameAsync();
                var recovered = JsonNode.Parse((await fresh.WaitAsync(ct))!)!;
                Assert.Equal(32, recovered["id"]!.GetValue<int>());
                AssertRunbookResult(recovered["result"]);

                // Losing the route must retire the dead backend without reopening it
                // for this request, even if the local catalog has not changed yet.
                Assert.True(backend.IsAlive);
                table.CloseSession(id);
                var lost = JsonNode.Parse((await grain.DispatchAsync(RunbookCall(4, qualified: true)).WaitAsync(ct))!)!;
                Assert.Equal(4, lost["id"]!.GetValue<int>());
                Assert.Equal(-32000, lost["error"]!["code"]!.GetValue<int>());
                Assert.False(backend.IsAlive);
                await backend.ToolWatch!.Settled.WaitAsync(ct);
                Assert.Equal(2, transport.Sent.Count(x => x == "tools/list"));
                Assert.Equal(2, transport.Sent.Count(x => x == "tools/call"));
                probe.AssertEmpty();
            }, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });

    private static async Task SendObservedRunbookAsync(ApprovedOpening opening, RelaySession session,
        SessionRoutingTable table, MemberToolWorkerStamp worker, int id, CancellationToken ct)
    {
        var stamp = new MemberToolDispatchStamp(opening.Pin.ServerId, session.Id.Value,
            session.AgentConnectionId.Value, opening.Consumer.Value, opening.Pin.ActivationId,
            opening.Pin.GrantId, "get_runbook", worker);
        var frame = new RelayFrame
        {
            SessionId = session.Id.Value,
            Direction = "client_to_server",
            Ciphertext = ByteString.CopyFromUtf8(RunbookCall(id, qualified: false))
        };
        Assert.Equal(FrameForwardOutcome.Delivered, await table.ForwardFrameWithOutcomeAsync(
            session.ClientNodeId, frame, ct, memberAuthorized: true, memberTool: stamp));
    }

    private static SessionRoutingTable ObservedRoute(ApprovedOpening opening, RelaySession session, NotificationProbe probe,
        bool queuedReads = false)
    {
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        var empty = InvalidationFake<ISessionRouteResolver>((_, _) => Task.FromResult<SessionRouteInfo?>(null));
        var table = new SessionRoutingTable(new NullRelayBackplane(), empty, inspector,
            key => Receiver(opening, new SessionId(key)), _ => queuedReads ? probe.Restricted.Proxy : probe.Proxy,
            NullLogger<SessionRoutingTable>.Instance);
        table.OpenSession(session.Id, session.ClientNodeId, session.PublisherNodeId, session.McpServerId,
            session.SpaceId, session.AgentConnectionId, isHttpCloud: true);
        return table;
    }
}
