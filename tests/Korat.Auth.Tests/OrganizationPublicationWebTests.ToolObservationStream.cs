using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Korat.Relay.V1;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_forwardFrame")]
    private static extern ref Func<NodeId, RelayFrame, CancellationToken, Task<FrameForwardOutcome>>
        ToolObservationForward(SpaceBackendSession backend);

    private sealed class EndableNotificationStream : Stream
    {
        private readonly Channel<bool> _reads = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _events = Channel.CreateUnbounded<bool>();

        public ValueTask<bool> WaitForReadAsync(CancellationToken ct) => _reads.Reader.ReadAsync(ct);
        public bool SendChange() => _events.Writer.TryWrite(true);
        public bool End() => _events.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reads.Writer.TryWrite(true);
            if (!await _events.Reader.WaitToReadAsync(cancellationToken)) return 0;
            await _events.Reader.ReadAsync(cancellationToken);
            ReadOnlySpan<byte> change = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n"u8;
            change.CopyTo(buffer.Span);
            return change.Length;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) End();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public Task ToolObservationBreaksContinuityAfterSuccessfulNotificationReconnect() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var witness = new MemberToolObserver(opening.WriterScopes);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var backend = new SpaceBackendSession(null!, NodeId.New(), opening.Pin.ServerId, "docs", session.Id.Value,
                async (_, _, ct) =>
                {
                    var permission = await store.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target, ct);
                    return permission?.Invoke() == true;
                }) { ToolWatch = new MemberToolWatch(observer, scope) };

            using var first = new EndableNotificationStream();
            using var second = new EndableNotificationStream();
            var gets = 0;
            using var transport = new NotificationsHttpTransport(_ => Interlocked.Increment(ref gets) == 1 ? first : second);
            await WithNotificationProxyAsync(opening, opening.Authority, transport, TimeProvider.System, async probe =>
            {
                var ct = probe.Token;
                Task Inbound(JsonNode result) =>
                    backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(result.ToJsonString() + "\n"), 0, ct);

                ToolObservationForward(backend) = async (_, frame, _) =>
                {
                    Assert.Equal(session.Id.Value, frame.SessionId);
                    var bytes = frame.Ciphertext.ToByteArray();
                    var message = JsonNode.Parse(bytes)!;
                    probe.Proxy.EnqueueFrame(bytes, session.AgentConnectionId, session.Id);
                    if (message["id"] is not null)
                    {
                        var result = await probe.ReadFrame(session);
                        if (message["method"]!.GetValue<string>() == "tools/list")
                            AssertRunbookToolList(result["result"], qualified: false);
                        await Inbound(result);
                    }
                    return FrameForwardOutcome.Delivered;
                };

                async Task<MemberToolReading> Discover()
                {
                    var listing = await backend.ReadToolListingAsync(forMember: true, ct);
                    Assert.Equal("get_runbook", Assert.Single(listing.Tools).OriginalName);
                    var reading = await witness.ReadAsync(scope, ct);
                    Assert.Equal(MemberToolStatus.Current, reading.Status);
                    Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(reading.SnapshotId));
                    var snapshot = Assert.IsType<MemberToolSnapshot>(reading.Snapshot);
                    Assert.Equal(1, snapshot.Count);
                    Assert.True(JsonNode.DeepEquals(SyntheticRunbooks.Load()["tool"],
                        JsonNode.Parse(snapshot.DefinitionOf("get_runbook")!.Value.GetRawText())));
                    Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(snapshot.GenerationOf("get_runbook")));
                    return reading;
                }

                async Task Notify(EndableNotificationStream stream)
                {
                    Assert.True(stream.SendChange());
                    var change = await probe.ReadFrame(session);
                    Assert.Equal("notifications/tools/list_changed", change["method"]!.GetValue<string>());
                    await Inbound(change);
                    await stream.WaitForReadAsync(ct);
                }

                async Task AssertActiveSession()
                {
                    Assert.True(backend.IsAlive);
                    var (row, receipt) = await ReadAdmissionReceiverAsync(opening, session.Id);
                    Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
                    Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
                }

                await backend.InitializeAsync(ct);
                await first.WaitForReadAsync(ct);
                var initial = await Discover();
                var generation = initial.Snapshot!.GenerationOf("get_runbook");

                // One list_changed on an uninterrupted stream preserves the unchanged tool.
                await Notify(first);
                var unchanged = await Discover();
                Assert.Equal(initial.SnapshotId, unchanged.SnapshotId);
                Assert.Equal(generation, unchanged.Snapshot!.GenerationOf("get_runbook"));
                Assert.Equal(1, Volatile.Read(ref gets));

                // A successful reconnect has already lost continuity, even before the
                // new stream emits a notification or the backend refreshes its listing.
                Assert.True(first.End());
                await second.WaitForReadAsync(ct);
                Assert.Equal(2, Volatile.Read(ref gets));
                probe.AssertEmpty();
                await AssertActiveSession();
                var disconnected = await witness.ReadAsync(scope, ct);
                Assert.Equal(MemberToolStatus.Unavailable, disconnected.Status);
                Assert.Null(disconnected.SnapshotId);
                Assert.Null(disconnected.Snapshot);

                await Notify(second);
                var reconnected = await Discover();
                Assert.NotEqual(initial.SnapshotId, reconnected.SnapshotId);
                Assert.NotEqual(generation, reconnected.Snapshot!.GenerationOf("get_runbook"));

                // Normal comparison must resume on the same new stream.
                await Notify(second);
                var stable = await Discover();
                Assert.Equal(reconnected.SnapshotId, stable.SnapshotId);
                Assert.Equal(reconnected.Snapshot.GenerationOf("get_runbook"), stable.Snapshot!.GenerationOf("get_runbook"));
                var response = await backend.SendRequestAsync("tools/call", new JsonObject
                {
                    ["name"] = "get_runbook",
                    ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" }
                }, ct, SpaceBackendSession.ToolCallTimeout);
                var callResult = JsonNode.Parse(response.Raw())!;
                Assert.Null(callResult["error"]);
                AssertRunbookResult(callResult["result"]);
                Assert.Equal(2, Volatile.Read(ref gets));
                Assert.Single(transport.Sent, request => request.StartsWith("initialize:", StringComparison.Ordinal));
                Assert.Equal(4, transport.Sent.Count(request => request == "tools/list"));
                Assert.Equal(1, transport.Sent.Count(request => request == "tools/call"));
                await AssertActiveSession();
                probe.AssertEmpty();
            }, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });
}
