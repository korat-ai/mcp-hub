using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Mcp;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;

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
        WithToolObservationStreamAsync(async scenario =>
        {
            await scenario.WaitForReadAsync(scenario.First);
            var initial = await scenario.DiscoverAsync();

            // One list_changed on an uninterrupted stream preserves the unchanged tool.
            await scenario.NotifyAsync(scenario.First);
            AssertSameObservation(initial, await scenario.DiscoverAsync());
            Assert.Equal(1, scenario.OpenedGets);

            // A successful reconnect has already lost continuity, even before the
            // new stream emits a notification or the backend refreshes its listing.
            Assert.True(scenario.First.End());
            await scenario.WaitForReadAsync(scenario.Second);
            Assert.Equal(2, scenario.OpenedGets);
            await scenario.AssertActiveSessionAsync();
            await scenario.AssertUnavailableAsync();

            await scenario.NotifyAsync(scenario.Second);
            var reconnected = await scenario.DiscoverAsync();
            AssertNewObservation(initial, reconnected);

            // Normal comparison must resume on the same new stream.
            await scenario.NotifyAsync(scenario.Second);
            AssertSameObservation(reconnected, await scenario.DiscoverAsync());
            await scenario.ReadRunbookAsync();
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 2, listings: 4, calls: 1);
        });

    [Fact]
    public Task ToolObservationDropsEvidenceOnUndeliveredListChanged() =>
        CheckUndeliveredToolChangeAsync(local: false);

    [Fact]
    public Task ToolObservationLocalWriteCancelledOnListChanged() =>
        CheckUndeliveredToolChangeAsync(local: true);

    private static Task CheckUndeliveredToolChangeAsync(bool local) =>
        WithToolObservationStreamAsync(async scenario =>
        {
            await scenario.WaitForReadAsync(scenario.First);
            var initial = await scenario.DiscoverAsync();
            await scenario.NotifyAsync(scenario.First);
            AssertSameObservation(initial, await scenario.DiscoverAsync());

            // Reject delivery at a local writer or remote backplane, leaving the SSE reader
            // and the admitted backend session live.
            await scenario.DropNotificationAsync(scenario.First);
            Assert.Equal(1, scenario.OpenedGets);
            await scenario.AssertActiveSessionAsync();
            await scenario.AssertUnavailableAsync();

            var recovered = await scenario.DiscoverAsync();
            AssertNewObservation(initial, recovered);

            // The successful reconciliation reestablishes continuity on that GET.
            await scenario.NotifyAsync(scenario.First);
            AssertSameObservation(recovered, await scenario.DiscoverAsync());
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 1, listings: 4);
        }, local: local);

    [Fact]
    public Task ToolObservationOtherSessionChangeRetiresPendingRead() =>
        CheckOtherSessionChangeAsync(lost: false);

    [Fact]
    public Task ToolObservationOtherSessionLostChangeRetiresPendingRead() =>
        CheckOtherSessionChangeAsync(lost: true);

    private static Task CheckOtherSessionChangeAsync(bool lost) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var first = await OpenHttpDispatchSessionAsync(opening);
            var second = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.GrantId, second.GrantId);
            using var a = new ToolObservationScenario(opening, first, holdGets: false);
            using var b = new ToolObservationScenario(opening, second, holdGets: false);
            await a.RunAsync(async current =>
            {
                await current.WaitForReadAsync(current.First);
                MemberToolReading? beforePeerShutdown = null;
                await b.RunAsync(async peer =>
                {
                    await peer.WaitForReadAsync(peer.First);
                    var initial = await peer.DiscoverAsync();
                    await current.AssertActiveSessionAsync();
                    await peer.AssertActiveSessionAsync();

                    async Task NotifyPeerAsync()
                    {
                        if (lost)
                            await peer.DropNotificationAsync(peer.First);
                        else
                            await peer.NotifyAsync(peer.First);
                        await peer.WaitForObserverAsync();
                    }

                    var pending = false;
                    current.BeforeListingResponse = async _ =>
                    {
                        var row = await current.ReadObservationRowAsync();
                        Assert.Equal("pending", row.Status);
                        Assert.Equal(first.Id.Value, row.SessionId);
                        Assert.Equal((await current.ReadStreamAsync()).StreamId, row.StreamId);
                        pending = true;
                        await NotifyPeerAsync();
                        await current.AssertActiveSessionAsync();
                        await peer.AssertActiveSessionAsync();
                    };

                    // Hold A's response until B's newer change has been processed.
                    await current.ReadServiceListingAsync();
                    Assert.True(pending);
                    await current.AssertUnavailableAsync();
                    current.AssertTransport(gets: 1, listings: 1);
                    AssertNewObservation(initial, await current.DiscoverAsync());

                    // Establish a new baseline at B, then make A current again.
                    // Both a first signal on B and a repeated signal without
                    // another B listing must retire A's confirmed observation.
                    await peer.DiscoverAsync();
                    var beforeChange = await current.DiscoverAsync();
                    await NotifyPeerAsync();
                    await current.AssertUnavailableAsync();
                    var afterChange = await current.DiscoverAsync();
                    AssertNewObservation(beforeChange, afterChange);

                    await NotifyPeerAsync();
                    await current.AssertUnavailableAsync();
                    beforePeerShutdown = await current.DiscoverAsync();
                    AssertNewObservation(afterChange, beforePeerShutdown);
                    await current.AssertActiveSessionAsync();
                    await peer.AssertActiveSessionAsync();
                    current.AssertTransport(gets: 1, listings: 5);
                    peer.AssertTransport(gets: 1, listings: 2);

                    await peer.CloseBackendAsync();
                    AssertSameObservation(beforePeerShutdown, await current.ReadCurrentObservationAsync());
                }, local: false);

                // Finishing the peer's HTTP notification worker is also harmless.
                AssertSameObservation(Assert.IsType<MemberToolReading>(beforePeerShutdown),
                    await current.ReadCurrentObservationAsync());
                await current.AssertActiveSessionAsync();
                current.AssertTransport(gets: 1, listings: 5);
            }, local: false);
        });

    [Fact]
    public Task ToolObservationFirstStreamRacingDiscoveryRequiresANewListing() =>
        WithToolObservationStreamAsync(async scenario =>
        {
            var firstGet = await scenario.WaitForGetRequestAsync();
            MemberToolObservation? firstAttempt = null, secondAttempt = null;
            MemberToolReading? duringRetry = null;
            scenario.BeforeListingResponse = async result =>
            {
                firstAttempt = await scenario.ReadObservationRowAsync();
                Assert.True(firstGet.TrySetResult());
                await scenario.WaitForReadAsync(scenario.First);
                result["result"]!["tools"]![0]!["title"] = "Before the first notification stream";
                result["result"]!["tools"]![0]!["x-synthetic-version"] = "before-stream";
                scenario.BeforeListingResponse = async retryResponse =>
                {
                    secondAttempt = await scenario.ReadObservationRowAsync();
                    duringRetry = await scenario.ReadObservationAsync();
                };
            };

            // A single discovery must fetch again after the initial GET opened.
            var listing = await scenario.ReadServiceListingAsync();
            Assert.Null(listing.Title);
            var initial = Assert.IsType<MemberToolObservation>(firstAttempt);
            var retry = Assert.IsType<MemberToolObservation>(secondAttempt);
            Assert.Null(initial.StreamId);
            Assert.Equal("pending", initial.Status);
            Assert.Null(initial.SnapshotId);
            Assert.NotEqual(initial.Revision, retry.Revision);
            Assert.NotNull(retry.StreamId);
            Assert.Equal("pending", retry.Status);
            Assert.Null(retry.SnapshotId);
            AssertUnavailableObservation(Assert.IsType<MemberToolReading>(duringRetry));

            // Only the second, unmodified upstream definition may be observed.
            var current = await scenario.ReadCurrentObservationAsync();
            Assert.Equal(retry.Revision, current.Revision);
            var saved = await scenario.ReadObservationRowAsync();
            Assert.Equal(retry.StreamId, saved.StreamId);
            Assert.Null(saved.PreviousId);
            Assert.Null(saved.Previous);
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 1, listings: 2);
        }, holdGets: true);

    [Fact]
    public Task ToolObservationGetReconnectWhileFirstListingInFlight() =>
        WithToolObservationStreamAsync(async scenario =>
        {
            var firstGet = await scenario.WaitForGetRequestAsync();
            MemberToolReading? duringRetry = null;
            MemberToolObservation? firstAttempt = null, secondAttempt = null;
            MemberToolStream? firstStream = null, replacementStream = null;
            scenario.BeforeListingResponse = async _ =>
            {
                firstAttempt = await scenario.ReadObservationRowAsync();
                Assert.True(firstGet.TrySetResult());
                await scenario.WaitForReadAsync(scenario.First);
                firstStream = await scenario.ReadStreamAsync();
                Assert.True(scenario.First.End());
                var secondGet = await scenario.WaitForGetRequestAsync();
                Assert.True(secondGet.TrySetResult());
                await scenario.WaitForReadAsync(scenario.Second);
                replacementStream = await scenario.ReadStreamAsync();
                scenario.BeforeListingResponse = async retryResponse =>
                {
                    secondAttempt = await scenario.ReadObservationRowAsync();
                    duringRetry = await scenario.ReadObservationAsync();
                };
            };
            await scenario.ReadServiceListingAsync();
            Assert.Equal(2, scenario.OpenedGets);
            var initial = Assert.IsType<MemberToolObservation>(firstAttempt);
            var retry = Assert.IsType<MemberToolObservation>(secondAttempt);
            var previousStream = Assert.IsType<MemberToolStream>(firstStream);
            var activeStream = Assert.IsType<MemberToolStream>(replacementStream);
            Assert.Null(initial.StreamId);
            Assert.Equal("pending", initial.Status);
            Assert.Null(initial.SnapshotId);
            Assert.NotEqual(initial.Revision, retry.Revision);
            Assert.True(previousStream.Connected);
            Assert.True(activeStream.Connected);
            Assert.NotEqual(previousStream.StreamId, activeStream.StreamId);
            Assert.Equal(activeStream.StreamId, retry.StreamId);
            Assert.Equal("pending", retry.Status);
            Assert.Null(retry.SnapshotId);
            AssertUnavailableObservation(Assert.IsType<MemberToolReading>(duringRetry));

            var current = await scenario.ReadCurrentObservationAsync();
            Assert.Equal(retry.Revision, current.Revision);
            Assert.Null((await scenario.ReadObservationRowAsync()).PreviousId);
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 2, listings: 2);

            await scenario.NotifyAsync(scenario.Second);
            AssertSameObservation(current, await scenario.DiscoverAsync());
            scenario.AssertTransport(gets: 2, listings: 3);
        }, holdGets: true);

    [Fact]
    public Task ToolObservationFailedFirstStreamRetryPreservesServiceListing() =>
        WithToolObservationStreamAsync(async scenario =>
        {
            var firstGet = await scenario.WaitForGetRequestAsync();
            var retryFailed = false;
            MemberToolReading? duringRetry = null;
            scenario.BeforeListingResponse = async result =>
            {
                Assert.True(firstGet.TrySetResult());
                await scenario.WaitForReadAsync(scenario.First);
                result["result"]!["tools"]![0]!["title"] = "Original service listing";
                scenario.BeforeListingResponse = async retry =>
                {
                    duringRetry = await scenario.ReadObservationAsync();
                    retry.AsObject().Remove("result");
                    retry["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = "Synthetic retry failure."
                    };
                    retryFailed = true;
                };
            };

            Assert.Equal("Original service listing", (await scenario.ReadServiceListingAsync()).Title);
            Assert.True(retryFailed);
            AssertUnavailableObservation(Assert.IsType<MemberToolReading>(duringRetry));
            await scenario.AssertUnavailableAsync();
            var saved = await scenario.ReadObservationRowAsync();
            Assert.Equal("unavailable", saved.Status);
            Assert.Null(saved.SnapshotId);
            Assert.Null(saved.Snapshot);
            Assert.Null(saved.PreviousId);
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 1, listings: 2);

            await scenario.DiscoverAsync();
            Assert.Null((await scenario.ReadObservationRowAsync()).PreviousId);
            await scenario.ReadRunbookAsync();
            scenario.AssertTransport(gets: 1, listings: 3, calls: 1);
        }, holdGets: true);

    [Fact]
    public Task ToolObservationImmediateDiscoveryWithNotificationStream() =>
        WithToolObservationStreamAsync(async scenario =>
        {
            await scenario.ReadServiceListingAsync();
            await scenario.WaitForReadAsync(scenario.First);
            await scenario.AssertActiveSessionAsync();
            var listings = scenario.ListingCount;
            Assert.InRange(listings, 1, 2);
            scenario.AssertTransport(gets: 1, listings: listings);

            var saved = await scenario.ReadObservationRowAsync();
            Assert.NotNull(saved.SnapshotId);
            var stream = await scenario.ReadStreamAsync();
            Assert.True(stream.Connected);
            if (saved.StreamId is null)
            {
                // The GET may genuinely have opened after the initial completion.
                Assert.Equal(1, listings);
                await scenario.AssertUnavailableAsync();
            }
            else
            {
                Assert.Equal(stream.StreamId, saved.StreamId);
                await scenario.ReadCurrentObservationAsync();
            }

            await scenario.DiscoverAsync();
            scenario.AssertTransport(gets: 1, listings: listings + 1);
        });

    [Fact]
    public Task ToolObservationDelayedFirstGetThenReconnect() =>
        WithToolObservationStreamAsync(async scenario =>
        {
            // Finish the initial service-wide listing while the first GET
            // response is still held back by the transport.
            var firstGet = await scenario.WaitForGetRequestAsync();
            var initial = await scenario.DiscoverAsync();
            Assert.Equal(0, scenario.OpenedGets);
            Assert.True(firstGet.TrySetResult());
            await scenario.WaitForReadAsync(scenario.First);
            Assert.Equal(1, scenario.OpenedGets);
            await scenario.AssertUnavailableAsync();

            // Hold the replacement GET too, so the disconnected interval is
            // distinct from the state after successful reconnection.
            Assert.True(scenario.First.End());
            var secondGet = await scenario.WaitForGetRequestAsync();
            Assert.Equal(1, scenario.OpenedGets);
            await scenario.AssertUnavailableAsync();
            Assert.True(secondGet.TrySetResult());
            await scenario.WaitForReadAsync(scenario.Second);
            Assert.Equal(2, scenario.OpenedGets);
            await scenario.AssertActiveSessionAsync();
            await scenario.AssertUnavailableAsync();

            await scenario.NotifyAsync(scenario.Second);
            var refreshed = await scenario.DiscoverAsync();
            AssertNewObservation(initial, refreshed);

            await scenario.NotifyAsync(scenario.Second);
            AssertSameObservation(refreshed, await scenario.DiscoverAsync());
            await scenario.AssertActiveSessionAsync();
            scenario.AssertTransport(gets: 2, listings: 3);
        }, holdGets: true);

    [Fact]
    public Task ToolObservationCannotRevalidateWhenFirstGetMarkerWasNotRecorded() =>
        CheckBlockedStreamMarkerAsync(openingStream: true);

    [Fact]
    public Task ToolObservationCannotRevalidateDuringAnUnrecordedDisconnect() =>
        CheckBlockedStreamMarkerAsync(openingStream: false);

    private static Task CheckBlockedStreamMarkerAsync(bool openingStream) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            using var fixture = new ToolObservationScenario(opening, session, holdGets: true);
            await fixture.RunAsync(async scenario =>
            {
                var firstGet = await scenario.WaitForGetRequestAsync();
                if (!openingStream)
                {
                    Assert.True(firstGet.TrySetResult());
                    await scenario.WaitForReadAsync(scenario.First);
                }
                var initial = await scenario.DiscoverAsync();
                await using var db = await opening.Databases.CreateDbContextAsync();
                TaskCompletionSource? replacement = null;
                await using (var tx = await db.Database.BeginTransactionAsync())
                {
                    // Only the stream transition is blocked. Reads and ordinary
                    // service dispatch remain available.
                    await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"MemberToolStreams\" IN SHARE MODE");
                    if (openingStream)
                    {
                        Assert.True(firstGet.TrySetResult());
                        await scenario.WaitForReadAsync(scenario.First);
                    }
                    else
                    {
                        Assert.True(scenario.First.End());
                        replacement = await scenario.WaitForGetRequestAsync();
                    }
                    await tx.RollbackAsync();
                }
                await scenario.AssertUnavailableAsync();
                if (openingStream) await scenario.DropNotificationAsync(scenario.First);
                for (var i = 0; i < 2; i++)
                {
                    await scenario.ReadServiceListingAsync();
                    await scenario.AssertUnavailableAsync();
                }
                if (openingStream)
                {
                    Assert.True(scenario.First.End());
                    replacement = await scenario.WaitForGetRequestAsync();
                    await scenario.AssertUnavailableAsync();
                }
                Assert.Equal(1, scenario.OpenedGets);
                Assert.True(replacement!.TrySetResult());
                await scenario.WaitForReadAsync(scenario.Second);
                await scenario.AssertUnavailableAsync();
                var recovered = await scenario.DiscoverAsync();
                AssertNewObservation(initial, recovered);
                await scenario.AssertActiveSessionAsync();
                scenario.AssertTransport(gets: 2, listings: 4);
            }, local: false);
        });

    private static void AssertUnavailableObservation(MemberToolReading reading)
    {
        Assert.Equal(MemberToolStatus.Unavailable, reading.Status);
        Assert.Null(reading.SnapshotId);
        Assert.Null(reading.Snapshot);
    }

    private static void AssertSameObservation(MemberToolReading before, MemberToolReading after)
    {
        Assert.Equal(before.SnapshotId, after.SnapshotId);
        Assert.Equal(before.Snapshot!.GenerationOf("get_runbook"), after.Snapshot!.GenerationOf("get_runbook"));
    }

    private static void AssertNewObservation(MemberToolReading before, MemberToolReading after)
    {
        Assert.NotEqual(before.SnapshotId, after.SnapshotId);
        Assert.NotEqual(before.Snapshot!.GenerationOf("get_runbook"), after.Snapshot!.GenerationOf("get_runbook"));
    }

    private static Task WithToolObservationStreamAsync(Func<ToolObservationScenario, Task> run,
        bool holdGets = false, bool local = false) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            using var scenario = new ToolObservationScenario(opening, session, holdGets);
            await scenario.RunAsync(run, local);
        });

    [Fact]
    public Task ToolObservationLostPostChangeRetiresCurrentRead() =>
        CheckLostPostChangeAsync(reconnecting: false, pending: false);

    [Fact]
    public Task ToolObservationLostPostChangeRetiresPendingRead() =>
        CheckLostPostChangeAsync(reconnecting: false, pending: true);

    [Fact]
    public Task ToolObservationLostPostChangeDuringReconnectRetiresCurrentRead() =>
        CheckLostPostChangeAsync(reconnecting: true, pending: false);

    [Fact]
    public Task ToolObservationLostPostChangeDuringReconnectRetiresPendingRead() =>
        CheckLostPostChangeAsync(reconnecting: true, pending: true);

    private static Task CheckLostPostChangeAsync(bool reconnecting, bool pending) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var first = await OpenHttpDispatchSessionAsync(opening);
            var second = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.GrantId, second.GrantId);
            using var a = new ToolObservationScenario(opening, first, holdGets: false);
            using var b = new ToolObservationScenario(opening, second, holdGets: true);
            await a.RunAsync(async current =>
            {
                await current.WaitForReadAsync(current.First);
                await b.RunAsync(async peer =>
                {
                    Assert.True((await peer.WaitForGetRequestAsync()).TrySetResult());
                    await peer.WaitForReadAsync(peer.First);
                    await peer.DiscoverAsync();
                    var baseline = await current.DiscoverAsync();
                    if (reconnecting)
                    {
                        Assert.True(peer.First.End());
                        await peer.WaitForGetRequestAsync();
                        Assert.False((await peer.ReadStreamAsync()).Connected);
                    }
                    AssertSameObservation(baseline, await current.ReadCurrentObservationAsync());
                    if (pending)
                    {
                        current.BeforeListingResponse = async _ =>
                        {
                            Assert.Equal("pending", (await current.ReadObservationRowAsync()).Status);
                            await peer.DropFreshPostChangeAsync();
                        };
                        await current.ReadServiceListingAsync();
                    }
                    else
                    {
                        await peer.DropFreshPostChangeAsync();
                    }
                    await peer.AssertActiveSessionAsync();
                    await current.AssertActiveSessionAsync();
                    await current.AssertUnavailableAsync();
                    current.AssertTransport(gets: 1, listings: pending ? 2 : 1);
                    AssertNewObservation(baseline, await current.DiscoverAsync());
                }, local: false);
            }, local: false);
        });

    [Fact]
    public Task ToolObservationChangeOnUnrecordedStreamRetiresOtherSession() =>
        CheckChangeWithMissingMarkerAsync(lost: false);

    [Fact]
    public Task ToolObservationLostChangeOnUnrecordedStreamRetiresOtherSession() =>
        CheckChangeWithMissingMarkerAsync(lost: true);

    private static Task CheckChangeWithMissingMarkerAsync(bool lost) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var first = await OpenHttpDispatchSessionAsync(opening);
            var second = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.GrantId, second.GrantId);
            using var a = new ToolObservationScenario(opening, first, holdGets: false);
            using var b = new ToolObservationScenario(opening, second, holdGets: true);
            await a.RunAsync(async current =>
            {
                await current.WaitForReadAsync(current.First);
                await b.RunAsync(async peer =>
                {
                    var firstGet = await peer.WaitForGetRequestAsync();
                    await peer.DiscoverAsync();
                    await using var db = await opening.Databases.CreateDbContextAsync();
                    await using (var tx = await db.Database.BeginTransactionAsync())
                    {
                        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"MemberToolStreams\" IN SHARE MODE");
                        Assert.True(firstGet.TrySetResult());
                        await peer.WaitForReadAsync(peer.First);
                        await tx.RollbackAsync();
                    }
                    Assert.True(await db.Set<MemberToolStreamGap>().AnyAsync(g => g.SessionId == second.Id.Value));
                    await peer.AssertUnavailableAsync();
                    var initial = await current.DiscoverAsync();
                    if (lost)
                        await peer.DropNotificationAsync(peer.First);
                    else
                        await peer.NotifyAsync(peer.First);
                    await peer.WaitForObserverAsync();
                    await peer.AssertActiveSessionAsync();
                    await current.AssertActiveSessionAsync();
                    await current.AssertUnavailableAsync();
                    AssertNewObservation(initial, await current.DiscoverAsync());
                    current.AssertTransport(gets: 1, listings: 2);
                    peer.AssertTransport(gets: 1, listings: 1);
                }, local: false);
            }, local: false);
        });

    private sealed class ToolObservationScenario : IDisposable
    {
        private readonly ApprovedOpening _opening;
        private readonly RelaySession _session;
        private readonly MemberToolScope _scope;
        private readonly MemberToolObserver _witness;
        private readonly SpaceBackendSession _backend;
        private readonly NotificationsHttpTransport _transport;
        private readonly Channel<TaskCompletionSource> _heldGets = Channel.CreateUnbounded<TaskCompletionSource>();
        private NotificationProbe _probe = null!;
        private int _openedGets, _dropListChanged;
        private string? _upstreamSession;

        public EndableNotificationStream First { get; } = new();
        public EndableNotificationStream Second { get; } = new();
        public int OpenedGets => Volatile.Read(ref _openedGets);
        public Func<JsonNode, Task>? BeforeListingResponse { get; set; }
        public int ListingCount => _transport.Sent.Count(request => request == "tools/list");
        private CancellationToken Token => _probe.Token;

        public ToolObservationScenario(ApprovedOpening opening, RelaySession session, bool holdGets)
        {
            _opening = opening;
            _session = session;
            _scope = new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            var observer = new MemberToolObserver(opening.ReaderScopes);
            _witness = new MemberToolObserver(opening.WriterScopes);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            _backend = new SpaceBackendSession(null!, NodeId.New(), opening.Pin.ServerId, "docs", session.Id.Value,
                async (_, _, ct) =>
                {
                    var permission = await store.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target, ct);
                    return permission?.Invoke() == true;
                }) { ToolWatch = new MemberToolWatch(observer, _scope) };
            _transport = new NotificationsHttpTransport(OpenStream, beforeGet: holdGets ? HoldGetAsync : null);
        }

        private Stream OpenStream(string upstreamSession)
        {
            _upstreamSession ??= upstreamSession;
            Assert.Equal(_upstreamSession, upstreamSession);
            return Interlocked.Increment(ref _openedGets) switch
            {
                1 => First,
                2 => Second,
                _ => throw new InvalidOperationException("Unexpected additional notification GET.")
            };
        }

        private async Task HoldGetAsync(CancellationToken ct)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _heldGets.Writer.WriteAsync(release, ct);
            await release.Task.WaitAsync(ct);
        }

        public ValueTask<TaskCompletionSource> WaitForGetRequestAsync() => _heldGets.Reader.ReadAsync(Token);

        private bool DropPublish(GatewayToNodeMessage message)
        {
            if (Volatile.Read(ref _dropListChanged) == 0 || message.Frame is not { } frame ||
                frame.SessionId != _session.Id.Value) return false;
            var json = JsonNode.Parse(frame.Ciphertext.ToByteArray())!;
            return json["method"]?.GetValue<string>() == "notifications/tools/list_changed" &&
                Interlocked.Exchange(ref _dropListChanged, 0) == 1;
        }

        public Task RunAsync(Func<ToolObservationScenario, Task> run, bool local) =>
            WithNotificationProxyAsync(_opening, _opening.Authority, _transport, TimeProvider.System, async probe =>
            {
                _probe = probe;
                ToolObservationForward(_backend) = ForwardAsync;
                await _backend.InitializeAsync(Token);
                await run(this);
            }, toolStreams: new MemberToolStreams(_opening.ReceiverDatabases),
                localConnection: local ? _session.AgentConnectionId : null,
                beforePublish: local ? (_, message, _) => DropPublish(message)
                    ? Task.FromException(new OperationCanceledException("Synthetic writer cancelled."))
                    : Task.CompletedTask : null,
                dropPublish: local ? null : DropPublish);

        private Task InboundAsync(JsonNode result) =>
            _backend.OnInboundBytesAsync(Encoding.UTF8.GetBytes(result.ToJsonString() + "\n"), 0, Token);

        private async Task<FrameForwardOutcome> ForwardAsync(NodeId sender, RelayFrame frame, CancellationToken ct)
        {
            Assert.Equal(_session.Id.Value, frame.SessionId);
            var bytes = frame.Ciphertext.ToByteArray();
            var message = JsonNode.Parse(bytes)!;
            _probe.Proxy.EnqueueFrame(bytes, _session.AgentConnectionId, _session.Id);
            if (message["id"] is not null)
            {
                var result = await _probe.ReadFrame(_session);
                if (message["method"]!.GetValue<string>() == "tools/list")
                {
                    AssertRunbookToolList(result["result"], qualified: false);
                    if (BeforeListingResponse is { } wait)
                    {
                        BeforeListingResponse = null;
                        await wait(result);
                    }
                }
                await InboundAsync(result);
            }
            return FrameForwardOutcome.Delivered;
        }

        public async Task<ToolInfo> ReadServiceListingAsync()
        {
            var listing = await _backend.ReadToolListingAsync(forMember: true, Token);
            var tool = Assert.Single(listing.Tools);
            Assert.Equal("get_runbook", tool.OriginalName);
            return tool;
        }

        public Task<MemberToolReading> ReadObservationAsync() => _witness.ReadAsync(_scope, Token);

        public async Task<MemberToolObservation> ReadObservationRowAsync()
        {
            await using var db = await _opening.Databases.CreateDbContextAsync(Token);
            return await db.Set<MemberToolObservation>().AsNoTracking()
                .SingleAsync(row => row.ActivationId == _opening.Pin.ActivationId, Token);
        }

        public async Task<MemberToolStream> ReadStreamAsync()
        {
            await using var db = await _opening.Databases.CreateDbContextAsync(Token);
            return await db.Set<MemberToolStream>().AsNoTracking()
                .SingleAsync(row => row.SessionId == _session.Id.Value, Token);
        }

        public async Task<MemberToolReading> DiscoverAsync()
        {
            await ReadServiceListingAsync();
            return await ReadCurrentObservationAsync();
        }

        public async Task<MemberToolReading> ReadCurrentObservationAsync()
        {
            var reading = await ReadObservationAsync();
            Assert.Equal(MemberToolStatus.Current, reading.Status);
            Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(reading.SnapshotId));
            var snapshot = Assert.IsType<MemberToolSnapshot>(reading.Snapshot);
            Assert.Equal(1, snapshot.Count);
            Assert.True(JsonNode.DeepEquals(SyntheticRunbooks.Load()["tool"],
                JsonNode.Parse(snapshot.DefinitionOf("get_runbook")!.Value.GetRawText())));
            Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(snapshot.GenerationOf("get_runbook")));
            return reading;
        }

        public async Task AssertUnavailableAsync()
        {
            _probe.AssertEmpty();
            AssertUnavailableObservation(await ReadObservationAsync());
        }

        public ValueTask<bool> WaitForReadAsync(EndableNotificationStream stream) => stream.WaitForReadAsync(Token);

        public async Task NotifyAsync(EndableNotificationStream stream)
        {
            Assert.True(stream.SendChange());
            var change = await _probe.ReadFrame(_session);
            Assert.Equal("notifications/tools/list_changed", change["method"]!.GetValue<string>());
            await InboundAsync(change);
            await WaitForReadAsync(stream);
        }

        public async Task DropNotificationAsync(EndableNotificationStream stream)
        {
            Assert.Equal(0, Interlocked.Exchange(ref _dropListChanged, 1));
            Assert.True(stream.SendChange());
            await WaitForReadAsync(stream);
            Assert.Equal(0, Volatile.Read(ref _dropListChanged));
            _probe.AssertEmpty();
        }

        public Task WaitForObserverAsync() => _backend.ToolWatch!.Settled.WaitAsync(Token);

        public async Task CloseBackendAsync()
        {
            _backend.OnClosed("Synthetic peer shutdown.");
            await WaitForObserverAsync();
            Assert.False(_backend.IsAlive);
        }

        public async Task AssertActiveSessionAsync()
        {
            Assert.True(_backend.IsAlive);
            var (row, receipt) = await ReadAdmissionReceiverAsync(_opening, _session.Id);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
        }

        public async Task DropFreshPostChangeAsync()
        {
            _transport.ChangeOnCall = true;
            Assert.Equal(0, Interlocked.Exchange(ref _dropListChanged, 1));
            await ReadRunbookAsync();
            Assert.Equal(0, Volatile.Read(ref _dropListChanged));
            Assert.Single(_transport.Sent, item => item == "tools/call");
            _probe.AssertEmpty();
        }

        public async Task ReadRunbookAsync()
        {
            var response = await _backend.SendRequestAsync("tools/call", new JsonObject
            {
                ["name"] = "get_runbook",
                ["arguments"] = new JsonObject { ["runbook_id"] = "release-rollback" }
            }, Token, SpaceBackendSession.ToolCallTimeout,
                checkAction: (name, _) => Task.FromResult(name == "get_runbook"));
            var result = JsonNode.Parse(response.Raw())!;
            Assert.Null(result["error"]);
            AssertRunbookResult(result["result"]);
        }

        public void AssertTransport(int gets, int listings, int calls = 0)
        {
            Assert.Equal(gets, OpenedGets);
            Assert.Equal(gets, _transport.Sent.Count(request => request == "GET"));
            Assert.Single(_transport.Sent, request => request.StartsWith("initialize:", StringComparison.Ordinal));
            Assert.Equal(listings, _transport.Sent.Count(request => request == "tools/list"));
            Assert.Equal(calls, _transport.Sent.Count(request => request == "tools/call"));
            _probe.AssertEmpty();
        }

        public void Dispose()
        {
            _transport.Dispose();
            First.Dispose();
            Second.Dispose();
        }
    }
}
