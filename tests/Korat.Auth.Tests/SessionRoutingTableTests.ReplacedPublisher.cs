using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

// A publisher that lost its network without a word connects anew, while the hub still holds the
// earlier stream. The publisher cannot go on with the sessions of that one, so their apps have to
// hear of it, and everything that begins afterwards has to work.
public partial class SessionRoutingTableTests
{
    private static readonly NodeId Neighbor = new("neighbor-node");

    [Fact]
    public async Task ANewPublisherStream_EndsTheSessionsOfTheEarlierOneOnly()
    {
        await using var hub = new Hub(new NullRelayBackplane());
        var (before, after, neighbor) = (new Inbox(), new Inbox(), new Inbox());
        var first = await hub.RegisterAsync(Publisher, before);
        await hub.RegisterAsync(Neighbor, neighbor);
        Assert.True(await hub.SendAsync("in-use"));
        Assert.True(await hub.SendAsync("of-the-neighbor", Neighbor));
        hub.Open("not-used-yet");

        await hub.RegisterAsync(Publisher, after);

        Assert.Equal(["in-use"], hub.Ended);
        Assert.False(await hub.SendAsync("in-use"));
        Assert.True(await hub.SendAsync("not-used-yet"));
        Assert.True(await hub.SendAsync("of-the-neighbor", Neighbor));
        Assert.Equal(["not-used-yet"], after.Sessions);
        Assert.Equal(["in-use"], before.Sessions);
        Assert.Equal(["of-the-neighbor", "of-the-neighbor"], neighbor.Sessions);

        // The hub notices the end of the earlier stream long after.
        Assert.False(await hub.Table.UnregisterStreamAsync(Publisher, first));
        Assert.True(await hub.SendAsync("not-used-yet"));
        Assert.Equal(["in-use"], hub.Ended);
    }

    [Fact]
    public async Task AThirdPublisherStream_EndsTheSessionsOfTheSecond()
    {
        await using var hub = new Hub(new NullRelayBackplane());
        var streams = new[] { new Inbox(), new Inbox(), new Inbox() };
        var epochs = new List<Guid>();
        foreach (var (stream, session) in streams.Zip(["one", "two", "three"]))
        {
            epochs.Add(await hub.RegisterAsync(Publisher, stream));
            Assert.True(await hub.SendAsync(session));
        }

        Assert.Equal(["one", "two"], hub.Ended);
        Assert.False(await hub.Table.UnregisterStreamAsync(Publisher, epochs[1]));
        Assert.False(await hub.Table.UnregisterStreamAsync(Publisher, epochs[0]));
        Assert.True(await hub.SendAsync("three"));
        Assert.Equal(["three", "three"], streams[2].Sessions);
        Assert.True(await hub.Table.UnregisterStreamAsync(Publisher, epochs[2]));
    }

    [Fact]
    public async Task ASessionThatEnded_IsNotEndedAgain()
    {
        await using var hub = new Hub(new NullRelayBackplane());
        await hub.RegisterAsync(Publisher, new Inbox());
        foreach (var session in new[] { "closed-by-the-app", "closed-by-the-publisher", "open" })
            Assert.True(await hub.SendAsync(session));
        await hub.Table.SendToNodeAsync(Publisher, new GatewayToNodeMessage
        {
            CloseSession = new CloseSession { SessionId = "closed-by-the-app" }
        }, default);
        hub.Table.EndSession(new SessionId("closed-by-the-publisher"), SessionCloseReason.Completed);

        await hub.RegisterAsync(Publisher, new Inbox());

        Assert.Equal(["open"], hub.Ended);
    }

    [Fact]
    public async Task ANewPublisherStreamOnAnotherHub_TakesOver()
    {
        var bus = new Bus();
        await using var earlierHub = new Hub(bus);
        await using var laterHub = new Hub(bus);
        await using var thirdHub = new Hub(bus);
        var (before, after) = (new Inbox(), new Inbox());
        var first = await earlierHub.RegisterAsync(Publisher, before);
        Assert.True(await earlierHub.SendAsync("app-at-the-earlier-hub"));
        Assert.True(await thirdHub.SendAsync("app-at-a-third-hub"));
        await before.WaitForAsync(2);

        await laterHub.RegisterAsync(Publisher, after);

        await earlierHub.WaitForEndedAsync(2);
        Assert.Equal(["app-at-a-third-hub", "app-at-the-earlier-hub"], earlierHub.Ended.Order());
        // The app at the earlier hub must not write to the stream that nobody reads.
        Assert.True(await earlierHub.SendAsync("new-at-the-earlier-hub"));
        Assert.True(await thirdHub.SendAsync("new-at-a-third-hub"));
        Assert.True(await laterHub.SendAsync("new-at-the-later-hub"));
        await after.WaitForAsync(3);
        Assert.Equal(["new-at-a-third-hub", "new-at-the-earlier-hub", "new-at-the-later-hub"], after.Sessions.Order());
        Assert.Equal(2, before.Sessions.Count);

        // The hub notices the end of the earlier stream long after. Its inbox handled the
        // announcement itself, so this would hang if that had waited for its own end.
        Assert.False(await earlierHub.Table.UnregisterStreamAsync(Publisher, first).WaitAsync(Deadline));
        Assert.Equal(1, bus.Inboxes); // that of the later stream
        Assert.Equal(2, earlierHub.Ended.Count);
        Assert.Empty(laterHub.Ended);
        Assert.True(await earlierHub.SendAsync("new-at-the-earlier-hub"));
        await after.WaitForAsync(4);
    }

    /// <summary>
    /// The publisher gives up an attempt to connect and makes another one, and both reach their hubs
    /// at the same moment. NATS keeps the order of one sender only, and an announcement may be late.
    /// The live publisher serves every app all the same.
    /// </summary>
    [Theory]
    [InlineData(Meeting.AsItComes)]
    [InlineData(Meeting.OwnFirst)]
    [InlineData(Meeting.OwnLast)]
    [InlineData(Meeting.OthersLate)]
    public async Task WhenAPublisherConnectsToTwoHubsAtOnce_TheLiveStreamServes(Meeting meeting)
    {
        for (var round = 0; round < 50; round++)
        {
            var bus = new Bus { Meeting = meeting };
            await using var one = new Hub(bus);
            await using var two = new Hub(bus);
            await using var third = new Hub(bus);
            var (dead, live) = (new Inbox(), new Inbox());
            var (given, taken) = (bus.Grain.Connect(), bus.Grain.Connect());
            var epochs = await Task.WhenAll(
                Task.Run(() => one.RegisterAsync(Publisher, dead, given)),
                Task.Run(() => two.RegisterAsync(Publisher, live, taken)));
            await bus.SettleAsync();

            foreach (var (hub, session) in new[] { (one, "at-one"), (two, "at-two"), (third, "at-a-third") })
                Assert.True(await hub.SendAsync(session));
            await bus.SettleAsync();
            Assert.Equal(["at-a-third", "at-one", "at-two"], live.Sessions.Order());
            Assert.Empty(dead.Sessions);
            Assert.False(await one.Table.UnregisterStreamAsync(Publisher, epochs[0]));
        }
    }

    /// <summary>
    /// The attempt that the publisher gave up is slow: its hub registers it after the newer stream has
    /// announced itself, so it has not heard of that one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEarlierPublisherStreamThatWasSlow_DoesNotTakeOver(bool sameHub)
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        var (dead, live) = (new Inbox(), new Inbox());
        var given = bus.Grain.Connect();
        await two.RegisterAsync(Publisher, live);
        Assert.True(await two.SendAsync("before"));

        var late = sameHub ? two : one;
        var epoch = await late.RegisterAsync(Publisher, dead, given);
        await bus.SettleAsync();

        Assert.True(await one.SendAsync("at-one"));
        Assert.True(await two.SendAsync("at-two"));
        Assert.True(await two.SendAsync("before"));
        await bus.SettleAsync();
        Assert.Equal(["at-one", "at-two", "before", "before"], live.Sessions.Order());
        Assert.Empty(dead.Sessions);
        Assert.Empty(two.Ended);
        Assert.False(await late.Table.UnregisterStreamAsync(Publisher, epoch));
        Assert.True(await two.SendAsync("before"));
        await bus.WaitForOneInboxAsync();
    }

    /// <summary>
    /// The same, and messages reach the inbox of the slow stream before the hub knows better. The newer
    /// stream serves the first session. The other one is new, and nobody got its message but the slow one.
    /// </summary>
    [Fact]
    public async Task AnEarlierPublisherStreamThatWasSlow_LeavesTheSessionsToTheNewerOne()
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        await using var third = new Hub(bus);
        var (dead, live) = (new Inbox(), new Inbox());
        var given = bus.Grain.Connect();
        var newest = await two.RegisterAsync(Publisher, live);
        Assert.True(await third.SendAsync("still-live"));
        await live.WaitForAsync(1);

        bus.Meeting = Meeting.OwnFirst; // The slow one hears of the newer one last.
        var registration = one.RegisterAsync(Publisher, dead, given);
        await bus.WaitForInboxesAsync(2);
        Assert.True(await third.SendAsync("still-live"));
        bus.SendToOneInbox(one, new() { Frame = new RelayFrame { SessionId = "seen-by-one", Direction = "client_to_server" } });
        await bus.SettleAsync();
        await two.Table.AnnounceAgainAsync(Publisher, newest, default);
        await registration;
        await two.WaitForEndedAsync(1);
        await bus.SettleAsync();

        Assert.Equal(["seen-by-one"], two.Ended);
        Assert.Empty(one.Ended);
        Assert.True(await third.SendAsync("still-live"));
        await live.WaitForAsync(3);
        Assert.Empty(dead.Sessions);
    }

    public enum Answer { Comes, Fails, IsNotAwaited }

    /// <summary>
    /// The slow one hears neither the newer one nor itself. It still has to learn from the grain that it
    /// is late, and until then a message of a live session reaches its inbox, too.
    /// </summary>
    [Theory]
    [InlineData(Answer.Comes)]
    [InlineData(Answer.Fails)]
    [InlineData(Answer.IsNotAwaited)]
    public async Task WhileASlowPublisherStreamAsksWhetherItIsLate_TheNewerOneKeepsItsSessions(Answer answer)
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        await using var third = new Hub(bus);
        var (dead, live) = (new Inbox(), new Inbox());
        var given = bus.Grain.Connect();
        await two.RegisterAsync(Publisher, live);
        Assert.True(await third.SendAsync("still-live"));
        await live.WaitForAsync(1);
        bus.LosesAnnouncements = true;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mayAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var leaves = new CancellationTokenSource();

        var registration = one.RegisterAsync(Publisher, dead, given, () => { asked.SetResult(); return mayAnswer.Task; }, leaves.Token);
        await asked.Task.WaitAsync(Deadline);
        Assert.True(await third.SendAsync("still-live"));
        await live.WaitForAsync(2);
        await bus.SettleAsync();
        if (answer is Answer.IsNotAwaited) await leaves.CancelAsync();
        else if (answer is Answer.Fails) mayAnswer.SetException(new TimeoutException());
        else mayAnswer.SetResult();

        if (answer is Answer.Comes) await registration.WaitAsync(Deadline);
        else if (answer is Answer.Fails) await Assert.ThrowsAsync<TimeoutException>(() => registration.WaitAsync(Deadline));
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(Deadline));
        await bus.WaitForOneInboxAsync(); // the slow one is gone
        await bus.SettleAsync();
        Assert.True(await third.SendAsync("still-live"));
        await live.WaitForAsync(3);
        Assert.Empty(one.Ended);
        Assert.Empty(two.Ended);
        Assert.Empty(dead.Sessions);
    }

    /// <summary>
    /// The first message of a session arrives after the stream has announced itself. Then the registration
    /// fails, so that nobody serves the session. The next stream ends it, and the app hears it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatWaitsForARegistrationThatFails_IsNotForgotten(bool sameHub)
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        await using var third = new Hub(bus);
        var (dead, live) = (new Inbox(), new Inbox());
        var registration = one.RegisterAsync(Publisher, dead, beforeAnswer: async () =>
        {
            Assert.True(await third.SendAsync("waits"));
            throw new TimeoutException();
        });
        await Assert.ThrowsAsync<TimeoutException>(() => registration.WaitAsync(Deadline));

        var next = sameHub ? one : two;
        await next.RegisterAsync(Publisher, live);
        await next.WaitForEndedAsync(1);
        await bus.SettleAsync();

        Assert.Equal(["waits"], next.Ended);
        await bus.WaitForOneInboxAsync();
        Assert.True(await third.SendAsync("new"));
        await live.WaitForAsync(1);
        Assert.Empty(dead.Sessions);
    }

    /// <summary>
    /// A stream is busy with a write. The first message of a session waits in its inbox, and so does the
    /// question of a slow earlier stream whether it serves another one. Then the publisher connects anew.
    /// The newest inbox began later, so it has neither.
    /// </summary>
    [Fact]
    public async Task WhatWaitsInTheInboxOfAReplacedStream_IsNotForgotten()
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        await using var third = new Hub(bus);
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new Inbox { BeforeWrite = () => { begun.TrySetResult(); return turn.Task; } };
        await two.RegisterAsync(Publisher, busy);
        Assert.True(await third.SendAsync("being-written"));
        await begun.Task.WaitAsync(Deadline);
        Assert.True(await third.SendAsync("waits"));
        Assert.True(await ((IPublisherAnnouncements)one.Connection).AskForSessionAsync(Publisher, new SessionId("asked"), default));

        await two.RegisterAsync(Publisher, new Inbox());
        turn.SetResult();
        await two.WaitForEndedAsync(3);
        await bus.SettleAsync();

        Assert.Equal(["asked", "being-written", "waits"], two.Ended.Order());
    }

    /// <summary>
    /// The publisher does not read, so the first message waits in the network and the second one behind
    /// it. Then the publisher connects anew. The second one must not reach the earlier stream any more.
    /// </summary>
    [Fact]
    public async Task AMessageThatWaitsForItsTurn_DoesNotGoToAReplacedStream()
    {
        await using var hub = new Hub(new NullRelayBackplane());
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (before, after) = (new Inbox { BeforeWrite = () => { begun.TrySetResult(); return turn.Task; } }, new Inbox());
        await hub.RegisterAsync(Publisher, before);
        var first = hub.SendAsync("being-written");
        await begun.Task.WaitAsync(Deadline);
        var second = hub.SendAsync("waits");

        await hub.RegisterAsync(Publisher, after);
        turn.SetResult();

        Assert.True(await first.WaitAsync(Deadline));
        Assert.False(await second.WaitAsync(Deadline));
        Assert.Equal(["being-written"], before.Sessions);
        Assert.Empty(after.Sessions);
        Assert.Equal(["being-written", "waits"], hub.Ended.Order());
    }

    /// <summary>
    /// The hub is still removing the inbox of a stream that has ended when the publisher connects anew
    /// and an app uses it. The app of a session that ended hears it at once, and its requests do not go
    /// to the newer stream.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileAPublisherStreamIsRemoved_ANewerOneKeepsItsSessions(bool sameHub)
    {
        var bus = new Bus();
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        var first = await one.RegisterAsync(Publisher, new Inbox());
        Assert.True(await one.SendAsync("before"));
        one.Open("not-used-yet");
        var removal = bus.HoldNextRemoval();
        var end = one.Table.UnregisterStreamAsync(Publisher, first);
        await removal.Begun.Task.WaitAsync(Deadline);

        var after = new Inbox();
        await (sameHub ? one : two).RegisterAsync(Publisher, after);
        Assert.True(await one.SendAsync("after"));
        await after.WaitForAsync(1);
        Assert.False(await one.SendAsync("before"));
        Assert.Equal(["before"], one.Ended);
        removal.MayEnd.SetResult();
        await end.WaitAsync(Deadline);

        Assert.Equal(["before"], one.Ended);
        Assert.Empty(two.Ended);
        Assert.True(await one.SendAsync("after"));
        Assert.True(await one.SendAsync("not-used-yet"));
        await after.WaitForAsync(3);
        Assert.Equal(["after", "after", "not-used-yet"], after.Sessions);
    }

    /// <summary>
    /// Apps begin sessions without a pause while the publisher connects again and again, now to one
    /// hub and now to the other. A session either ends or has the last stream: no app waits for an
    /// answer from a stream that is no longer in use.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSessionIsForgotten_WhilePublisherStreamsAreReplaced(bool sendersPassEachOther)
    {
        var bus = new Bus { Mixes = sendersPassEachOther };
        await using var one = new Hub(bus);
        await using var two = new Hub(bus);
        await using var third = new Hub(bus);
        Hub[] hubs = [one, two, third];
        var streams = new List<Inbox> { new() };
        await one.RegisterAsync(Publisher, streams[0]);
        using var enough = new CancellationTokenSource();
        var apps = hubs.Select((hub, h) => Task.Run(async () =>
        {
            var count = 0;
            for (; !enough.IsCancellationRequested; count++)
            {
                await hub.SendAsync($"{h}-{count}");
                await Task.Yield();
            }
            return count;
        })).ToArray();

        for (var i = 1; i <= 60; i++)
        {
            // Now and then two attempts overlap, and the later one is faster.
            var attempts = Enumerable.Range(0, Random.Shared.Next(4) == 0 ? 2 : 1)
                .Select(_ => (Stream: new Inbox(), At: bus.Grain.Connect(), Hub: hubs[Random.Shared.Next(2)])).ToArray();
            streams.AddRange(attempts.Select(attempt => attempt.Stream));
            await Task.WhenAll(attempts.Reverse().Select(attempt => attempt.Hub.RegisterAsync(Publisher, attempt.Stream, attempt.At)));
            await Task.Delay(1);
        }
        await enough.CancelAsync();
        var sent = await Task.WhenAll(apps);
        await bus.SettleAsync();

        var got = streams.SelectMany((stream, i) => stream.Sessions.Select(session => (session, i)))
            .ToLookup(x => x.session, x => x.i);
        var all = sent.SelectMany((count, h) => Enumerable.Range(0, count).Select(n => $"{h}-{n}")).ToArray();
        Assert.True(all.Length > 60, $"Only {all.Length} sessions began.");
        // A replaced stream asks the next one about its sessions in the background.
        string[] forgotten = all;
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < Deadline; await Task.Delay(10))
        {
            var ended = hubs.SelectMany(hub => hub.Ended).ToHashSet();
            forgotten = [.. all.Where(session => !ended.Contains(session) && !got[session].SequenceEqual([streams.Count - 1]))];
            if (forgotten.Length == 0) break;
        }
        Assert.True(forgotten.Length == 0, string.Join("; ", forgotten.Take(5).Select(session =>
            $"{session} went to [{string.Join(", ", got[session])}] of {streams.Count} streams and did not end")));
        // Two streams can get the same message only when senders pass each other, and never for a session that goes on.
        Assert.True(sendersPassEachOther || all.All(session => got[session].Count() <= 1));
    }

    [Fact]
    public async Task APublisherServes_WhenItsAnnouncementIsLost()
    {
        var bus = new Bus { LosesAnnouncements = true };
        await using var hub = new Hub(bus);
        await using var third = new Hub(bus);
        var stream = new Inbox();

        await hub.RegisterAsync(Publisher, stream).WaitAsync(Deadline);

        Assert.True(await third.SendAsync("one"));
        await stream.WaitForAsync(1);
    }

    /// <summary>
    /// NATS delivers at most once. A hub that has missed the announcement goes on with the earlier
    /// stream, until the publisher's next heartbeat.
    /// </summary>
    [Fact]
    public async Task AHubThatMissedTheAnnouncement_HearsTheNextOne()
    {
        var bus = new Bus();
        await using var earlierHub = new Hub(bus);
        await using var laterHub = new Hub(bus);
        await using var thirdHub = new Hub(bus);
        var (before, after) = (new Inbox(), new Inbox());
        var first = await earlierHub.RegisterAsync(Publisher, before);
        bus.LosesAnnouncements = true;
        var second = await laterHub.RegisterAsync(Publisher, after).WaitAsync(Deadline);
        Assert.True(await earlierHub.SendAsync("at-the-earlier-hub"));
        Assert.True(await thirdHub.SendAsync("at-a-third-hub"));
        await bus.SettleAsync();
        bus.LosesAnnouncements = false;

        await laterHub.Table.AnnounceAgainAsync(Publisher, second, default);

        await earlierHub.WaitForEndedAsync(2); // also the session that both streams had a message of
        Assert.Equal(["at-a-third-hub", "at-the-earlier-hub"], earlierHub.Ended.Order());
        var served = after.Sessions.Count;
        Assert.True(await earlierHub.SendAsync("new-at-the-earlier-hub"));
        Assert.True(await thirdHub.SendAsync("new-at-a-third-hub"));
        await after.WaitForAsync(served + 2);
        Assert.Equal(2, before.Sessions.Count);

        // A stream that is no longer in use keeps silent, whatever its publisher still sends.
        await earlierHub.Table.AnnounceAgainAsync(Publisher, first, default);
        await bus.SettleAsync();
        Assert.True(await thirdHub.SendAsync("new-at-a-third-hub"));
        await after.WaitForAsync(served + 3);
        Assert.Empty(laterHub.Ended);
    }

    /// <summary>A hub of the version before the announcement hands it to its publisher, so it has to be harmless.</summary>
    [Fact]
    public void TheAnnouncement_ClosesASessionThatNeverExisted()
    {
        var stream = new PublisherOrder(DateTimeOffset.UtcNow.UtcTicks, Guid.NewGuid());
        var message = PublisherAnnouncement.Create(stream);

        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, message.PayloadCase);
        Assert.True(PublisherAnnouncement.TryRead(message, out var read));
        Assert.Equal(stream, read);
        Assert.False(PublisherAnnouncement.TryRead(new() { CloseSession = new() { SessionId = SessionId.New().Value } }, out _));
    }

    /// <summary>The same for the question. That version ends whatever session the message names, for any reason.</summary>
    [Fact]
    public void TheQuestionWhetherASessionIsServed_DoesNotNameTheSession()
    {
        var session = SessionId.New();
        var message = PublisherAnnouncement.Unserved(session);

        Assert.Equal(GatewayToNodeMessage.PayloadOneofCase.CloseSession, message.PayloadCase);
        Assert.NotEqual(session.Value, message.CloseSession.SessionId);
        Assert.True(PublisherAnnouncement.TryReadUnserved(message, out var asked));
        Assert.Equal(session, asked);
        Assert.False(PublisherAnnouncement.TryRead(message, out _));
        Assert.False(PublisherAnnouncement.TryReadUnserved(new() { CloseSession = new() { SessionId = session.Value } }, out _));
    }

    /// <summary>How two announcements that are sent at the same moment reach the inboxes.</summary>
    public enum Meeting { AsItComes, OwnFirst, OwnLast, OthersLate }

    private sealed class Hub : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _ended = new();

        public Hub(Bus bus) : this(new Bus.Connection(bus), bus.Grain) { }

        public Hub(IRelayBackplane backplane, Grain? grain = null) => (Connection, _grain, Table) = (backplane, grain ?? new(), new(backplane, new FakeResolver(), NoopInspector(),
            _ => new FakeSessionGrain(), _ => throw new NotSupportedException(), NullLogger<SessionRoutingTable>.Instance));

        private readonly Grain _grain;
        public IRelayBackplane Connection { get; }
        public SessionRoutingTable Table { get; }
        public IReadOnlyCollection<string> Ended => _ended;

        /// <param name="connectedAt">When the stream said hello. The default is now.</param>
        /// <param name="beforeAnswer">Runs after the hub has asked the grain and before the grain answers.</param>
        public Task<Guid> RegisterAsync(NodeId node, IAsyncStreamWriter<GatewayToNodeMessage> stream, DateTimeOffset? connectedAt = null,
            Func<Task>? beforeAnswer = null, CancellationToken cancellationToken = default)
        {
            var at = connectedAt ?? _grain.Connect(node);
            return Table.RegisterStreamAsync(node, stream, cancellationToken, null, new(at, async () =>
            {
                if (beforeAnswer is not null) await beforeAnswer();
                return _grain.WasReplaced(node, at);
            }, sessions =>
            {
                foreach (var session in sessions) _ended.Enqueue(session.Value);
                return Task.CompletedTask;
            }));
        }

        public void Open(string session, NodeId? publisher = null) =>
            Table.OpenSession(new SessionId(session), Agent, publisher ?? Publisher, Server, Space);

        /// <summary>A message of an app at this hub. The first one also opens the session.</summary>
        public Task<bool> SendAsync(string session, NodeId? publisher = null)
        {
            if (!_ended.Contains(session) && Table.GetParticipants(new SessionId(session)) is null) Open(session, publisher);
            return Table.ForwardFrameAsync(Agent,
                new RelayFrame { SessionId = session, Direction = "client_to_server", Ciphertext = ByteString.Empty }, default);
        }

        public Task WaitForEndedAsync(int count) => WaitForCountAsync(() => _ended.Count, count);
        public ValueTask DisposeAsync() => Table.DisposeAsync();
    }

    /// <summary>What the publisher's grain says: every connection has a later time, and the last one counts.</summary>
    private sealed class Grain
    {
        private readonly ConcurrentDictionary<NodeId, long> _connected = new();
        public DateTimeOffset Connect(NodeId? node = null) => new(_connected.AddOrUpdate(node ?? Publisher, 1, (_, last) => last + 1), TimeSpan.Zero);
        public bool WasReplaced(NodeId node, DateTimeOffset at) => _connected[node] != at.Ticks;
    }

    private static async Task WaitForCountAsync(Func<int> actual, int expected)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (actual() < expected) await Task.Delay(1, deadline.Token);
        Assert.Equal(expected, actual());
    }

    /// <summary>The stream to a publisher.</summary>
    private sealed class Inbox : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        private readonly ConcurrentQueue<GatewayToNodeMessage> _written = new();
        public WriteOptions? WriteOptions { get; set; }

        /// <summary>The session of each frame.</summary>
        public IReadOnlyCollection<string> Sessions =>
            [.. _written.Where(message => message.Frame is not null).Select(message => message.Frame.SessionId)];

        public Task WaitForAsync(int frames) => WaitForCountAsync(() => Sessions.Count, frames);

        public Func<Task> BeforeWrite { get; init; } = () => Task.CompletedTask;

        public async Task WriteAsync(GatewayToNodeMessage message)
        {
            await BeforeWrite();
            _written.Enqueue(message);
        }

        public Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    /// <summary>
    /// What NATS does with the messages for a node. All inboxes of the node get them. An inbox keeps
    /// the order of each sender, but two senders may pass each other, in every inbox differently. An
    /// inbox has a loop that waits for its handler, and disposing the inbox waits for the loop.
    /// </summary>
    private sealed class Bus
    {
        private readonly Lock _gate = new();
        private readonly List<Subscription> _subscriptions = [];
        private readonly List<(PublisherOrder Stream, Connection Sender)> _together = [];
        private readonly Queue<Action> _overdue = [];
        private readonly Connection _elsewhere;
        public Bus() => _elsewhere = new(this);
        private Removal? _held;

        public Grain Grain { get; } = new();
        public bool LosesAnnouncements { get; set; }
        /// <summary>Senders pass each other now and then.</summary>
        public bool Mixes { get; init; }
        /// <summary>For the first two announcements.</summary>
        public Meeting Meeting { get; set; }
        public int Inboxes { get { lock (_gate) return _subscriptions.Count; } }

        public async Task WaitForInboxesAsync(int count)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (Inboxes < count) await Task.Delay(1, deadline.Token);
        }

        /// <summary>The hub removes the inbox of a replaced stream without waiting for it.</summary>
        public Task WaitForOneInboxAsync() => WaitForCountAsync(() => -Inboxes, -1);

        /// <summary>A message that was sent before the other inboxes began.</summary>
        public void SendToOneInbox(Hub hub, GatewayToNodeMessage message)
        {
            lock (_gate) _subscriptions.Single(inbox => inbox.Owner == hub.Connection).Accept(_elsewhere, message);
        }

        /// <summary>The next inbox that is disposed is gone, but the call does not return yet.</summary>
        public Removal HoldNextRemoval()
        {
            lock (_gate) return _held = new Removal();
        }

        public sealed class Removal
        {
            public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource MayEnd { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>Until every inbox has handled everything that was sent.</summary>
        public async Task SettleAsync()
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (true)
            {
                lock (_gate)
                {
                    while (_overdue.TryDequeue(out var arrives)) arrives();
                    foreach (var inbox in _subscriptions) inbox.Release();
                    if (_subscriptions.All(inbox => inbox.Waiting == 0)) return;
                }
                await Task.Delay(1, deadline.Token);
            }
        }

        /// <summary>That of one hub.</summary>
        public sealed class Connection(Bus bus) : IRelayBackplane, IPublisherAnnouncements
        {
            public Task<bool> PublishToNodeAsync(NodeId target, GatewayToNodeMessage message, CancellationToken cancellationToken)
            {
                lock (bus._gate)
                    foreach (var inbox in bus._subscriptions.Where(inbox => inbox.Node == target))
                        inbox.Accept(this, message.Clone());
                return Task.FromResult(true);
            }

            public Task<bool> AnnouncePublisherAsync(NodeId publisher, PublisherOrder stream, CancellationToken ct)
            {
                if (bus.LosesAnnouncements) return Task.FromResult(true);
                lock (bus._gate)
                {
                    if (bus.Meeting == Meeting.AsItComes)
                        return PublishToNodeAsync(publisher, PublisherAnnouncement.Create(stream), ct);
                    bus._together.Add((stream, this));
                    if (bus._together.Count < 2) return Task.FromResult(true);
                    foreach (var inbox in bus._subscriptions)
                        foreach (var sent in bus._together.OrderBy(sent => sent.Sender == inbox.Owner != (bus.Meeting != Meeting.OwnLast)))
                        {
                            void Arrives() => inbox.Accept(sent.Sender, PublisherAnnouncement.Create(sent.Stream));
                            if (bus.Meeting == Meeting.OthersLate && sent.Sender != inbox.Owner) bus._overdue.Enqueue(Arrives);
                            else Arrives();
                        }
                    bus.Meeting = Meeting.AsItComes;
                }
                return Task.FromResult(true);
            }

            public Task<bool> AskForSessionAsync(NodeId publisher, SessionId session, CancellationToken ct) =>
                PublishToNodeAsync(publisher, PublisherAnnouncement.Unserved(session), ct);

            public Task<IAsyncDisposable> SubscribeNodeAsync(NodeId nodeId,
                Func<GatewayToNodeMessage, CancellationToken, Task> onMessage, CancellationToken cancellationToken)
            {
                var subscription = new Subscription(bus, this, nodeId, onMessage);
                lock (bus._gate)
                {
                    // The hub waits until the server knows the inbox. What was sent before that has arrived by then.
                    foreach (var inbox in bus._subscriptions) inbox.Release();
                    bus._subscriptions.Add(subscription);
                }
                return Task.FromResult<IAsyncDisposable>(subscription);
            }

            public Task<bool> PublishToConnectionAsync(ConnectionId target, GatewayToNodeMessage message,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<IAsyncDisposable> SubscribeConnectionAsync(ConnectionId connectionId,
                Func<GatewayToNodeMessage, CancellationToken, Task> onMessage, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }

        private sealed class Subscription : IAsyncDisposable
        {
            private readonly Bus _bus;
            private readonly Channel<GatewayToNodeMessage> _messages = Channel.CreateUnbounded<GatewayToNodeMessage>();
            private readonly CancellationTokenSource _over = new();
            private readonly Task _loop;
            private (Connection Sender, GatewayToNodeMessage Message)? _late;
            private int _waiting;

            public Subscription(Bus bus, Connection owner, NodeId node, Func<GatewayToNodeMessage, CancellationToken, Task> onMessage)
            {
                (_bus, Owner, Node) = (bus, owner, node);
                _loop = Task.Run(async () =>
                {
                    await foreach (var message in _messages.Reader.ReadAllAsync(_over.Token))
                    {
                        await onMessage(message, _over.Token);
                        Interlocked.Decrement(ref _waiting);
                    }
                });
            }

            public Connection Owner { get; }
            public NodeId Node { get; }
            public int Waiting => Volatile.Read(ref _waiting);

            // Under the gate of the bus, as Release.
            public void Accept(Connection sender, GatewayToNodeMessage message)
            {
                Interlocked.Increment(ref _waiting);
                if (_late?.Sender == sender) Release();
                if (_late is null && _bus.Mixes && Random.Shared.Next(3) == 0)
                {
                    _late = (sender, message);
                    return;
                }
                _messages.Writer.TryWrite(message);
                Release();
            }

            public void Release()
            {
                if (_late is { } late) _messages.Writer.TryWrite(late.Message);
                _late = null;
            }

            public async ValueTask DisposeAsync()
            {
                Removal? held;
                lock (_bus._gate)
                {
                    _bus._subscriptions.Remove(this);
                    (held, _bus._held) = (_bus._held, null);
                }
                await _over.CancelAsync();
                try { await _loop; }
                catch (OperationCanceledException) { /* its usual end */ }
                if (held is null) return;
                held.Begun.SetResult();
                await held.MayEnd.Task;
            }
        }
    }
}
